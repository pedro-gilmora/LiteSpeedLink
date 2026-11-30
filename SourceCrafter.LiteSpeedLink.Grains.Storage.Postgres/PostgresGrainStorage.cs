using System.Globalization;

using Npgsql;

using NpgsqlTypes;

namespace SourceCrafter.LiteSpeedLink.Grains.Storage;

/// <summary>Ajustes de <see cref="PostgresGrainStorage"/>; por ejemplo con <c>[JsonSetting&lt;PostgresGrainStorageOptions&gt;("Grains:Postgres")]</c>.</summary>
public sealed class PostgresGrainStorageOptions
{
    /// <summary>Cadena de conexion de Npgsql.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// Tabla del estado (<c>tabla</c> o <c>esquema.tabla</c>; letras ASCII, digitos y <c>_</c>); se crea si falta. Va entre comillas en el
    /// SQL: distingue mayusculas (<c>Grains</c> no es <c>grains</c>) y admite palabras reservadas.
    /// </summary>
    public string Table { get; set; } = "lsl_grain_state";
}

/// <summary>
/// <see cref="IGrainStorage"/> en PostgreSQL: una fila por grain (<c>unit</c>, <c>key</c>) con el estado y su <c>version</c> (el etag).
/// La primera escritura inserta (<c>ON CONFLICT DO NOTHING</c>); las demas, <c>UPDATE ... WHERE version = etag</c>. Si no cambia nada es
/// un conflicto, y una lectura aparte da la version guardada que se informa. El borrado deja la fila sin estado (lapida). Una escritura sin
/// otra en curso va en linea; las concurrentes se agrupan en una tanda (una ida y vuelta, un commit) y las sentencias se preparan en cada
/// conexion.
/// </summary>
public sealed class PostgresGrainStorage : IGrainStorage, IAsyncDisposable, IDisposable
{
    // ponytail: tope fijo de sentencias por tanda; con mas escrituras en cola van en la siguiente.
    const int MaxBatch = 256;

    readonly NpgsqlDataSource _source;
    readonly string _create, _read, _insert, _update, _clear, _version;
    readonly SemaphoreSlim _schemaGate = new(1, 1);
    readonly System.Collections.Concurrent.ConcurrentQueue<PendingWrite> _writes = new();
    volatile bool _schemaReady;
    int _flushing;

    public PostgresGrainStorage(PostgresGrainStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // La tabla va en el texto SQL: solo identificadores simples, y ademas entre comillas.
        if (!IsIdentifier(options.Table)) throw new ArgumentException($"Invalid table name '{options.Table}'.", nameof(options));

        var t = string.Join('.', options.Table.Split('.').Select(part => "\"" + part + "\""));

        _create = $"CREATE TABLE IF NOT EXISTS {t} (unit text NOT NULL, key bytea NOT NULL, state bytea, version bigint NOT NULL, PRIMARY KEY (unit, key))";
        _read = $"SELECT state, version FROM {t} WHERE unit = $1 AND key = $2";
        _insert = $"INSERT INTO {t} (unit, key, state, version) VALUES ($1, $2, $3, 1) ON CONFLICT (unit, key) DO NOTHING RETURNING version";
        _update = $"UPDATE {t} SET state = $3, version = version + 1 WHERE unit = $1 AND key = $2 AND version = $4 RETURNING version";
        _clear = $"UPDATE {t} SET state = NULL, version = version + 1 WHERE unit = $1 AND key = $2 AND version = $3 RETURNING version";
        _version = $"SELECT version FROM {t} WHERE unit = $1 AND key = $2";

        // Slim: solo los tipos basicos (text, bytea, bigint), menos codigo con Native AOT. Sus sentencias son pocas y fijas: preparadas en
        // cada conexion del pool (Npgsql las prepara al AutoPrepareMinUsages-esimo uso), salvo que la cadena ya fije Max Auto Prepare.
        // No Reset On Close no se pone: medido (PLAN, paridad E), ahorra ~0,1 ms por escritura sola pero la fila E x100 paso de ~4,5 a ~48 ms.
        var builder = new NpgsqlSlimDataSourceBuilder(options.ConnectionString);
        if (builder.ConnectionStringBuilder.MaxAutoPrepare == 0) builder.ConnectionStringBuilder.MaxAutoPrepare = AutoPrepared;
        _source = builder.Build();
    }

    // Las 6 sentencias del almacen (create, read, insert, update, clear, version) caben de sobra.
    const int AutoPrepared = 8;

    public async ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key)
    {
        await EnsureSchemaAsync().ConfigureAwait(false);

        await using var command = Command(_read, unit, key);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);

        if (!await reader.ReadAsync().ConfigureAwait(false)) return (null, null);

        return (reader.IsDBNull(0) ? null : reader.GetFieldValue<byte[]>(0), Etag(reader.GetInt64(1)));
    }

    public async ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag)
    {
        var expected = Version(unit, etag);

        await EnsureSchemaAsync().ConfigureAwait(false);

        long? version;

        // Sin vaciado en curso ni nada en cola: la escritura va sola, en linea (una sentencia, su commit), sin tanda ni salto por la cola. Toma
        // el turno del vaciado: las que lleguen mientras tanto se encolan y salen juntas en la tanda siguiente.
        if (_writes.IsEmpty && Interlocked.CompareExchange(ref _flushing, 1, 0) == 0)
        {
            try
            {
                await using var command = Command(expected is null ? _insert : _update, unit, key);
                AddState(command.Parameters, state, expected);
                version = await command.ExecuteScalarAsync().ConfigureAwait(false) as long?;
            }
            finally
            {
                ReleaseFlush();
            }
        }
        else
        {
            var write = new PendingWrite(unit, key, state, expected);
            _writes.Enqueue(write);
            if (Interlocked.CompareExchange(ref _flushing, 1, 0) == 0) _ = FlushAsync();

            version = await write.Task.ConfigureAwait(false);
        }

        if (version is { } written) return Etag(written);

        // Conflicto, con la version guardada leida despues (la del instante del conflicto podria ya ser otra).
        var stored = await StoredAsync(unit, key).ConfigureAwait(false);

        throw new GrainStateConflictException(unit, stored is { } v ? Etag(v) : null, etag);
    }

    // Un solo vaciado a la vez por almacen: las escrituras que llegan mientras una tanda esta en vuelo van juntas en la siguiente, un
    // NpgsqlBatch (una ida y vuelta y una transaccion implicita: un commit por tanda). Cada sentencia compara su propio etag; un conflicto
    // no cambia su fila ni aborta las demas. Una tanda que falla (conexion, commit) falla todas sus escrituras.
    async Task FlushAsync()
    {
        var batch = new List<PendingWrite>();
        var versions = new List<long?>();

        while (true)
        {
            while (batch.Count < MaxBatch && _writes.TryDequeue(out var next)) batch.Add(next);

            if (batch.Count == 0)
            {
                Interlocked.Exchange(ref _flushing, 0);

                // Una escritura encolada justo antes de bajar la marca no tendria quien la vacie: se sigue si nadie la tomo.
                if (_writes.IsEmpty || Interlocked.CompareExchange(ref _flushing, 1, 0) != 0) return;

                continue;
            }

            // Mismo orden de filas en todos los procesos: dos tandas con filas comunes (activaciones duplicadas) no se bloquean en cruz.
            batch.Sort(PendingWrite.RowOrder);

            try
            {
                await using (var command = _source.CreateBatch())
                {
                    foreach (var write in batch)
                    {
                        var statement = new NpgsqlBatchCommand(write.Expected is null ? _insert : _update);
                        Bind(statement.Parameters, write.Unit, write.Key);
                        AddState(statement.Parameters, write.State, write.Expected);
                        command.BatchCommands.Add(statement);
                    }

                    await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);

                    do versions.Add(await reader.ReadAsync().ConfigureAwait(false) ? reader.GetInt64(0) : null);
                    while (await reader.NextResultAsync().ConfigureAwait(false));
                }

                if (versions.Count != batch.Count) throw new InvalidOperationException($"The write batch returned {versions.Count} results for {batch.Count} statements.");

                // Solo con el lector consumido (la transaccion implicita ya confirmada) se responde.
                for (var i = 0; i < batch.Count; i++) batch[i].TrySetResult(versions[i]);
            }
            catch (Exception e)
            {
                foreach (var write in batch) write.TrySetException(e);
            }

            batch.Clear();
            versions.Clear();
        }
    }

    // Suelta el turno del vaciado tras una escritura en linea y vacia lo que se encolo mientras. Exchange (barrera completa), no una escritura
    // volatil: la lectura de la cola no puede adelantarse a la bajada de la marca, o una escritura encolada en ese hueco se quedaria sin vaciar.
    void ReleaseFlush()
    {
        Interlocked.Exchange(ref _flushing, 0);
        if (!_writes.IsEmpty && Interlocked.CompareExchange(ref _flushing, 1, 0) == 0) _ = FlushAsync();
    }

    static void AddState(NpgsqlParameterCollection parameters, ReadOnlyMemory<byte> state, long? expected)
    {
        parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = state });
        if (expected is { } version) parameters.Add(new NpgsqlParameter<long> { TypedValue = version });
    }

    // La espera de cada escritura: la version nueva, o null si su etag no coincidio.
    sealed class PendingWrite(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, long? expected)
        : TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public static readonly Comparison<PendingWrite> RowOrder = static (a, b) =>
            string.CompareOrdinal(a.Unit, b.Unit) is var unit and not 0 ? unit : a.Key.Span.SequenceCompareTo(b.Key.Span);

        public string Unit { get; } = unit;

        public ReadOnlyMemory<byte> Key { get; } = key;

        public ReadOnlyMemory<byte> State { get; } = state;

        public long? Expected { get; } = expected;
    }

    public async ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag)
    {
        var expected = Version(unit, etag);

        await EnsureSchemaAsync().ConfigureAwait(false);

        if (expected is not { } version)
        {
            // Sin etag: solo vale si no hay registro, y entonces no hay nada que borrar.
            return await StoredAsync(unit, key).ConfigureAwait(false) is { } stored
                ? throw new GrainStateConflictException(unit, Etag(stored), null)
                : null;
        }

        await using var command = Command(_clear, unit, key);
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = version });

        return Etag(await CompareAndSetAsync(command, unit, key, etag).ConfigureAwait(false));
    }

    // La version nueva, o el conflicto con la version guardada leida despues (la del instante del conflicto podria ya ser otra).
    async ValueTask<long> CompareAndSetAsync(NpgsqlCommand command, string unit, ReadOnlyMemory<byte> key, string? etag)
    {
        if (await command.ExecuteScalarAsync().ConfigureAwait(false) is long version) return version;

        var stored = await StoredAsync(unit, key).ConfigureAwait(false);

        throw new GrainStateConflictException(unit, stored is { } v ? Etag(v) : null, etag);
    }

    async ValueTask<long?> StoredAsync(string unit, ReadOnlyMemory<byte> key)
    {
        await using var command = Command(_version, unit, key);

        return await command.ExecuteScalarAsync().ConfigureAwait(false) as long?;
    }

    NpgsqlCommand Command(string sql, string unit, ReadOnlyMemory<byte> key)
    {
        var command = _source.CreateCommand(sql);
        Bind(command.Parameters, unit, key);
        return command;
    }

    static void Bind(NpgsqlParameterCollection parameters, string unit, ReadOnlyMemory<byte> key)
    {
        parameters.Add(new NpgsqlParameter<string> { TypedValue = unit });
        parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = key });
    }

    // Un etag que no es una version de este almacen nunca coincide: conflicto sin ida y vuelta.
    static long? Version(string unit, string? etag) =>
        etag is null ? null
        : long.TryParse(etag, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version
        : throw new GrainStateConflictException(unit, null, etag);

    static string Etag(long version) => version.ToString(CultureInfo.InvariantCulture);

    async ValueTask EnsureSchemaAsync()
    {
        if (_schemaReady) return;

        await _schemaGate.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_schemaReady) return;

            await using var command = _source.CreateCommand(_create);

            try
            {
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.DuplicateTable)
            {
                // Otro proceso la creo a la vez (CREATE TABLE IF NOT EXISTS no es atomico frente a otro igual).
            }

            _schemaReady = true;
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    static bool IsIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;

        var parts = name.Split('.');

        return parts.Length <= 2 && parts.All(part =>
            part.Length is > 0 and <= 63 && !char.IsAsciiDigit(part[0]) && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));
    }

    public ValueTask DisposeAsync() => _source.DisposeAsync();

    public void Dispose() => _source.Dispose();
}
