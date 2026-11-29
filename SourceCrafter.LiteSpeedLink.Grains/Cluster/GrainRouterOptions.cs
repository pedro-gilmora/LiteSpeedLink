namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed class GrainRouterOptions
{
    // Un intento sin respuesta en este plazo repite solo su clave, que evita ese host hasta su siguiente respuesta (no es perdida
    // del host: esa solo con perdida de conexion). El timer barre los plazos cada AttemptTimeoutMs / 4: vence entre 1x y 1,25x.
    public int AttemptTimeoutMs { get; init; } = 4000;

    public int MaxInFlightPerKey { get; init; } = 16;

    // PartitionOptions.DedupRetentionMs de los hosts: el router confirma por debajo de ella (spec §6.6).
    public int DedupRetentionMs { get; init; } = 600_000;

    // Por defecto DedupRetentionMs / 8, y nunca mayor: con un barrido cada ConfirmIntervalMs, una clave inactiva repite lo no
    // confirmado antes de DedupRetentionMs / 4 (mas un tick del timer, como mucho AttemptTimeoutMs / 4; spec §6.6).
    public int ConfirmIntervalMs
    {
        get => _confirmIntervalMs ?? DedupRetentionMs / 8;
        init => _confirmIntervalMs = value;
    }

    int? _confirmIntervalMs;

    // Espera tras una vuelta completa de redirecciones o perdidas sin progreso en una clave, para no girar en caliente.
    public int RedirectBackoffMs { get; init; } = 50;

    // Tras una perdida de conexion el host queda sospechoso este tiempo (o hasta su siguiente respuesta): la clave no lo elige y una
    // pista hacia el cuenta como lider desconocido. Igual al ElectionTimeoutMaxMs por defecto: los seguidores siguen nombrando a un
    // lider caido como mucho hasta que vence su timeout de eleccion, asi que una pista vieja no sobrevive a la ventana; mas corta,
    // el router volveria al host caido (un connect rechazado tarda ~2 s en Windows); mas larga, tardaria mas en volver a un lider
    // vivo cuya conexion se corto una vez.
    public int SuspectMs { get; init; } = 2000;

    // Espera de una clave cuyo seguidor nombra a un host sospechoso (lider desconocido, como Electing sin lider): en vez de repetir
    // cada RedirectBackoffMs, se sondea al ritmo del Electing sin lider (HeartbeatIntervalMs / 4 con el Raft por defecto). Nunca pasa
    // del fin de la sospecha.
    public int SuspectHintHoldMs { get; init; } = 50;
}
