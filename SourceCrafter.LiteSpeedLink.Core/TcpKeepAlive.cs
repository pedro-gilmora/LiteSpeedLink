using System.Net.Sockets;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// TCP keepalive de una conexion: tras <see cref="TimeSeconds"/> sin trafico el SO sondea al par cada <see cref="IntervalSeconds"/>, y tras
/// <see cref="RetryCount"/> sondas sin respuesta la conexion falla (su lectura pendiente da error). Detecta un par medio abierto (maquina
/// apagada, red cortada: sin RST) aunque la conexion este ociosa. Solo sondea conexiones ociosas: sin coste por llamada. Desactivado si no se
/// pide (<c>TcpConnection.KeepAlive</c>, <c>keepAlive</c> de <c>Server.StartTcpServer</c>).
/// </summary>
public readonly struct TcpKeepAlive : IEquatable<TcpKeepAlive>
{
    public TcpKeepAlive(int timeSeconds, int intervalSeconds, int retryCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(intervalSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryCount, 1);
        (TimeSeconds, IntervalSeconds, RetryCount) = (timeSeconds, intervalSeconds, retryCount);
    }

    public int TimeSeconds { get; }

    public int IntervalSeconds { get; }

    public int RetryCount { get; }

    /// <summary>Activa el keepalive del socket con estos valores (antes de conectar o justo tras aceptar).</summary>
    public void Apply(Socket socket)
    {
        if (TimeSeconds < 1) throw new InvalidOperationException("default(TcpKeepAlive) has no values; use its constructor.");

        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, TimeSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, IntervalSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, RetryCount);
    }

    public bool Equals(TcpKeepAlive other) => (TimeSeconds, IntervalSeconds, RetryCount) == (other.TimeSeconds, other.IntervalSeconds, other.RetryCount);

    public override bool Equals(object? obj) => obj is TcpKeepAlive other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(TimeSeconds, IntervalSeconds, RetryCount);

    public override string ToString() => $"TcpKeepAlive({TimeSeconds} s, every {IntervalSeconds} s, {RetryCount} probes)";
}
