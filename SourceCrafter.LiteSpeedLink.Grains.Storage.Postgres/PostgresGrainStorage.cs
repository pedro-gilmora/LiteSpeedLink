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
/// un conflicto, y una lectura aparte da la version guardada que se informa. El borrado deja la fila sin estado (lapida).
/// </summary>
public sealed class PostgresGrainStorage : IGrainStorage, IAsyncDisposable, IDisposable
{
    readonly NpgsqlDataSource _source;
    readonly string _create, _read, _insert, _update, _clear, _version;
    readonly SemaphoreSlim _schemaGate = new(1, 1);
    volatile bool _schemaReady;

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

        // Slim: solo los tipos basicos (text, bytea, bigint), menos codigo con Native AOT.
        _source = new NpgsqlSlimDataSourceBuilder(options.ConnectionString).Build();
    }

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

        await using var command = Command(expected is null ? _insert : _update, unit, key);
        command.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = state });

        if (expected is { } version) command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = version });

        return Etag(await CompareAndSetAsync(command, unit, key, etag).ConfigureAwait(false));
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
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = unit });
        command.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = key });
        return command;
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
