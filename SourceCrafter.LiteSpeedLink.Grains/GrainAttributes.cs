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

    /// <summary>
    /// Solo en el contrato, con <see cref="Replicas"/> &gt; 1: votantes como mucho (impar, &gt;= <see cref="Replicas"/>; 0 = Replicas). Con
    /// mas hosts disponibles, el lider de cada particion crece hasta aqui con cambios de membresia de un servidor (P4c); Replicas es el
    /// minimo y la configuracion de arranque. Mas votantes toleran mas caidas y hacen cada escritura algo mas lenta (mayoria mayor).
    /// </summary>
    public int MaxReplicas { get; set; }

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

    /// <summary>
    /// Solo en el contrato, con <c>Replicas</c> &gt; 1: que replica el log (spec 6.1). Ver <see cref="GrainReplication"/>.
    /// </summary>
    public GrainReplication Replication { get; set; }
}

/// <summary>Que lleva cada entry del log de una unidad replicada (fijado en compilacion).</summary>
public enum GrainReplication
{
    /// <summary>El estado serializado de la clave, una vez por clave y lote. Los handlers pueden ser cualquier codigo.</summary>
    State,

    /// <summary>
    /// La llamada (operacion, reloj y args), sin serializar el estado: cada replica lo materializa al necesitarlo reaplicando los handlers.
    /// Los handlers deben ser deterministas y sincronos: usar <c>Clock</c> y <c>Random</c> del grain, nunca el reloj, el azar ni la E/S
    /// de la maquina (el generador avisa de los casos comunes).
    /// </summary>
    Log,
}

/// <summary>Durabilidad del log Raft de una unidad replicada en cada host (fijada en compilacion).</summary>
public enum GrainDurability
{
    /// <summary>
    /// Log y snapshots en el WAL del host (<c>StatePath</c>), escritos antes de que salga ningun mensaje y con fsync periodico
    /// programado cada <c>LocalLogFlushMs</c>. La ejecucion del timer y el fsync pueden retrasarse: no es un limite estricto de la
    /// ventana de perdida. Un reinicio (incluido el del cluster entero) conserva el estado y la replica vuelve como votante. Ventana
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
/// <item>Cliente: las llamadas con clave van al dueno por el <c>GrainsClient</c> (<c>new Link { Grains = grains }</c>; sin host ni puerto
/// de LSL si todas sus unidades van al cluster), nunca por la conexion LSL. El <c>[Grain]</c> va en el contrato, que es lo que el cliente ve.</item>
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

    /// <summary>Del codigo generado: la llamada en curso.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public IGrainCallContext? Context { get; set; }

    /// <summary>
    /// Reloj de la llamada en tiempo de log (ms): el sello de su admision, nunca menor que el de una llamada anterior de la particion. En una
    /// unidad <see cref="GrainReplication.Log"/>, la reaplicacion ve el mismo valor: usarlo en vez de <see cref="DateTime.UtcNow"/> (spec 6.11).
    /// </summary>
    protected long Clock => (Context ?? throw new InvalidOperationException("Clock is only valid while the grain's handler runs.")).Clock;

    /// <summary>Azar determinista de la llamada: la reaplicacion de una unidad <see cref="GrainReplication.Log"/> ve la misma secuencia.</summary>
    protected Random Random => (Context ?? throw new InvalidOperationException("Random is only valid while the grain's handler runs.")).Random;
}

/// <summary>Lo que un grain replicado ve de la llamada en curso (spec 6.11).</summary>
public interface IGrainCallContext
{
    long Clock { get; }

    Random Random { get; }
}

/// <summary>
/// Grain replicado que publica eventos a los suscriptores de su clave (spec 6.9). Los eventos van en la misma entrada del log que el
/// estado de la llamada: se comprometen o se pierden con el. <typeparamref name="TEvent"/> es <c>[MemoryPackable]</c>, una union de
/// C# 15 o un <c>[MemoryPackUnion]</c>; con varios tipos de evento, una union.
/// Una suscripcion del contrato devuelve <c>IAsyncEnumerable&lt;GrainEvent&lt;TEvent&gt;&gt;</c> y solo recibe la clave y un
/// <see cref="CancellationToken"/> opcional. Su implementacion devuelve <see cref="Subscription"/>. Con <see cref="DurableAttribute"/>
/// solo recibe eventos comprometidos; sin el tambien puede recibir eventos tentativos y avisos <see cref="GrainEvent{TEvent}.IsRewind"/>.
/// Al agotarse la ventana de replay, la enumeracion lanza <see cref="Cluster.GrainStreamLostException"/>: leer el estado y suscribirse
/// de nuevo. La frontera inicial se conoce despues de admitir la suscripcion: si la conexion cae antes de esa admision, no se garantiza
/// conservar eventos anteriores a la reconexion.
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
