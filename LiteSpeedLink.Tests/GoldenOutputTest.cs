using System.Runtime.CompilerServices;
using FluentAssertions;

namespace LiteSpeedLink.Tests;

/// <summary>
/// Congela la salida host/client de hoy (<c>Golden/&lt;Caso&gt;</c>): cada paso de refactor debe reproducirla byte a byte.
/// Tras un cambio intencionado, regenerar con <c>LSL_GOLDEN_UPDATE=1</c>.
/// </summary>
public class GoldenOutputTest
{
    const string UpdateVariable = "LSL_GOLDEN_UPDATE";

    static readonly (string Case, string Marker)[] Markers =
    [
        ("MemoryHost", "MemoryRequestContext"),
        ("MemoryStreams", "EnumerateAsync"),
        ("TcpMutualPinned", "CertificateCheck.Pinned"),
        ("TcpChainPolicy", "chainPolicy: chainPolicy"),
        ("QuicDedicated", "__connection.Dedicated"),
        ("UdpAmplification", "maxAmplification: 10"),
        ("LocalLinux", "LocalSocket.GetPath"),
        ("MiddlewareHost", "__host"),
        ("MiddlewareClient", "__provider"),
        ("RetryHost", "for ("),
        ("RetryClient", "for ("),
        ("ServerCache", "ReturnRawAsync(__cached)"),
        ("CacheKeys", "__cacheKey"),
        ("Processors", "Pipeline"),
        ("AsyncResolvedUnit", "(await "),
        ("Hosting", "Endpoint"),
    ];

    static string GoldenDir([CallerFilePath] string file = "") => Path.Combine(Path.GetDirectoryName(file)!, "Golden");

    public static IEnumerable<object[]> Cases() => Directory.EnumerateDirectories(GoldenDir()).Select(d => new object[] { Path.GetFileName(d) });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesGolden(string caseName)
    {
        var dir = Path.Combine(GoldenDir(), caseName);
        var text = File.ReadAllText(Path.Combine(dir, "input.txt"));
        var header = text.Split('\n').TakeWhile(l => l.StartsWith("//")).Select(l => l.Trim()).ToArray();
        var optionsLine = header.FirstOrDefault(l => l.StartsWith("// options:"));
        var options = optionsLine is null ? null : optionsLine["// options:".Length..]
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(kv => kv.Split('=', 2))
            .ToDictionary(kv => kv[0], kv => kv[1]);

        var r = GeneratorHarness.Run(text, options, msConfig: header.Contains("// msconfig"));

        r.Errors.Should().BeEmpty();
        var generated = r.Sources
            .Where(s => s.Key.Contains(".host") || s.Key.Contains(".client"))
            .ToDictionary(s => s.Key + ".txt", s => s.Value);
        var expected = Directory.EnumerateFiles(dir, "*.txt").Select(f => Path.GetFileName(f)).Where(n => n != "input.txt").ToList();

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            foreach (var stale in expected.Except(generated.Keys)) File.Delete(Path.Combine(dir, stale));
            foreach (var (name, source) in generated) File.WriteAllText(Path.Combine(dir, name), source);
            return;
        }

        generated.Should().NotBeEmpty();
        generated.Keys.Should().BeEquivalentTo(expected);
        foreach (var (name, source) in generated)
            File.ReadAllText(Path.Combine(dir, name)).Should().Be(source, name);
    }

    [Fact]
    public void GoldenCasesCoverTheirFeature()
    {
        Markers.Select(m => m.Case).Should().BeEquivalentTo(Cases().Select(c => (string)c[0]));

        foreach (var (name, marker) in Markers)
        {
            var outputs = Directory.EnumerateFiles(Path.Combine(GoldenDir(), name), "*.txt")
                .Where(f => Path.GetFileName(f) != "input.txt")
                .Select(f => File.ReadAllText(f));
            outputs.Any(t => t.Contains(marker)).Should().BeTrue($"{name} debe contener '{marker}'");
        }
    }
}
