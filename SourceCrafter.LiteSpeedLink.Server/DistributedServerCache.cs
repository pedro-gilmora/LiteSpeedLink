using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Distributed;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Segundo nivel de [ServerCache(Distributed = true)]: lo llama el host generado solo desde el lider del single-flight,
/// tras fallar el primer nivel. Guarda los mismos bytes de respuesta que <see cref="ServerCacheManager"/>.
/// </summary>
// ponytail: un error de L2 (red, almacen caido) se traga y cuenta como fallo de cache; sin log ni corte de circuito.
public static class DistributedServerCache
{
    /// <summary>
    /// <c>lsl:{opId}:{SHA-256 de la clave}</c>: longitud fija para cualquier almacen; el opId cambia con la firma, asi que
    /// un despliegue con otro contrato no lee bytes de otro formato.
    /// </summary>
    public static string Key(long operation, ReadOnlyMemory<byte> key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(key.Span, hash);
        return "lsl:" + operation.ToString("x") + ":" + Convert.ToHexString(hash);
    }

    public static async ValueTask<byte[]?> GetAsync(IDistributedCache cache, string key, CancellationToken token)
    {
        try
        {
            var value = await cache.GetAsync(key, token).ConfigureAwait(false);
            // Un valor que no cabe en una respuesta es un fallo de cache: el handler lo recalcula y lo sobrescribe.
            return value is { Length: > Framing.MaxResponseBody } ? null : value;
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    public static async ValueTask SetAsync(IDistributedCache cache, string key, ReadOnlyMemory<byte> response, int durationMs, CancellationToken token)
    {
        var bytes = MemoryMarshal.TryGetArray(response, out var segment) && segment is { Offset: 0, Array: { } array } && array.Length == segment.Count
            ? array
            : response.ToArray();

        try
        {
            await cache.SetAsync(key, bytes, new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMilliseconds(durationMs) }, token)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!token.IsCancellationRequested) { }
    }
}
