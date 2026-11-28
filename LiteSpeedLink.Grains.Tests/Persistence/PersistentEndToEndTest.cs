using System.Net;

using FluentAssertions;

using MemoryPack;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Grains.Tests.Persistence;

/// <summary>
/// Cargador real: un grain persistente (<c>[Grain(Storage)]</c>) servido por hosts TCP sobre un mismo almacen, como silos de Orleans con
/// un proveedor de estado comun.
/// </summary>
[Collection(nameof(GrainsEndToEndCollection))]
public sealed class PersistentEndToEndTest
{
    static WalletLink Link(EndPoint endpoint) => new("127.0.0.1", ((IPEndPoint)endpoint).Port);

    [Fact]
    public async Task StateSurvivesTheHostAndADuplicateActivationIsEvicted()
    {
        SharedWalletStorage.Inner = new MemoryGrainStorage();

        var first = WalletHost.Start(0);

        try
        {
            var link = Link(first.LocalEndpoint);
            (await link.Wallet.DepositAsync(1, 5)).Should().Be(5);
            (await link.Wallet.DepositAsync(1, 2)).Should().Be(7);
            (await link.Wallet.BalanceAsync(2)).Should().Be(0);
        }
        finally
        {
            first.Stop();
        }

        var second = WalletHost.Start(0);
        var third = WalletHost.Start(0);

        try
        {
            var two = Link(second.LocalEndpoint);
            var three = Link(third.LocalEndpoint);

            // Otro host activa la clave y lee el estado guardado; el tercero tambien: activacion duplicada, como en Orleans durante un
            // cambio de membresia.
            (await two.Wallet.BalanceAsync(1)).Should().Be(7);
            (await three.Wallet.BalanceAsync(1)).Should().Be(7);

            (await two.Wallet.DepositAsync(1, 3)).Should().Be(10);

            // El etag de la duplicada es viejo: la llamada falla con el conflicto (LSL lleva el mensaje del host) y la activacion se desaloja.
            var conflict = await Assert.ThrowsAnyAsync<Exception>(() => three.Wallet.DepositAsync(1, 1).AsTask());
            Assert.Contains("Grain state of 'LiteSpeedLink.Grains.Tests.Persistence.IWallet' changed in the store", conflict.Message);

            // Sin desalojo veria su propio 8 sin guardar; la nueva activacion lee el 10 del almacen.
            (await three.Wallet.BalanceAsync(1)).Should().Be(10);
            (await three.Wallet.DepositAsync(1, 1)).Should().Be(11);
        }
        finally
        {
            second.Stop();
            third.Stop();
        }
    }
}

public interface IWallet : IServiceUnit
{
    ValueTask<long> Deposit([GrainKey] long id, long amount);

    long Balance([GrainKey] long id);
}

[MemoryPackable]
public sealed partial class WalletState
{
    public long Balance { get; set; }
}

[Grain(Storage = "wallets")]
public sealed class Wallet : IWallet, IPersistentGrain<WalletState>
{
    public IPersistentState<WalletState> State { get; set; } = null!;

    public async ValueTask<long> Deposit(long id, long amount)
    {
        State.State.Balance += amount;
        await State.WriteStateAsync();
        return State.State.Balance;
    }

    public long Balance(long id) => State.State.Balance;
}

/// <summary>El almacen comun de los hosts de la prueba (cada host tiene su contenedor).</summary>
public sealed class SharedWalletStorage : IGrainStorage
{
    internal static MemoryGrainStorage Inner = new();

    public ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key) => Inner.ReadAsync(unit, key);

    public ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag) => Inner.WriteAsync(unit, key, state, etag);

    public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag) => Inner.ClearAsync(unit, key, etag);
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider(exportTransients: true), Transient<IWallet, Wallet>,
 Singleton<IGrainStorage, SharedWalletStorage>("wallets")]
public partial class WalletHost;

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<IWallet>, ServiceProvider]
public sealed partial class WalletLink;
