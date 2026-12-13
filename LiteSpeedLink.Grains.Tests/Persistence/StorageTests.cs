using FluentAssertions;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.DependencyInjection.MsConfiguration.Metadata;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Storage;

namespace LiteSpeedLink.Grains.Tests.Persistence;

/// <summary>
/// El cableado documentado: almacenes con nombre en el contenedor, con sus ajustes desde JSON (<c>[JsonSetting]</c>) inyectados por tipo
/// en el constructor.
/// </summary>
[JsonConfiguration("grains-settings", handleEnviroments: false)]
[JsonSetting<RedisGrainStorageOptions>("GrainStorage:Redis", nameFormat: "RedisSettings")]
[JsonSetting<PostgresGrainStorageOptions>("GrainStorage:Postgres", nameFormat: "PostgresSettings")]
[Singleton<IGrainStorage, RedisGrainStorage>("redis"), Singleton<IGrainStorage, PostgresGrainStorage>("postgres")]
[ServiceProvider]
public sealed partial class StorageSettingsProbe;

public sealed class StorageSettingsTest
{
    [Fact]
    public async Task StoragesTakeTheirOptionsFromJson()
    {
        await using var probe = new StorageSettingsProbe();

        probe.RedisSettings.KeyPrefix.Should().Be("app:grains");
        probe.PostgresSettings.Table.Should().Be("lsl_grain_state");
        // Npgsql no conecta al crear el almacen: basta para ver que el grafo se resuelve con los ajustes del JSON.
        probe.PostgresGrainStorage.Should().BeOfType<PostgresGrainStorage>();
    }
}

public sealed class MemoryGrainStorageTest
{
    readonly MemoryGrainStorage _storage = new();

    [Fact]
    public Task EtagsCompareAndSet() => StorageConformance.EtagsCompareAndSet(_storage);

    [Fact]
    public Task ClearLeavesATombstone() => StorageConformance.ClearLeavesATombstone(_storage);

    [Fact]
    public Task DuplicateActivationLosesAndReactivationReloads() => StorageConformance.DuplicateActivationLosesAndReactivationReloads(_storage);

    [Fact]
    public Task ConcurrentWritesCompareAndSetEach() => StorageConformance.ConcurrentWritesCompareAndSetEach(_storage);

    /// <summary>
    /// Un fallo de escritura que no es conflicto (almacen caido, tanda fallida, timeout): no se sabe si se guardo y el estado en memoria ya no
    /// es de fiar, asi que la activacion se desaloja y la siguiente llamada lee el almacen. Lo que cambio la llamada fallida no queda
    /// aplicado en memoria (si no, la siguiente escritura lo guardaria y un reintento del cliente lo aplicaria dos veces).
    /// </summary>
    [Fact]
    public async Task AFailedWriteEvictsTheActivation()
    {
        var storage = new FlakyStorage(_storage);
        var unit = "Test.IUnit." + Guid.NewGuid().ToString("N");
        await using GrainTable<long, Account> host = new(900_000, 30_000);
        Account failed;

        using (var a = await Account.Enter(host, storage, unit, 1))
        {
            failed = a.Grain;
            a.Grain.State.State.Value = 5;
            await a.Grain.State.WriteStateAsync();
            a.Grain.State.State.Value = 7;
            storage.FailNextWrite = true;
            await a.Invoking(t => t.Grain.State.WriteStateAsync().AsTask()).Should().ThrowAsync<IOException>();
        }

        failed.Disposed.Should().BeTrue();
        using (var a = await Account.Enter(host, storage, unit, 1))
        {
            a.Grain.Should().NotBeSameAs(failed);
            a.Grain.State.State.Value.Should().Be(5);
        }
    }

    sealed class FlakyStorage(IGrainStorage inner) : IGrainStorage
    {
        public bool FailNextWrite;

        public ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key) => inner.ReadAsync(unit, key);

        public ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag)
        {
            if (!FailNextWrite) return inner.WriteAsync(unit, key, state, etag);
            FailNextWrite = false;
            throw new IOException("Store unavailable.");
        }

        public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag) => inner.ClearAsync(unit, key, etag);
    }
}

/// <summary>Contra el Redis de <c>LSL_TEST_REDIS</c> (por defecto el contenedor local); se salta si no responde.</summary>
[Collection(nameof(GrainStoresCollection))]
public sealed class RedisGrainStorageTest : IAsyncLifetime
{
    RedisGrainStorage? _storage;

    // Solo si la prueba no se salta: el constructor de xUnit corre aunque el atributo la salte.
    RedisGrainStorage Storage => _storage ??= new(new() { ConnectionString = TestStores.Redis, KeyPrefix = "lsl:test" });

    [RedisFact]
    public Task EtagsCompareAndSet() => StorageConformance.EtagsCompareAndSet(Storage);

    [RedisFact]
    public Task ClearLeavesATombstone() => StorageConformance.ClearLeavesATombstone(Storage);

    [RedisFact]
    public Task DuplicateActivationLosesAndReactivationReloads() => StorageConformance.DuplicateActivationLosesAndReactivationReloads(Storage);

    [RedisFact]
    public Task ConcurrentWritesCompareAndSetEach() => StorageConformance.ConcurrentWritesCompareAndSetEach(Storage);

    [RedisFact]
    public Task UnitWithTheKeySeparatorIsRejected() => Assert.ThrowsAsync<ArgumentException>(() => Storage.ReadAsync("Test:IUnit", new byte[] { 1 }).AsTask());

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_storage is not null) await _storage.DisposeAsync();
    }
}

/// <summary>Contra el PostgreSQL de <c>LSL_TEST_POSTGRES</c> (por defecto el contenedor local); se salta si no responde.</summary>
[Collection(nameof(GrainStoresCollection))]
public sealed class PostgresGrainStorageTest : IAsyncLifetime
{
    PostgresGrainStorage? _storage;

    // Tabla propia de las pruebas: la crea el almacen si falta.
    PostgresGrainStorage Storage => _storage ??= new(new() { ConnectionString = TestStores.Postgres, Table = "lsl_grain_state_test" });

    [PostgresFact]
    public Task EtagsCompareAndSet() => StorageConformance.EtagsCompareAndSet(Storage);

    [PostgresFact]
    public Task ClearLeavesATombstone() => StorageConformance.ClearLeavesATombstone(Storage);

    [PostgresFact]
    public Task DuplicateActivationLosesAndReactivationReloads() => StorageConformance.DuplicateActivationLosesAndReactivationReloads(Storage);

    /// <summary>Las escrituras a la vez van en tandas (<c>NpgsqlBatch</c>): cada sentencia compara su etag y un conflicto no aborta las demas.</summary>
    [PostgresFact]
    public Task ConcurrentWritesCompareAndSetEach() => StorageConformance.ConcurrentWritesCompareAndSetEach(Storage);

    /// <summary>
    /// Una clave mayor de lo que admite el indice btree (~2,7 KB por fila) haria fallar su sentencia y con ella la tanda entera, con las
    /// escrituras de otros grains: se rechaza antes de encolarla (y al leer, asi una activacion con esa clave ni llega a escribir).
    /// </summary>
    [PostgresFact]
    public async Task OversizedKeyIsRejectedBeforeTheBatch()
    {
        var unit = "Test.IUnit." + Guid.NewGuid().ToString("N");
        var key = new byte[PostgresGrainStorage.MaxKeyBytes + 1];
        Random.Shared.NextBytes(key);
        Task<string>[] others = [.. Enumerable.Range(0, 16).Select(i => Storage.WriteAsync(unit, new byte[] { 7, (byte)i }, new byte[] { 1 }, null).AsTask())];

        await Assert.ThrowsAsync<ArgumentException>(() => Storage.WriteAsync(unit, key, new byte[] { 1 }, null).AsTask());
        await Task.WhenAll(others);
        await Assert.ThrowsAsync<ArgumentException>(() => Storage.ReadAsync(unit, key).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => Storage.ClearAsync(unit, key, "1").AsTask());
    }

    [Fact]
    public void TableNameIsAnIdentifier()
    {
        foreach (var table in new[] { "x; DROP TABLE y", "x\"; DROP TABLE y; --", "a.b.c", "1abc", "", "a b", new string('a', 64) })
            Assert.Throws<ArgumentException>(() => new PostgresGrainStorage(new() { ConnectionString = "Host=localhost", Table = table }));

        new PostgresGrainStorage(new() { ConnectionString = "Host=localhost", Table = "grains.lsl_state_1" }).Dispose();
    }

    /// <summary>
    /// PG-6: con 4 tandas en vuelo (una conexion cada una), 10 claves con 100 escrituras seguidas cada una (cada escritura espera la anterior y
    /// usa su etag) dejan el ultimo valor de cada clave; y de verdad hubo mas de una tanda a la vez.
    /// </summary>
    [PostgresFact]
    public async Task BatchesInFlightKeepPerKeyOrder()
    {
        var unit = "Test.IUnit." + Guid.NewGuid().ToString("N");
        await using var storage = new PostgresGrainStorage(new() { ConnectionString = TestStores.Postgres, Table = "lsl_grain_state_test", MaxBatchesInFlight = 4 });

        await Task.WhenAll(Enumerable.Range(0, 10).Select(async k =>
        {
            string? etag = null;
            for (int i = 1; i <= 100; i++) etag = await storage.WriteAsync(unit, new byte[] { (byte)k }, BitConverter.GetBytes(i), etag);
        }));

        for (int k = 0; k < 10; k++)
        {
            var read = await storage.ReadAsync(unit, new byte[] { (byte)k });
            BitConverter.ToInt32(read.State!).Should().Be(100, $"key {k} keeps its last write");
        }

        storage.PeakBatchesInFlight.Should().BeGreaterThan(1, "batches overlap with MaxBatchesInFlight = 4");
    }

    /// <summary>El nombre va entre comillas: una palabra reservada vale y las mayusculas cuentan.</summary>
    [PostgresFact]
    public async Task ReservedWordTableIsQuoted()
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(TestStores.Postgres);
        await using var drop = source.CreateCommand("DROP TABLE IF EXISTS \"Order\"");
        await drop.ExecuteNonQueryAsync();

        try
        {
            await using var storage = new PostgresGrainStorage(new() { ConnectionString = TestStores.Postgres, Table = "Order" });
            var etag = await storage.WriteAsync("Test.IUnit", new byte[] { 1 }, new byte[] { 2 }, null);
            var read = await storage.ReadAsync("Test.IUnit", new byte[] { 1 });

            read.State.Should().Equal(2);
            read.Etag.Should().Be(etag);
        }
        finally
        {
            await drop.ExecuteNonQueryAsync();
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_storage is not null) await _storage.DisposeAsync();
    }
}

/// <summary>Almacenes externos sin pruebas en paralelo: las simulaciones saturan el pool y los clientes vencen sus timeouts (5 s en Redis).</summary>
[CollectionDefinition(nameof(GrainStoresCollection), DisableParallelization = true)]
public sealed class GrainStoresCollection;
