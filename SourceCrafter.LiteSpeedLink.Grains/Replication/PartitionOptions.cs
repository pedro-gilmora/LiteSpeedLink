namespace SourceCrafter.LiteSpeedLink.Replication;

public sealed class PartitionOptions
{
    public int GapWaitMs { get; init; } = 1000;

    // Tiempo de entrada que un registro de dedup sobrevive sin tocarse; expira por marcas de tiempo del log, no por reloj local.
    public int DedupRetentionMs { get; init; } = 600_000;

    public int SnapshotEveryEntries { get; init; } = 1024;

    // Compacta con entradas o bytes aplicados suficientes, y solo si los bytes aplicados desde el ultimo snapshot igualan su tamano:
    // el coste de snapshot queda amortizado O(1) por byte del log.
    public int SnapshotMinBytes { get; init; } = 1_048_576;

    // Con un SnapshotOffload del host, el snapshot se serializa fuera del hilo de la maquina solo si el anterior ocupo al menos esto: un
    // estado pequeno se serializa en menos de lo que cuesta el salto al ThreadPool y de vuelta (medido: +5-8% en las filas x100).
    public int AsyncSnapshotMinBytes { get; init; } = 262_144;

    // Solo del host (no replicado): el lider descarta la activacion viva de una clave sin llamadas en este tiempo y sin nada por
    // comprometer; la siguiente llamada la recrea de los bytes comprometidos. Se detecta entre 1x y 1,25x. Como CollectionAge de Orleans.
    public int ActivationIdleMs { get; init; } = 900_000;

    // Resultados guardados por (cliente, clave) (durables y fallos sin ack): pasado el tope se tira el mas viejo, y su repeticion
    // responde Expired (spec §8). Igual en todas las replicas: se aplica en el log.
    public int MaxStoredOutcomes { get; init; } = 1024;

    // Llamadas aparcadas (seq por delante del siguiente esperado de su par, a la espera del hueco hasta GapWaitMs) por particion, entre todos
    // los clientes. Pasado el tope, una llamada con hueco responde Pending (el cliente la reenvia tras un latido): un cliente que abriera
    // huecos a proposito no llena la particion. Los huecos legitimos son raros (una repeticion o un failover en curso).
    public int MaxParked { get; init; } = 1024;

    // Eventos comprometidos que cada clave recuerda para reanudar suscripciones (spec 6.9). Igual en todas las replicas: se aplica en el
    // log. Una reanudacion anterior al mas viejo responde Lost.
    public int EventWindow { get; init; } = 256;

    // Elementos en cola por suscripcion antes de cortarla con Overflow (el cliente reanuda desde su ultima posicion): un suscriptor
    // lento nunca frena la particion.
    public int SubscriberBuffer { get; init; } = 1024;
}
