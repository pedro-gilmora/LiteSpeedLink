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

    /// <summary>1 (un host, sin Raft), 3 o 5. Con mas de 1 la clase deriva de <see cref="Grain{TState}"/>.</summary>
    public int Replicas { get; set; } = 1;

    /// <summary>Particiones de la unidad replicada, de 1 a 65536 (fijadas en compilacion en host y cliente).</summary>
    public int Partitions { get; set; } = 1024;

    /// <summary>
    /// Id de la unidad en el cluster (replicada o colocada), positivo y fijo. 0 (por defecto) lo deriva del nombre completo del contrato, asi
    /// que renombrar el contrato o su namespace mueve la colocacion de todo su estado (y, con estado persistido, lo deja huerfano): fijarlo
    /// antes de desplegar. Solo en el contrato, como <see cref="Replicas"/> y <see cref="Partitions"/>.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// Solo con <c>Replicas = 1</c>: clave del <see cref="IGrainStorage"/> <c>Singleton</c> del contenedor del host que guarda el estado;
    /// la clase implementa <see cref="IPersistentGrain{TState}"/>. Va en la clase o en el contrato (solo lo usa el host).
    /// </summary>
    public string? Storage { get; set; }

    /// <summary>
    /// Solo en el contrato, con <c>Replicas</c> &gt; 1: donde guarda cada replica su log Raft. Ver <see cref="GrainDurability"/>.
    /// </summary>
    public GrainDurability Durability { get; set; }
}

/// <summary>Durabilidad del log Raft de una unidad replicada en cada host (fijada en compilacion).</summary>
public enum GrainDurability
{
    /// <summary>
    /// Log y snapshots en el WAL del host (<c>StatePath</c>), escritos antes de que salga ningun mensaje y con fsync cada
    /// <c>LocalLogFlushMs</c>. Un reinicio (incluido el del cluster entero) conserva el estado y la replica vuelve como votante. Ventana
    /// de perdida: un corte de luz en un host junto con perder otra replica de la misma particion antes del siguiente fsync.
    /// </summary>
    LocalLog,

    /// <summary>Como <see cref="LocalLog"/> con fsync antes de que salga ningun mensaje (sin ventana; ~1 ms mas por lote).</summary>
    LocalLogSync,

    /// <summary>Solo en memoria: un reinicio vuelve como aprendiz vacio y el cluster entero reiniciado pierde el estado.</summary>
    Memory,
}

/// <summary>
/// Coloca las unidades <c>[Grain]</c> de un solo host (<c>Replicas = 1</c>) del contenedor en los hosts de la topologia de grains, como
/// Orleans: una activacion por clave en todo el cluster, en el host de rango 0 de su particion, y en el siguiente por rango si ese no
/// responde (el nuevo lee el estado persistido; los etags protegen el estado si dos activaciones coinciden). A lo sumo una vez, sin Raft,
/// dedup ni repeticion. Va en el host y en el cliente, generados de los mismos contratos:
/// <list type="bullet">
/// <item>Host: sus unidades se sirven tambien por el <c>GrainsNode</c> (implementar <c>ConfigureGrains()</c>; sin unidades replicadas no
/// hace falta <c>StatePath</c>), cada llamada en la <c>GrainTable</c> del host, que acepta cualquier clave.</item>
/// <item>Cliente: las llamadas con clave van al dueno por el <c>GrainsClient</c> (<c>new Link(...) { Grains = grains }</c>), nunca por la
/// conexion LSL. El <c>[Grain]</c> va en el contrato, que es lo que el cliente ve.</item>
/// </list>
/// Sin el atributo, P1 sigue siendo un solo host y su salida no cambia.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class GrainClusterAttribute : Attribute;

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class GrainKeyAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public sealed class InterleaveAttribute : Attribute;

/// <summary>Operacion de una unidad replicada que se compromete antes de responder; solo estas devuelven un valor.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DurableAttribute : Attribute;

/// <summary>
/// Lectura de una unidad replicada (spec 6.12): devuelve un valor, no se graba en el log ni usa seq, y el handler corre sobre una copia
/// del estado comprometido de la clave (lo que mute se descarta). Con <see cref="MaxStalenessMs"/> 0 (por defecto) es linealizable: la sirve
/// el lider con lease. Con mas, cualquier replica que estuvo al dia con su lider hace como mucho ese tiempo (mas el retardo de un mensaje),
/// tambien durante una eleccion. Una escritura confirmada como input se ve cuando se compromete (normalmente en una ronda).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ReadOnlyAttribute : Attribute
{
    public int MaxStalenessMs { get; set; }
}

/// <summary>
/// Base de un grain replicado (<c>Replicas</c> &gt; 1): el codigo generado asigna <see cref="State"/> antes de cada llamada y lo lee
/// despues. <typeparamref name="TState"/> es un tipo <c>[MemoryPackable]</c> con constructor sin parametros. La clase solo aporta
/// comportamiento y dependencias (una instancia por llamada): un campo suyo seria estado sin replicar.
/// </summary>
public abstract class Grain<TState>
{
    public TState State { get; set; } = default!;
}

/// <summary>
/// Grain replicado que publica eventos a los suscriptores de su clave (spec 6.9). Los eventos van en la misma entrada del log que el
/// estado de la llamada: se comprometen o se pierden con el. <typeparamref name="TEvent"/> es <c>[MemoryPackable]</c>, una union de
/// C# 15 o un <c>[MemoryPackUnion]</c>; con varios tipos de evento, una union.
/// </summary>
public abstract class Grain<TState, TEvent> : Grain<TState>
{
    /// <summary>Del codigo generado: la lista de la llamada en curso (null fuera de ella).</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public List<TEvent>? PublishedEvents { get; set; }

    /// <summary>Publica en la llamada en curso; fuera de ella (una tarea que sobrevive al handler) lanza.</summary>
    protected void Publish(TEvent e) =>
        (PublishedEvents ?? throw new InvalidOperationException("Publish is only valid while the grain's handler runs.")).Add(e);

    /// <summary>Cuerpo de una operacion de suscripcion: nunca se ejecuta, el host generado la sirve desde la ventana de eventos.</summary>
    protected static IAsyncEnumerable<GrainEvent<TEvent>> Subscription() => throw new NotSupportedException("Grain subscriptions are served by the generated grains host.");
}

/// <summary>Posicion de un evento: termino e indice de su entrada del log y su numero dentro de ella (spec 6.9).</summary>
public readonly record struct GrainPosition(long Term, long Index, int Ordinal);

/// <summary>
/// Elemento de una suscripcion. Con <see cref="IsRewind"/>, descartar lo recibido despues de <see cref="Position"/> (eventos de entradas
/// que el nuevo lider no tenia) y seguir; <see cref="Value"/> no vale.
/// </summary>
public readonly record struct GrainEvent<TEvent>(GrainPosition Position, TEvent Value, bool IsRewind);
