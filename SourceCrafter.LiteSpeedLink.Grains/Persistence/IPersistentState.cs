namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Estado persistente de una activacion (como <c>IPersistentState&lt;T&gt;</c> de Orleans): se lee al activar, antes de la primera
/// llamada, y el grain lo guarda cuando quiere con <see cref="WriteStateAsync"/>. Una escritura con un <see cref="Etag"/> viejo lanza
/// <see cref="GrainStateConflictException"/> y la activacion se desaloja al terminar la llamada. Lectura, escritura y borrado van de uno en
/// uno por activacion (tambien desde miembros <c>[Interleave]</c>); <see cref="State"/> en si no se protege.
/// </summary>
public interface IPersistentState<TState>
{
    TState State { get; set; }

    /// <summary>Version del registro en el almacen; <see langword="null"/> si nunca existio.</summary>
    string? Etag { get; }

    /// <summary>Si el almacen tiene el estado (falso antes de la primera escritura y despues de <see cref="ClearStateAsync"/>).</summary>
    bool RecordExists { get; }

    ValueTask ReadStateAsync();

    ValueTask WriteStateAsync();

    /// <summary>Borra el estado del almacen y deja <see cref="State"/> nuevo.</summary>
    ValueTask ClearStateAsync();
}

/// <summary>
/// Grain de un host (<c>Replicas = 1</c>) con <c>[Grain(Storage = "nombre")]</c>: el codigo generado asigna <see cref="State"/>, ligado a
/// su clave y al <see cref="IGrainStorage"/> registrado con ese nombre, y lo lee antes de la primera llamada. <typeparamref name="TState"/>
/// es un tipo <c>[MemoryPackable]</c> con constructor sin parametros.
/// </summary>
public interface IPersistentGrain<TState>
{
    IPersistentState<TState> State { get; set; }
}
