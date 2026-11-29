using System.Buffers;
using System.Buffers.Binary;

using FluentAssertions;

using Npgsql;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;

using StackExchange.Redis;

namespace LiteSpeedLink.Grains.Tests.Persistence;

/// <summary>Estado de prueba: un contador con su codec a mano (8 bytes).</summary>
sealed class Box
{
    public long Value;
}

readonly struct BoxCodec : IStateCodec<Box>
{
    public static Box Create() => new();

    public static void Write(IBufferWriter<byte> writer, Box state)
    {
        BinaryPrimitives.WriteInt64LittleEndian(writer.GetSpan(8), state.Value);
        writer.Advance(8);
    }

    public static Box Read(ReadOnlySpan<byte> data) => new() { Value = BinaryPrimitives.ReadInt64LittleEndian(data) };
}

/// <summary>Grain persistente de prueba, como lo deja el codigo generado: <see cref="Activate"/> liga su estado a la clave.</summary>
sealed class Account : IPersistentGrain<Box>, IDisposable
{
    public IPersistentState<Box> State { get; set; } = null!;

    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;

    public static PersistentState Activate((IGrainStorage Storage, string Unit) host, long key, Account grain)
    {
        var state = new PersistentState<Box, BoxCodec>(host.Storage, host.Unit, BitConverter.GetBytes(key));
        grain.State = state;
        return state;
    }

    public static ValueTask<GrainTurn<Account>> Enter(GrainTable<long, Account> table, IGrainStorage storage, string unit, long key, bool exclusive = true) =>
        table.EnterAsync(key, (storage, unit), static _ => new Account(), static (h, k, g) => Activate(h, k, g), exclusive, default);
}

/// <summary>
/// Lo que todo <see cref="IGrainStorage"/> cumple (etag como Orleans, lapida al borrar) y la reactivacion sobre el: cada almacen lo
/// corre con su propia instancia.
/// </summary>
static class StorageConformance
{
    static readonly byte[] Key1 = [1, 2, 3], Key2 = [1, 2, 4];

    public static async Task EtagsCompareAndSet(IGrainStorage storage)
    {
        var unit = Unit();

        (await storage.ReadAsync(unit, Key1)).Should().Be(((byte[]?)null, (string?)null));

        var e1 = await storage.WriteAsync(unit, Key1, new byte[] { 7 }, null);
        var read = await storage.ReadAsync(unit, Key1);
        read.State.Should().Equal(7);
        read.Etag.Should().Be(e1);

        // Una segunda activacion que tambien leyo "sin registro" no puede crear el registro otra vez.
        var duplicate = await Conflict(() => storage.WriteAsync(unit, Key1, new byte[] { 8 }, null));
        duplicate.StoredEtag.Should().Be(e1);
        duplicate.CurrentEtag.Should().BeNull();

        var e2 = await storage.WriteAsync(unit, Key1, new byte[] { 9 }, e1);
        e2.Should().NotBe(e1);

        var stale = await Conflict(() => storage.WriteAsync(unit, Key1, new byte[] { 10 }, e1));
        stale.StoredEtag.Should().Be(e2);
        stale.CurrentEtag.Should().Be(e1);
        stale.Unit.Should().Be(unit);

        await Conflict(() => storage.WriteAsync(unit, Key1, new byte[] { 10 }, "not-an-etag"));
        await Conflict(() => storage.WriteAsync(unit, Key2, new byte[] { 10 }, e2));

        (await storage.ReadAsync(unit, Key1)).State.Should().Equal(9);

        // Otra clave y otra unidad con la misma clave son registros distintos.
        await storage.WriteAsync(unit, Key2, new byte[] { 1 }, null);
        await storage.WriteAsync(Unit(), Key1, new byte[] { 2 }, null);
        (await storage.ReadAsync(unit, Key1)).State.Should().Equal(9);
    }

    public static async Task ClearLeavesATombstone(IGrainStorage storage)
    {
        var unit = Unit();

        (await storage.ClearAsync(unit, Key1, null)).Should().BeNull();

        var e1 = await storage.WriteAsync(unit, Key1, new byte[] { 1 }, null);

        await Conflict(() => storage.ClearAsync(unit, Key1, null));
        await Conflict(() => storage.ClearAsync(unit, Key1, e1 + "0"));

        var e2 = await storage.ClearAsync(unit, Key1, e1);
        e2.Should().NotBeNull().And.NotBe(e1);
        (await storage.ReadAsync(unit, Key1)).Should().Be(((byte[]?)null, e2));

        // Ni el etag anterior ni "sin registro" resucitan el estado borrado: la lapida conserva la version.
        await Conflict(() => storage.WriteAsync(unit, Key1, new byte[] { 2 }, e1));
        await Conflict(() => storage.WriteAsync(unit, Key1, new byte[] { 2 }, null));

        var e3 = await storage.WriteAsync(unit, Key1, new byte[] { 3 }, e2);
        var last = await storage.ReadAsync(unit, Key1);
        last.State.Should().Equal(3);
        last.Etag.Should().Be(e3);
    }

    /// <summary>
    /// Dos tablas son dos hosts sobre el mismo almacen: una activacion duplicada pierde por etag, se desaloja al salir y la siguiente
    /// llamada la recrea con el estado guardado; una tabla nueva (el host que sustituye a uno caido) tambien lo lee.
    /// </summary>
    public static async Task DuplicateActivationLosesAndReactivationReloads(IGrainStorage storage)
    {
        var unit = Unit();
        await using GrainTable<long, Account> hostA = new(900_000, 30_000), hostB = new(900_000, 30_000);

        using (var a = await Account.Enter(hostA, storage, unit, 1))
        {
            a.Grain.State.RecordExists.Should().BeFalse();
            a.Grain.State.Etag.Should().BeNull();
        }

        Account loser;

        using (var b = await Account.Enter(hostB, storage, unit, 1)) loser = b.Grain;

        using (var a = await Account.Enter(hostA, storage, unit, 1))
        {
            a.Grain.State.State.Value = 5;
            await a.Grain.State.WriteStateAsync();
            a.Grain.State.RecordExists.Should().BeTrue();
        }

        using (var b = await Account.Enter(hostB, storage, unit, 1))
        {
            b.Grain.State.State.Value = 7;
            await b.Invoking(t => t.Grain.State.WriteStateAsync().AsTask()).Should().ThrowAsync<GrainStateConflictException>();
        }

        loser.Disposed.Should().BeTrue();

        using (var b = await Account.Enter(hostB, storage, unit, 1))
        {
            b.Grain.Should().NotBeSameAs(loser);
            b.Grain.State.State.Value.Should().Be(5);
            b.Grain.State.State.Value = 6;
            await b.Grain.State.WriteStateAsync();
        }

        await using GrainTable<long, Account> hostC = new(900_000, 30_000);

        using (var c = await Account.Enter(hostC, storage, unit, 1))
        {
            c.Grain.State.State.Value.Should().Be(6);
            c.Grain.State.RecordExists.Should().BeTrue();
            await c.Grain.State.ClearStateAsync();
            c.Grain.State.State.Value.Should().Be(0);
            c.Grain.State.RecordExists.Should().BeFalse();
        }

        // B sigue con el etag de antes del borrado: su escritura no resucita el registro.
        using (var b = await Account.Enter(hostB, storage, unit, 1))
        {
            b.Grain.State.State.Value = 9;
            await b.Invoking(t => t.Grain.State.WriteStateAsync().AsTask()).Should().ThrowAsync<GrainStateConflictException>();
        }

        using (var b = await Account.Enter(hostB, storage, unit, 1))
        {
            b.Grain.State.State.Value.Should().Be(0);
            b.Grain.State.RecordExists.Should().BeFalse();
            b.Grain.State.Etag.Should().NotBeNull();
        }
    }

    static async Task<GrainStateConflictException> Conflict<T>(Func<ValueTask<T>> write) =>
        (await write.Invoking(w => w().AsTask()).Should().ThrowAsync<GrainStateConflictException>()).Which;

    /// <summary>
    /// Escrituras a la vez (un almacen puede agruparlas en una tanda): cada una compara su propio etag; de las que compiten por un mismo
    /// registro, con el mismo etag o sin registro, gana una y las demas ven el etag de la ganadora.
    /// </summary>
    public static async Task ConcurrentWritesCompareAndSetEach(IGrainStorage storage)
    {
        var unit = Unit();
        byte[][] keys = [.. Enumerable.Range(0, 64).Select(i => new byte[] { 9, (byte)i })];

        var first = await Task.WhenAll(keys.Select(k => storage.WriteAsync(unit, k, k, null).AsTask()));

        for (var i = 0; i < keys.Length; i++)
        {
            var read = await storage.ReadAsync(unit, keys[i]);
            read.State.Should().Equal(keys[i]);
            read.Etag.Should().Be(first[i]);
        }

        foreach (var (key, etag) in new[] { (keys[0], (string?)first[0]), (new byte[] { 8 }, null) })
        {
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
            {
                try
                {
                    return (Etag: await storage.WriteAsync(unit, key, new[] { (byte)i }, etag), Conflict: (GrainStateConflictException?)null);
                }
                catch (GrainStateConflictException e)
                {
                    return (Etag: (string?)null, Conflict: e);
                }
            }));

            var winner = outcomes.Where(o => o.Etag is not null).Should().ContainSingle().Which.Etag;
            outcomes.Where(o => o.Conflict is not null).Should().HaveCount(7).And.OnlyContain(o => o.Conflict!.StoredEtag == winner);
            (await storage.ReadAsync(unit, key)).Etag.Should().Be(winner);
        }
    }

    static string Unit() => "Test.IUnit." + Guid.NewGuid().ToString("N");
}

/// <summary>Almacenes externos de las pruebas: <c>LSL_TEST_REDIS</c>/<c>LSL_TEST_POSTGRES</c>, o los contenedores locales del banco.</summary>
static class TestStores
{
    public static readonly string Redis = Environment.GetEnvironmentVariable("LSL_TEST_REDIS") is { Length: > 0 } redis ? redis : "localhost:6379";

    public static readonly string Postgres = Environment.GetEnvironmentVariable("LSL_TEST_POSTGRES") is { Length: > 0 } postgres
        ? postgres
        : "Host=localhost;Port=5432;Username=bench;Password=bench;Database=orleans";

    // Destino sin contrasena para el motivo del salto (va a los registros de la CI).
    static string Display(Func<string> safe)
    {
        try { return safe(); } catch { return "(invalid connection string)"; }
    }

    /// <summary>Motivo para saltar las pruebas de Redis, o null si responde.</summary>
    public static readonly Lazy<string?> RedisSkip = new(() =>
    {
        try
        {
            var options = ConfigurationOptions.Parse(Redis);
            options.ConnectTimeout = 2000;
            options.AbortOnConnectFail = true;
            using var connection = ConnectionMultiplexer.Connect(options);
            connection.GetDatabase().Ping();
            return null;
        }
        catch (Exception e)
        {
            return $"Redis unreachable at '{Display(() => ConfigurationOptions.Parse(Redis).ToString(includePassword: false))}' (set LSL_TEST_REDIS): {e.GetType().Name}: {e.Message}";
        }
    });

    public static readonly Lazy<string?> PostgresSkip = new(() =>
    {
        try
        {
            using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Postgres) { Timeout = 3 }.ConnectionString);
            connection.Open();
            return null;
        }
        catch (Exception e)
        {
            return $"PostgreSQL unreachable at '{Display(() => new NpgsqlConnectionStringBuilder(Postgres) { Password = null }.ToString())}' (set LSL_TEST_POSTGRES): {e.GetType().Name}: {e.Message}";
        }
    });
}

/// <summary>Se salta, con el motivo, si Redis no responde.</summary>
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (TestStores.RedisSkip.Value is { } reason) Skip = reason;
    }
}

/// <summary>Se salta, con el motivo, si PostgreSQL no responde.</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (TestStores.PostgresSkip.Value is { } reason) Skip = reason;
    }
}
