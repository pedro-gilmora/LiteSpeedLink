namespace SourceCrafter.LiteSpeedLink;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class GrainAttribute : Attribute
{
    public int IdleTimeoutMs { get; set; } = 900_000;
    public int TurnTimeoutMs { get; set; } = 30_000;
    public bool Reentrant { get; set; }
}

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class GrainKeyAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public sealed class InterleaveAttribute : Attribute;
