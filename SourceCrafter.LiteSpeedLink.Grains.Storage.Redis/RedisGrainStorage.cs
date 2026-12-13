using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

using StackExchange.Redis;

namespace SourceCrafter.LiteSpeedLink.Grains.Storage;

/// <summary>Ajustes de <see cref="RedisGrainStorage"/>; por ejemplo con <c>[JsonSetting&lt;RedisGrainStorageOptions&gt;("Grains:Redis")]</c>.</summary>
public sealed class RedisGrainStorageOptions
{
    /// <summary>Configuracion de StackExchange.Redis (<c>host:puerto,password=...</c>).</summary>
    public string ConnectionString { get; set; } = "localhost:6379";

    /// <summary>Prefijo de las claves: <c>{KeyPrefix}:{unidad}:{bytes de la clave}</c>.</summary>
    public string KeyPrefix { get; set; } = "lsl:grains";

    /// <summary>Base de datos de Redis; -1 la de la configuracion.</summary>
    public int Database { get; set; } = -1;
}

/// <summary>
/// <see cref="IGrainStorage"/> en Redis: un hash por grain con el estado (<c>d</c>) y su version (<c>e</c>, el etag). Escritura y borrado
/// comparan y cambian en un script Lua (atomico en el servidor, una ida y vuelta); la lectura es un <c>HMGET</c>. El borrado deja la
/// version (lapida) para que un etag anterior nunca vuelva a valer.
/// </summary>
public sealed class RedisGrainStorage : IGrainStorage, IAsyncDisposable, IDisposable
{
    const string WriteScript = """
        local e = redis.call('HGET', KEYS[1], 'e')
        if (e or '') ~= ARGV[1] then return {0, e or ''} end
        redis.call('HSET', KEYS[1], 'd', ARGV[2])
        return {1, redis.call('HINCRBY', KEYS[1], 'e', 1)}
        """;

    const string ClearScript = """
        local e = redis.call('HGET', KEYS[1], 'e')
        if (e or '') ~= ARGV[1] then return {0, e or ''} end
        if not e then return {1, ''} end
        redis.call('HDEL', KEYS[1], 'd')
        return {1, redis.call('HINCRBY', KEYS[1], 'e', 1)}
        """;

    static readonly RedisValue[] Fields = ["d", "e"];

    readonly ConnectionMultiplexer _connection;
    readonly IDatabase _database;
    readonly string _prefix;
    readonly ConcurrentDictionary<string, byte[]> _unitPrefixes = new();

    public RedisGrainStorage(RedisGrainStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _prefix = options.KeyPrefix;
        // Sin abortar si Redis aun no responde: el multiplexor sigue reintentando y las operaciones fallan hasta que conecta.
        var configuration = ConfigurationOptions.Parse(options.ConnectionString);
        configuration.AbortOnConnectFail = false;
        _connection = ConnectionMultiplexer.Connect(configuration);
        _database = _connection.GetDatabase(options.Database);
    }

    public async ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key)
    {
        var values = await _database.HashGetAsync(Key(unit, key.Span), Fields).ConfigureAwait(false);

        return ((byte[]?)values[0], values[1].IsNull ? null : (string?)values[1]);
    }

    public async ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag) =>
        (await CompareAndSetAsync(WriteScript, unit, key, [etag ?? "", state]).ConfigureAwait(false))!;

    public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag) => CompareAndSetAsync(ClearScript, unit, key, [etag ?? ""]);

    async ValueTask<string?> CompareAndSetAsync(string script, string unit, ReadOnlyMemory<byte> key, RedisValue[] args)
    {
        var reply = (RedisResult[])(await _database.ScriptEvaluateAsync(script, [Key(unit, key.Span)], args).ConfigureAwait(false))!;
        var etag = (string?)reply[1];

        if ((long)reply[0] == 0)
            throw new GrainStateConflictException(unit, string.IsNullOrEmpty(etag) ? null : etag, args[0].IsNullOrEmpty ? null : (string?)args[0]);

        return string.IsNullOrEmpty(etag) ? null : etag;
    }

    // Binaria: el prefijo de la unidad (UTF-8, cacheado) y los bytes de la clave tal cual. Una unidad con ':' podria chocar con el
    // prefijo de otra (`a:b` + clave frente a `a` + `b:` + clave).
    RedisKey Key(string unit, ReadOnlySpan<byte> key)
    {
        var prefix = _unitPrefixes.GetOrAdd(unit, static (u, p) => u.Contains(':')
            ? throw new ArgumentException($"Unit '{u}' contains ':', the Redis key separator.", "unit")
            : Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{p}:{u}:")), _prefix);
        var bytes = new byte[prefix.Length + key.Length];
        prefix.CopyTo(bytes, 0);
        key.CopyTo(bytes.AsSpan(prefix.Length));
        return bytes;
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    public void Dispose() => _connection.Dispose();
}
