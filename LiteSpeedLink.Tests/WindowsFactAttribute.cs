using Xunit;

namespace LiteSpeedLink.Tests;

/// <summary>[Fact] que fuera de Windows se omite con su motivo (no pasa en silencio).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute(string reason = "Memory transport: .NET has named shared memory only on Windows")
    {
        if (!OperatingSystem.IsWindows()) Skip = reason;
    }
}
