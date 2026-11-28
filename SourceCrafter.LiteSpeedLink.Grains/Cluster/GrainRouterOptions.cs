namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed class GrainRouterOptions
{
    // Un intento sin respuesta en este plazo repite solo su clave, que evita ese host hasta su siguiente respuesta (no es perdida
    // del host: esa solo con perdida de conexion).
    public int AttemptTimeoutMs { get; init; } = 4000;

    public int MaxInFlightPerKey { get; init; } = 16;

    // PartitionOptions.DedupRetentionMs de los hosts: el router confirma por debajo de ella (spec §6.6).
    public int DedupRetentionMs { get; init; } = 600_000;

    // Por defecto DedupRetentionMs / 8, y nunca mayor: con el timer al mismo periodo, una clave inactiva repite lo no confirmado
    // antes de DedupRetentionMs / 4 (spec §6.6).
    public int ConfirmIntervalMs
    {
        get => _confirmIntervalMs ?? DedupRetentionMs / 8;
        init => _confirmIntervalMs = value;
    }

    int? _confirmIntervalMs;

    // Espera tras una vuelta completa de redirecciones o perdidas sin progreso en una clave, para no girar en caliente.
    public int RedirectBackoffMs { get; init; } = 50;
}
