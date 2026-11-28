namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Almacen del estado de grains persistentes, registrado en el contenedor del host como <c>Singleton</c> con la clave que nombra
/// <c>[Grain(Storage)]</c>. Un registro por (<c>unit</c>, <c>key</c>) con su etag; cada escritura o borrado compara el etag y da uno nuevo.
/// <list type="bullet">
/// <item><c>etag</c> <see langword="null"/>: se espera que el registro no exista.</item>
/// <item>Etag distinto del guardado: <see cref="GrainStateConflictException"/>, sin cambios.</item>
/// <item>El borrado deja una lapida con etag nuevo (estado <see langword="null"/>): una activacion con el etag anterior no puede
/// resucitar el registro.</item>
/// </list>
/// </summary>
public interface IGrainStorage
{
    /// <summary>El estado (<see langword="null"/> si no hay registro o esta borrado) y su etag (<see langword="null"/> si nunca existio).</summary>
    ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key);

    /// <summary>Guarda <paramref name="state"/> si el etag coincide y devuelve el nuevo. No retiene <paramref name="state"/> al volver.</summary>
    ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag);

    /// <summary>Borra el estado si el etag coincide; devuelve el etag de la lapida, o <see langword="null"/> si no habia registro.</summary>
    ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag);
}
