namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// El etag de la activacion no es el del almacen (como <c>InconsistentStateException</c> de Orleans): otra activacion de la misma clave
/// escribio antes. La llamada falla con esta excepcion y la activacion se desaloja; la siguiente llamada vuelve a leer el estado.
/// </summary>
public sealed class GrainStateConflictException(string unit, string? storedEtag, string? currentEtag)
    : Exception($"Grain state of '{unit}' changed in the store: stored etag '{storedEtag ?? "(none)"}', activation etag '{currentEtag ?? "(none)"}'.")
{
    public string Unit { get; } = unit;

    /// <summary>Etag en el almacen, si el almacen lo conoce sin otra lectura.</summary>
    public string? StoredEtag { get; } = storedEtag;

    /// <summary>Etag con el que escribio la activacion.</summary>
    public string? CurrentEtag { get; } = currentEtag;
}
