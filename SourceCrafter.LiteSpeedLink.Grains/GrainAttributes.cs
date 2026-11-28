namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Unidad con una instancia por clave. Va en la clase del grain o en el contrato; <see cref="Replicas"/> y <see cref="Partitions"/>
/// solo en el contrato: el cliente generado solo ve el contrato y enruta con ellos.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, Inherited = false)]
public sealed class GrainAttribute : Attribute
{
    public int IdleTimeoutMs { get; set; } = 900_000;
    public int TurnTimeoutMs { get; set; } = 30_000;
    public bool Reentrant { get; set; }

    /// <summary>1 (un host, sin Raft), 3 o 5. Con mas de 1 la clase implementa <see cref="IGrainState{TState}"/>.</summary>
    public int Replicas { get; set; } = 1;

    /// <summary>Particiones de la unidad replicada, de 1 a 65536 (fijadas en compilacion en host y cliente).</summary>
    public int Partitions { get; set; } = 1024;

    /// <summary>
    /// Solo con <c>Replicas = 1</c>: clave del <see cref="IGrainStorage"/> <c>Singleton</c> del contenedor del host que guarda el estado;
    /// la clase implementa <see cref="IPersistentGrain{TState}"/>. Va en la clase o en el contrato (solo lo usa el host).
    /// </summary>
    public string? Storage { get; set; }
}

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class GrainKeyAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public sealed class InterleaveAttribute : Attribute;

/// <summary>Operacion de una unidad replicada que se compromete antes de responder; solo estas devuelven un valor.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DurableAttribute : Attribute;

/// <summary>
/// Estado replicado de un grain (<c>Replicas</c> &gt; 1): el codigo generado asigna <see cref="State"/> antes de cada llamada y lo lee
/// despues. <typeparamref name="TState"/> es un tipo <c>[MemoryPackable]</c> con constructor sin parametros.
/// </summary>
public interface IGrainState<TState>
{
    TState State { get; set; }
}
