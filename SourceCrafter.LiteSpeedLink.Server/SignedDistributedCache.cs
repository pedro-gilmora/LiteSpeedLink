using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Distributed;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Decorador opcional de L2 para almacenes que no son de confianza (Redis, SQL Server, ...): cada valor se guarda como
/// <c>tag(HMAC-SHA256) ‖ valor</c>, con una clave derivada de la clave de L2 (un valor movido a otra clave no vale). Un valor sin firma
/// valida es un fallo de cache: <see cref="DistributedServerCache"/> lo recalcula y lo sobrescribe.
/// </summary>
public sealed class SignedDistributedCache(IDistributedCache inner, ReadOnlyMemory<byte> key) : IDistributedCache
{
    const int TagSize = HMACSHA256.HashSizeInBytes;

    readonly IDistributedCache _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    readonly byte[] _key = key.Length >= TagSize
        ? key.ToArray()
        : throw new ArgumentException($"The signing key must be at least {TagSize} bytes.", nameof(key));

    public byte[]? Get(string key) => Open(key, _inner.Get(key));
    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
        Open(key, await _inner.GetAsync(key, token).ConfigureAwait(false));
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _inner.Set(key, Seal(key, value), options);
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
        _inner.SetAsync(key, Seal(key, value), options, token);
    public void Refresh(string key) => _inner.Refresh(key);
    public Task RefreshAsync(string key, CancellationToken token = default) => _inner.RefreshAsync(key, token);
    public void Remove(string key) => _inner.Remove(key);
    public Task RemoveAsync(string key, CancellationToken token = default) => _inner.RemoveAsync(key, token);

    byte[]? Open(string key, byte[]? stored)
    {
        if (stored is not { Length: >= TagSize }) return null;
        Span<byte> tag = stackalloc byte[TagSize];
        Sign(key, stored.AsSpan(TagSize), tag);
        return CryptographicOperations.FixedTimeEquals(tag, stored.AsSpan(0, TagSize)) ? stored.AsSpan(TagSize).ToArray() : null;
    }

    byte[] Seal(string key, byte[] value)
    {
        var stored = new byte[TagSize + value.Length];
        value.CopyTo(stored, TagSize);
        Sign(key, value, stored.AsSpan(0, TagSize));
        return stored;
    }

    // Claves de L2 de DistributedServerCache: cortas y de longitud fija, en la pila; una mas larga (usuario directo del decorador) va al heap.
    void Sign(string key, ReadOnlySpan<byte> value, Span<byte> tag)
    {
        int max = Encoding.UTF8.GetMaxByteCount(key.Length);
        Span<byte> name = max <= 512 ? stackalloc byte[512] : new byte[max];
        Span<byte> entryKey = stackalloc byte[TagSize];
        HMACSHA256.HashData(_key, name[..Encoding.UTF8.GetBytes(key, name)], entryKey);
        HMACSHA256.HashData(entryKey, value, tag);
    }
}
