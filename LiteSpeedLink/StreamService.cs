using Application.Contracts;

using SourceCrafter.LiteSpeedLink;

using SourceCrafter.DependencyInjection.Attributes;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>Host TCP con todas las combinaciones de stream x politica; valida lo que emite el generador.</summary>
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]
[ServiceProvider]
[Scoped<IStreams, Streams>]
public partial class StreamService;
