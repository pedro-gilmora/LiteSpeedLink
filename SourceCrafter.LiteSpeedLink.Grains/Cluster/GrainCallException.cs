namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// El handler lanzo: el mensaje es el texto UTF-8 grabado con Failed. Las mutaciones del handler se mantienen.
public sealed class GrainCallException : Exception
{
    public GrainCallException(string message) : base(message)
    {
    }
}

// Una llamada [Durable] repetida cuyo resultado guardado ya expiro: se ejecuto, pero su resultado no se puede devolver.
public sealed class GrainResultExpiredException : Exception
{
    public GrainResultExpiredException() : base("El resultado guardado de la llamada expiro.")
    {
    }
}

/// <summary>La ventana replicada ya no cubre los eventos necesarios para reanudar.</summary>
public sealed class GrainStreamLostException() : Exception("The grain event window no longer covers the subscription cursor.");

/// <summary>El router ya tiene <see cref="GrainRouterOptions.MaxPendingCalls"/> llamadas sin respuesta final (p. ej. durante una caida).</summary>
public sealed class GrainRouterFullException(int limit)
    : InvalidOperationException($"The grain router already has {limit} pending calls (GrainRouterOptions.MaxPendingCalls).");

/// <summary>El buffer local de la suscripcion se lleno; se puede reanudar desde el ultimo evento entregado.</summary>
public sealed class GrainStreamBufferOverflowException(Exception innerException) : IOException("The grain subscription buffer was exceeded.", innerException);
