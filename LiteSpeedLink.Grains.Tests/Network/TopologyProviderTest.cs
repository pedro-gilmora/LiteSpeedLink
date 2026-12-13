using System.Threading.Channels;

using FluentAssertions;

using LiteSpeedLink.Tests;

using SourceCrafter.LiteSpeedLink.Grains.Network;

namespace LiteSpeedLink.Grains.Tests;

// P4c: listas de hosts de una fuente explicita.
public class TopologyProviderTest
{
    static string Json(long epoch, int hosts, bool removeFirst = false) =>
        $$"""{ "Grains": { "Epoch": {{epoch}}, "MaxHosts": 4, "Founders": 3, "HostDownMs": 5000, "Hosts": [ {{string.Join(", ",
            Enumerable.Range(0, hosts).Select(i => $$"""{ "Address": "10.0.0.{{i + 1}}:5000", "Removed": {{(removeFirst && i == 0 ? "true" : "false")}} }"""))}} ] } }""";

    // El archivo se relee al cambiar; el mismo contenido, uno mal formado o uno sin seccion "Grains" no producen lista.
    [Fact]
    public async Task FileYieldsEachChangedList()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "grains.json");
        File.WriteAllText(path, Json(1, 3));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<GrainsOptions> lists = new GrainsTopologyFile(path, pollMs: 20).WatchAsync(stop.Token).GetAsyncEnumerator(stop.Token);

        (await lists.MoveNextAsync()).Should().BeTrue();
        lists.Current.Epoch.Should().Be(1);
        lists.Current.Hosts.Should().HaveCount(3);
        lists.Current.HostDownMs.Should().Be(5000);

        Task<bool> next = lists.MoveNextAsync().AsTask();
        File.WriteAllText(path, Json(1, 3));
        File.WriteAllText(path, "{ not json");
        File.WriteAllText(path, """{ "Other": {} }""");
        await Task.Delay(200);
        next.IsCompleted.Should().BeFalse("nothing usable changed");

        File.WriteAllText(path, Json(2, 4, removeFirst: true));
        (await next).Should().BeTrue();
        lists.Current.Epoch.Should().Be(2);
        lists.Current.Hosts[0].Removed.Should().BeTrue();
        lists.Current.Hosts.Should().HaveCount(4);
    }

    // Una lista que no sigue a la vigente (epoch menor, host quitado que vuelve) se cuenta y no cambia nada; la siguiente valida se aplica.
    [Fact]
    public async Task ClientFollowsValidListsAndCountsTheRest()
    {
        var ca = TestCertificates.CreateAuthority("CN=Provider Test CA");
        var client = TestCertificates.CreateClient(ca, "client", "grains-client");
        static GrainsOptions Options(long epoch, int hosts, bool removeFirst = false) => new()
        {
            Epoch = epoch, MaxHosts = 4, Founders = 3,
            Hosts = [.. Enumerable.Range(0, hosts).Select(i => new GrainsHostEntry { Address = $"10.0.0.{i + 1}:5000", Removed = removeFirst && i == 0 })],
        };

        await using GrainsClient grains = GrainsClient.Create(Options(1, 3), client, ca);
        var lists = Channel.CreateUnbounded<GrainsOptions>();
        using var stop = new CancellationTokenSource();
        Task follow = grains.FollowAsync(new ChannelProvider(lists.Reader), stop.Token);

        lists.Writer.TryWrite(Options(2, 4, removeFirst: true));
        lists.Writer.TryWrite(Options(1, 3));
        lists.Writer.TryWrite(Options(3, 4));
        lists.Writer.TryWrite(Options(4, 4, removeFirst: true));
        ClusterTestKit.Eventually(() => grains.Epoch == 4 && grains.RejectedTopologies == 2);

        stop.Cancel();
        await follow;
    }

    sealed class ChannelProvider(ChannelReader<GrainsOptions> reader) : IGrainTopologyProvider
    {
        public IAsyncEnumerable<GrainsOptions> WatchAsync(CancellationToken token) => reader.ReadAllAsync(token);
    }
}
