using System.Net.Sockets;

namespace SourceCrafter.LiteSpeedLink.Client;

/// <summary>Cliente sobre Unix Domain Socket. Mismo canal multiplexado que TCP.</summary>
public sealed class UdsConnection(string path, bool coalesceStreams = true, Func<long, int>? maxMessageSize = null, ClientContinuations continuations = ClientContinuations.PerRead)
    : StreamConnection(coalesceStreams, maxMessageSize, continuations)
{
    private Socket? _socket;

    private protected override async Task<(Stream, string)> OpenAsync(CancellationToken token)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        _socket = socket;
        // Dueno del socket: al reconectar, liberar el flujo anterior cierra su socket.
        return (new NetworkStream(socket, ownsSocket: true), path);
    }

    private protected override void Close() => _socket?.Dispose();
}
