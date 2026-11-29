using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// <see cref="PlacedRouter{TKey, TCodec}"/> contra hosts falsos en 127.0.0.1-3 (texto plano salvo donde se dice): que hosts se prueban y
/// que llamadas se repiten en otro host ante cada fallo.
/// </summary>
public sealed class PlacedRouterTest
{
    const int Unit = 77;
    const int Partitions = 16;
    const long UserOp = 12345;

    static ValueTask<long> Call(PlacedRouter<long, LongCodec> router, long key, CancellationToken token = default) =>
        new PlacedCallSite<long, LongCodec>(router, key).GetRawAsync<long, long>(UserOp, key,
            static (writer, k) =>
            {
                BinaryPrimitives.WriteInt64LittleEndian(writer.GetSpan(8), k);
                writer.Advance(8);
            },
            static span => BinaryPrimitives.ReadInt64LittleEndian(span), token);

    static int[] RanksOf(GrainsOptions options, long key)
    {
        var topology = new GrainTopology(options.Epoch, [.. options.Hosts.Select(h => new GrainHostInfo(h.Address, null))]);
        var ranks = new int[topology.Count];
        Placement.Replicas(topology, Unit, Placement.Partition<long, LongCodec>(key, Partitions), ranks);
        return ranks;
    }

    /// <summary>
    /// El dueno corta su conexion sin llamada en vuelo y despues acepta sin responder nunca: el aviso de LSL lo deja sospechoso antes de la
    /// siguiente llamada, que va directa al siguiente por rango (sin el aviso, iria al dueno y se quedaria esperando).
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task ALostConnectionSkipsTheHostBeforeTheNextCall()
    {
        await using var peers = new FakePeers(3);
        GrainsOptions options = peers.Options();
        await using GrainsClient grains = GrainsClient.CreatePlaintext(options);
        PlacedRouter<long, LongCodec> router = grains.Placed<long, LongCodec>(Unit, Partitions);
        var lost = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        grains.HostLost += host => lost.TrySetResult(host);

        const long key = 1;
        int[] ranks = RanksOf(options, key);
        (await Call(router, key).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(FakePeer.Result);
        peers[ranks[0]].Requests.Should().ContainSingle();

        peers[ranks[0]].Behavior = FakePeer.Mode.Stuck;
        peers[ranks[0]].DropAll();
        (await lost.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(ranks[0]);

        int accepted = peers[ranks[0]].Accepted;
        (await Call(router, key).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(FakePeer.Result);
        peers[ranks[0]].Accepted.Should().Be(accepted, "the lost owner is not tried again");
        peers[ranks[1]].Requests.Should().ContainSingle();
    }
}

/// <summary>N <see cref="FakePeer"/> en 127.0.0.1..N (la topologia exige una IP por host) y sus opciones de cluster (epoch 1).</summary>
internal sealed class FakePeers(int count) : IAsyncDisposable
{
    readonly FakePeer[] _peers = [.. Enumerable.Range(0, count).Select(i => new FakePeer($"127.0.0.{i + 1}"))];

    public FakePeer this[int index] => _peers[index];

    public GrainsOptions Options() => new()
    {
        Epoch = 1,
        Hosts = [.. _peers.Select(p => new GrainsHostEntry { Address = $"{p.Ip}:{p.Port}" })],
    };

    public ValueTask DisposeAsync()
    {
        foreach (FakePeer peer in _peers) _ = peer.DisposeAsync();
        return default;
    }
}

/// <summary>
/// Host falso de <see cref="IGrainsPeer"/> sobre TCP sin TLS: guarda cada peticion (<c>[opId][cuerpo de Invoke]</c>, sin la trama) y
/// responde segun <see cref="Behavior"/> (leido al aceptar en <see cref="Mode.Stuck"/>/<see cref="Mode.Reject"/>, y en cada peticion).
/// </summary>
internal sealed class FakePeer : IAsyncDisposable
{
    public enum Mode
    {
        /// <summary>Responde <see cref="Reply"/>.</summary>
        Answer,
        /// <summary>Lee la peticion y corta la conexion sin responder (quizas la ejecuto).</summary>
        Drop,
        /// <summary>Responde con la trama de cierre (no procesada: el cliente la reintenta en otra conexion).</summary>
        CloseFrame,
        /// <summary>Acepta y no lee nunca.</summary>
        Stuck,
        /// <summary>Acepta y corta al momento (antes de cualquier handshake).</summary>
        Reject,
    }

    public const long Result = 42;

    readonly TcpListener _listener;
    readonly CancellationTokenSource _stop = new();
    readonly List<TcpClient> _open = [];
    int _accepted;

    public FakePeer(string ip)
    {
        Ip = ip;
        _listener = new TcpListener(IPAddress.Parse(ip), 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public string Ip { get; }

    public int Port { get; }

    public volatile Mode Behavior;

    /// <summary>Cuerpo de la respuesta de Invoke (el <c>byte[]</c> que devuelve el host) a partir de la unidad; por defecto Ok colocado con <see cref="Result"/>.</summary>
    public Func<int, byte[]> Reply { get; set; } = static _ =>
    {
        var reply = new byte[9];
        BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(1), Result);
        return reply;
    };

    public ConcurrentQueue<byte[]> Requests { get; } = new();

    public int Accepted => Volatile.Read(ref _accepted);

    /// <summary>Cierra las conexiones abiertas (como un host que cae).</summary>
    public void DropAll()
    {
        lock (_open)
        {
            foreach (TcpClient client in _open) client.Dispose();
            _open.Clear();
        }
    }

    async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _accepted);
                if (Behavior == Mode.Reject)
                {
                    client.Client.LingerState = new LingerOption(true, 0);
                    client.Dispose();
                    continue;
                }

                lock (_open) _open.Add(client);
                if (Behavior != Mode.Stuck) _ = ServeAsync(client);
            }
        }
        catch
        {
            // Parada.
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        try
        {
            NetworkStream stream = client.GetStream();
            PipeReader reader = PipeReader.Create(stream);
            while (true)
            {
                ReadResult result = await reader.ReadAsync(_stop.Token);
                ReadOnlySequence<byte> buffer = result.Buffer;
                while (Framing.TryReadFrame(ref buffer, out int id, out ReadOnlySequence<byte> content))
                {
                    byte[] request = content.ToArray();
                    Requests.Enqueue(request);
                    switch (Behavior)
                    {
                        case Mode.Drop:
                            client.Dispose();
                            return;
                        case Mode.CloseFrame:
                            await stream.WriteAsync(Frame(0, []));
                            break;
                        default:
                            await stream.WriteAsync(Response(id, Reply(BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(Framing.OpIdSize + sizeof(long))))));
                            break;
                    }
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
                if (result.IsCompleted) return;
            }
        }
        catch
        {
            // Conexion cerrada.
        }
    }

    // Respuesta Success de LSL con el byte[] de MemoryPack: [longitud, 4 bytes LE][bytes].
    static byte[] Response(int id, byte[] reply)
    {
        var content = new byte[Framing.StatusSize + sizeof(int) + reply.Length];
        content[0] = (byte)ResponseStatus.Success;
        BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(Framing.StatusSize), reply.Length);
        reply.CopyTo(content.AsSpan(Framing.StatusSize + sizeof(int)));
        return Frame(id, content);
    }

    static byte[] Frame(int id, ReadOnlySpan<byte> content)
    {
        var frame = new byte[Framing.LengthSize(Framing.CorrelationIdSize + content.Length) + Framing.CorrelationIdSize + content.Length];
        content.CopyTo(frame.AsSpan(Framing.WriteFrameHeader(frame, id, content.Length)));
        return frame;
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        DropAll();
        _stop.Dispose();
        return default;
    }
}
