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

    /// <summary>
    /// Tandas de escritura en vuelo a la vez, cada una con su conexion del pool. 1 (por defecto): una tanda; las escrituras que llegan mientras
    /// va en vuelo salen juntas en la siguiente. Mas: con mucha carga las tandas no esperan a la anterior, a costa de una conexion por tanda.
    /// </summary>
    public int MaxBatchesInFlight { get; set; } = 1;
}

/// <summary>
/// <see cref="IGrainStorage"/> en PostgreSQL: una fila por grain (<c>unit</c>, <c>key</c>) con el estado y su <c>version</c> (el etag).
/// La primera escritura inserta (<c>ON CONFLICT DO NOTHING</c>); las demas, <c>UPDATE ... WHERE version = etag</c>. Si no cambia nada es
/// un conflicto, y una lectura aparte da la version guardada que se informa. El borrado deja la fila sin estado (lapida). Las escrituras
/// concurrentes se agrupan en una tanda (una ida y vuelta, un commit) y las sentencias se preparan en cada conexion.
/// </summary>
public sealed class PostgresGrainStorage : IGrainStorage, IAsyncDisposable, IDisposable
{
    // ponytail: tope fijo de sentencias por tanda; con mas escrituras en cola van en la siguiente.
    const int MaxBatch = 256;

    /// <summary>
    /// Tope de la clave (sus bytes): la clave entra en la clave primaria y el indice btree no admite filas de mas de ~2,7 KB. Una sentencia que
    /// falla tumba su tanda entera (las escrituras de otros grains), asi que una clave mayor se rechaza antes (<see cref="ArgumentException"/>).
    /// </summary>
    public const int MaxKeyBytes = 2048;

    readonly NpgsqlDataSource _source;
    readonly string _create, _read, _insert, _update, _clear, _version;
    readonly SemaphoreSlim _schemaGate = new(1, 1);
    readonly System.Collections.Concurrent.ConcurrentQueue<PendingWrite> _writes = new();
    readonly int _maxInFlight;
    volatile bool _schemaReady;
    // Tandas en vuelo (vaciados en curso), como mucho _maxInFlight; y el maximo visto (diagnostico).
    int _flushing;
    int _peakFlushing;

    /// <summary>Diagnostico: el mayor numero de tandas que estuvieron en vuelo a la vez.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
    public int PeakBatchesInFlight => Volatile.Read(ref _peakFlushing);

    public PostgresGrainStorage(PostgresGrainStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxBatchesInFlight, 1);
        _maxInFlight = options.MaxBatchesInFlight;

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
        CheckKey(key);
        await EnsureSchemaAsync().ConfigureAwait(false);

        await using var command = Command(_read, unit, key);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);

        if (!await reader.ReadAsync().ConfigureAwait(false)) return (null, null);

        return (reader.IsDBNull(0) ? null : reader.GetFieldValue<byte[]>(0), Etag(reader.GetInt64(1)));
    }

    public async ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag)
    {
        CheckKey(key);
        var expected = Version(unit, etag);

        await EnsureSchemaAsync().ConfigureAwait(false);

        var write = new PendingWrite(unit, key, state, expected);
        _writes.Enqueue(write);
        if (TryStartBatch()) _ = FlushAsync();

        if (await write.Task.ConfigureAwait(false) is { } version) return Etag(version);

        // Conflicto, con la version guardada leida despues (la del instante del conflicto podria ya ser otra).
        var stored = await StoredAsync(unit, key).ConfigureAwait(false);

        throw new GrainStateConflictException(unit, stored is { } v ? Etag(v) : null, etag);
    }

    // Hasta MaxBatchesInFlight vaciados a la vez (1 por defecto): las escrituras que llegan mientras las tandas estan en vuelo van juntas en
    // la siguiente, un NpgsqlBatch (una ida y vuelta y una transaccion implicita: un commit por tanda). Cada sentencia compara su propio etag; un
    // conflicto no cambia su fila ni aborta las demas. Una tanda que falla (conexion, commit) falla todas sus escrituras. Varias tandas no
    // desordenan una clave: su siguiente escritura lleva el etag de la anterior, asi que solo sale cuando esa ya se confirmo.
    async Task FlushAsync()
    {
        var batch = new List<PendingWrite>();
        var versions = new List<long?>();

        while (true)
        {
            while (batch.Count < MaxBatch && _writes.TryDequeue(out var next)) batch.Add(next);

            if (batch.Count == 0)
            {
                Interlocked.Decrement(ref _flushing);

                // Una escritura encolada justo antes de bajar la cuenta no tendria quien la vacie: se sigue si hay hueco.
                if (_writes.IsEmpty || !TryStartBatch()) return;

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
                        statement.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = write.State });
                        if (write.Expected is { } expected) statement.Parameters.Add(new NpgsqlParameter<long> { TypedValue = expected });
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

    // Un vaciado mas si hay hueco (por debajo de MaxBatchesInFlight); con 1, lo mismo que la marca de un solo vaciado.
    bool TryStartBatch()
    {
        int running;
        while ((running = Volatile.Read(ref _flushing)) < _maxInFlight)
        {
            if (Interlocked.CompareExchange(ref _flushing, running + 1, running) != running) continue;

            int peak;
            while ((peak = Volatile.Read(ref _peakFlushing)) <= running && Interlocked.CompareExchange(ref _peakFlushing, running + 1, peak) != peak)
            {
            }

            return true;
        }

        return false;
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
        CheckKey(key);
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

    // La clave la elige el cliente del grain (entrada no confiable): ver MaxKeyBytes.
    static void CheckKey(ReadOnlyMemory<byte> key)
    {
        if (key.Length > MaxKeyBytes)
            throw new ArgumentException($"The grain key takes {key.Length} bytes; PostgresGrainStorage accepts at most {MaxKeyBytes}.", nameof(key));
    }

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
