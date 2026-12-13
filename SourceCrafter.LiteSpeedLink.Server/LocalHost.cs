namespace SourceCrafter.LiteSpeedLink;

/// <summary>Superficie <see cref="IAsyncDisposable"/> de un host <c>Local</c>, sea Memory o UDS.</summary>
public sealed class LocalHost(IDisposable inner) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        inner.Dispose();
        return default;
    }
}

/// <summary>
/// Host hospedado (<c>AddLiteSpeedLink</c>) cuyos parciales drenan al parar: deja de escuchar y espera a <paramref name="drain"/> (p. ej. las
/// llamadas de grains en curso y la liberacion de sus instancias), asi el <c>StopAsync</c> de la app vuelve con todo terminado y antes de
/// que la app libere los servicios que esas llamadas usan.
/// </summary>
public sealed class DrainingHost(IAsyncDisposable listener, Func<ValueTask> drain) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await listener.DisposeAsync().ConfigureAwait(false);
        await drain().ConfigureAwait(false);
    }
}
