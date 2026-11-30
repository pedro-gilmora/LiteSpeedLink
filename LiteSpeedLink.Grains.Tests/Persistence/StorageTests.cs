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
    /// Una escritura sola va en linea y las que llegan mientras tanto salen en la tanda siguiente: rondas de 1 a 4 escrituras a la vez
    /// terminan todas (ninguna queda en la cola sin vaciado al soltar el turno) con su version.
    /// </summary>
    [PostgresFact]
    public async Task InlineAndBatchedWritesHandOff()
    {
        var unit = "Test.IUnit." + Guid.NewGuid().ToString("N");

        for (var round = 0; round < 200; round++)
        {
            var writes = Enumerable.Range(0, 1 + round % 4).Select(i => Storage.WriteAsync(unit, new byte[] { (byte)i, (byte)round }, new byte[] { 1 }, null).AsTask());
            (await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(10))).Should().OnlyContain(etag => etag == "1");
        }
    }

    [Fact]
    public void TableNameIsAnIdentifier()
    {
        foreach (var table in new[] { "x; DROP TABLE y", "x\"; DROP TABLE y; --", "a.b.c", "1abc", "", "a b", new string('a', 64) })
            Assert.Throws<ArgumentException>(() => new PostgresGrainStorage(new() { ConnectionString = "Host=localhost", Table = table }));

        new PostgresGrainStorage(new() { ConnectionString = "Host=localhost", Table = "grains.lsl_state_1" }).Dispose();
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
