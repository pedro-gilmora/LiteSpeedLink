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
