using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Fuente explicita de listas de hosts (P4c): cada lista la decide quien la publica (un operador, un orquestador); no hay descubrimiento.
/// Debe ser una sola fuente autoritativa y versionada para todo el cluster: dos listas distintas con el mismo epoch no se detectan.
/// <see cref="GrainsNode.FollowAsync"/> y <see cref="GrainsClient.FollowAsync"/> aplican cada lista que llega.
/// </summary>
public interface IGrainTopologyProvider
{
    /// <summary>La lista vigente al empezar y despues cada cambio, hasta <paramref name="token"/>.</summary>
    IAsyncEnumerable<GrainsOptions> WatchAsync(CancellationToken token);
}

/// <summary>
/// Lista de hosts en un archivo JSON con la seccion <c>"Grains"</c> (la misma forma que el appsettings), releida cuando cambia. El archivo
/// es de confianza: protegerlo como la configuracion del host. Un archivo de mas de <see cref="MaxBytes"/>, mal formado o a medio escribir
/// se ignora hasta el siguiente cambio (escribirlo de forma atomica: a un temporal y renombrar).
/// </summary>
public sealed class GrainsTopologyFile(string path, int pollMs = 1000) : IGrainTopologyProvider
{
    public const int MaxBytes = 1024 * 1024;

    public async IAsyncEnumerable<GrainsOptions> WatchAsync([EnumeratorCancellation] CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pollMs, 1);
        byte[]? last = null;
        // ponytail: sondeo cada pollMs (FileSystemWatcher pierde eventos en algunos sistemas de archivos y en volumenes de red).
        while (!token.IsCancellationRequested)
        {
            if (TryRead(out byte[]? content, out GrainsOptions? options) && (last is null || !CryptographicOperations.FixedTimeEquals(last, SHA256.HashData(content))))
            {
                last = SHA256.HashData(content);
                yield return options;
            }

            try
            {
                await Task.Delay(pollMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
        }
    }

    bool TryRead([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? content, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out GrainsOptions? options)
    {
        content = null;
        options = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxBytes) return false;
            content = File.ReadAllBytes(path);
            if (content.Length > MaxBytes) return false;
            using JsonDocument document = JsonDocument.Parse(content);
            if (!document.RootElement.TryGetProperty("Grains", out JsonElement grains)) return false;
            options = grains.Deserialize(GrainsJson.Default.GrainsOptions);
            return options is not null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}

[JsonSourceGenerationOptions(ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GrainsOptions))]
internal sealed partial class GrainsJson : JsonSerializerContext;
