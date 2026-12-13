using System;

namespace SourceCrafter.LiteSpeedLink;


#pragma warning disable CS9113 // Parameter is unread.
/// <summary>TLS del transporte, fijado en compilacion: el generador emite la firma y la validacion exactas.</summary>
public enum TlsMode
{
    /// <summary>Tcp: TLS mutuo si se pasa certificado, sin TLS (raw) si no. Quic: <see cref="Mutual"/>.</summary>
    Default,
    /// <summary>Sin TLS, sin parametro de certificado (no valido en Quic).</summary>
    None,
    /// <summary>Solo el host presenta certificado; el cliente lo valida.</summary>
    Server,
    /// <summary>Ambos extremos presentan y validan certificado.</summary>
    Mutual
}

/// <summary>Como se valida el certificado remoto; fijado en compilacion.</summary>
public enum CertificateCheck
{
    /// <summary>Solo el certificado configurado (SHA-256); ignora la cadena. Por defecto: una cadena valida de cualquier CA de la maquina no autentica al par.</summary>
    Pinned,
    /// <summary>Solo cadena valida (CA de confianza).</summary>
    Chain,
    /// <summary>Cadena valida o exactamente el certificado configurado (SHA-256).</summary>
    ChainOrPinned
}

/// <summary>Version minima de TLS en Tcp (y Kestrel), fijada en compilacion. Quic siempre es TLS 1.3.</summary>
public enum TlsVersion
{
    /// <summary>Por defecto: TLS 1.3 cuando los dos extremos lo tienen, 1.2 si alguno no (Windows 10, Windows Server 2019, macOS como host); nunca menos.</summary>
    Tls12,
    /// <summary>Solo TLS 1.3: un par que no lo tiene no conecta (solo Windows 11 / Server 2022 o posterior y Linux lo tienen siempre).</summary>
    Tls13
}

/// <summary>
/// Donde se reanuda quien espera una respuesta en Tcp/Uds (una conexion, un lector compartido); fijado en compilacion. Sin efecto en Quic, Udp y Memory.
/// Por defecto <see cref="PerRead"/>.
/// </summary>
public enum ClientContinuations
{
    /// <summary>Cada respuesta reanuda a su llamante en el pool por separado: un llamante que bloquea solo se retrasa a si mismo.</summary>
    Async,
    /// <summary>
    /// Por defecto. Las respuestas de una misma lectura reanudan a sus llamantes en un work item, por turno (menos saltos con muchas llamadas
    /// concurrentes). Si un llamante bloquea tras el <c>await</c>, a los ~20 ms otro hilo del pool sigue con el resto de esa lectura; el lector sigue
    /// leyendo.
    /// </summary>
    PerRead,
    /// <summary>
    /// Los llamantes se reanudan en el propio lector (sin saltos). Solo si el codigo tras el <c>await</c> nunca bloquea: si lo hace, retrasa
    /// todas las respuestas de la conexion.
    /// </summary>
    Inline
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ServiceHostAttribute(ServiceConnectionType connectionType = ServiceConnectionType.Memory) : Attribute
{
    public TlsMode Tls { get; set; }
    public CertificateCheck Check { get; set; }
    /// <inheritdoc cref="TlsVersion"/>
    public TlsVersion MinTls { get; set; }
    /// <summary>
    /// Udp: bytes enviados por peticion &lt;= N x bytes recibidos, contando cabeceras IP/UDP (anti-reflexion, RFC 9000 8.1 / RFC 9175 2.4).
    /// 3 por defecto; 0 = sin limite (solo redes de confianza).
    /// </summary>
    public int MaxAmplification { get; set; } = 3;
    /// <summary>
    /// Tcp/Quic/Udp sin TLS mutuo (Tcp por defecto, <see cref="TlsMode.None"/>, <see cref="TlsMode.Server"/>, Udp) aceptan pares sin autenticar
    /// cuyos bytes deserializa MemoryPack, que solo es seguro con datos de confianza: SCLSL027 salvo que se declare aqui que todos los pares lo son
    /// (red privada, pruebas locales).
    /// </summary>
    public bool AllowUntrustedPeers { get; set; }
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ServiceClientAttribute(ServiceConnectionType connectionType = ServiceConnectionType.Memory) : Attribute
{
    public TlsMode Tls { get; set; }
    public CertificateCheck Check { get; set; }
    /// <inheritdoc cref="TlsVersion"/>
    public TlsVersion MinTls { get; set; }
    /// <inheritdoc cref="ClientContinuations"/>
    public ClientContinuations Continuations { get; set; } = ClientContinuations.PerRead;
}

/// <summary>Servicio expuesto por un [ServiceClient] como propiedad (IAuth -> Auth).</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ServiceUnitAttribute<TService> : Attribute where TService : IServiceUnit;

[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class ServiceAttribute(string? name = null) : Attribute;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ServiceHandlerAttribute : Attribute;

/// <summary>
/// Tamano maximo del cuerpo de una peticion de esta operacion, fijado en compilacion (por defecto 4 MB, como gRPC). Host y cliente generados
/// lo aplican antes de recibir o enviar el cuerpo. Para operaciones que lo necesitan (p.ej. subidas); el tope del protocolo son 16 MB.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class MaxMessageSizeAttribute(int bytes) : Attribute;

/// <summary>
/// La operacion bloquea su hilo (E/S sincrona, esperas, CPU larga): el host generado de red (Tcp, Uds, Quic, Udp) la ejecuta en el thread pool
/// en vez de en el lector de la conexion, asi las demas peticiones de esa conexion no esperan a que acabe. Los argumentos ya estan leidos al
/// saltar. Sin marcar, el handler corre en linea hasta su primera espera (lo mas barato para operaciones cortas). Un host Memory ya ejecuta
/// cada peticion en el thread pool: alli no cambia nada. Vale tambien para un metodo async que bloquea antes de su primera espera. Cada
/// llamada en curso ocupa un hilo del pool. Decidido en compilacion: solo cambia el host.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class BlockingAttribute : Attribute;

//[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
//internal sealed class PipelineAttribute<TPipeline>(SourceCrafter.DependencyInjection.Constants.Lifetime lifetime = SourceCrafter.DependencyInjection.Constants.Lifetime.Scoped, string nameOrFormat = "GetPipeline{0}") : Attribute where TPipeline : IPipeline;

//[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
//internal sealed class AsyncPipelineAttribute<TPipeline>(SourceCrafter.DependencyInjection.Constants.Lifetime lifetime = SourceCrafter.DependencyInjection.Constants.Lifetime.Scoped, string nameOrFormat = "GetPipeline{0}Async") : Attribute where TPipeline : IPipelineAsync;
#pragma warning restore CS9113 // Parameter is unread.