using System;
using System.Collections.Generic;
using SourceCrafter.DependencyInjection.Generation;

namespace SourceCrafter.LiteSpeedLink.Generation;

/// <summary>
/// Escritor de un aspecto: el autor declara la intencion y aqui se emite la variante que toca segun el contexto
/// (async/sync, dentro o fuera de una lambda, forma del miembro). El texto se renderiza a profundidad 0, sin salto
/// inicial; el generador lo sangra al insertarlo. Un helper pedido donde no es legal lanza.
/// </summary>
public sealed class CodeWriter
{
    private readonly CodeBuilder code = new();
    private readonly EmissionContext context;
    private readonly Func<string> lower;
    private readonly List<string> captures = [];
    private string? lowerText;

    internal CodeWriter(ContainerDescriptor container, EmissionContext context, Func<string> lower)
    {
        Container = container;
        this.context = context;
        this.lower = lower;
    }

    public ContainerDescriptor Container { get; }

    /// <summary>Acceso al contenedor en este punto: <c>""</c>, <c>"__host."</c> o <c>"__provider."</c>; nunca el ambito.</summary>
    public string Self => context.Self;

    /// <summary>Host: el ambito de la peticion (<c>"___scope."</c>), o <c>null</c> donde no existe.</summary>
    public string? Scope => context.Scope;

    public bool InLambda => context.InLambda;

    public bool CanAwait => context.CanAwait;

    public bool IsAsyncVariant => context.IsAsyncVariant;

    /// <summary>Texto de la capa inferior; se evalua como mucho una vez (tiene efectos: miembros auxiliares, flags).</summary>
    public string Lower => lowerText ??= lower() ?? "";

    /// <summary>Token de cancelacion en ambito (<c>__token</c> en el host, <c>@__token</c> en la variante async del cliente).</summary>
    public string Token => context.Token ?? throw new InvalidOperationException("No cancellation token is in scope here (sync variant)");

    /// <summary>Solo cliente: expresion de la conexion por defecto (<c>__connection</c> / <c>__connection.Dedicated</c>).</summary>
    public string Connection => Container.Side is PartialSide.Client && context.Connection is { } connection
        ? connection
        : throw new InvalidOperationException("Connection is only available on the client side");

    public CodeWriter Append(string text) { code.Append(text); return this; }

    public CodeWriter Line(string text) { code.Line(text); return this; }

    public CodeWriter Blank() { code.Blank(); return this; }

    /// <summary><c>await expr.ConfigureAwait(false)</c> donde se puede esperar; si no, la forma bloqueante que ya usa LSL.</summary>
    public string Await(string expr) => CanAwait ? "await " + expr + ".ConfigureAwait(false)" : expr + ".GetAwaiter().GetResult()";

    /// <summary>Declara <c>using var</c> / <c>await using var</c>; un desechable async donde no se puede esperar lanza.</summary>
    public CodeWriter Using(string local, string expr, bool asyncDisposable = true)
    {
        if (asyncDisposable && !CanAwait)
            throw new InvalidOperationException("'await using' is not legal here: '" + local + "' is async disposable and this context can't await");

        code.Line(asyncDisposable ? "await using var " : "using var ").Append(local).Append(" = ").Append(expr).Append(';');
        return this;
    }

    /// <summary>Miembro del contenedor; dentro de una lambda pide la captura de <see cref="Self"/>.</summary>
    public string Member(string name)
    {
        if (InLambda && Self.Length > 0) Capture(Self.TrimEnd('.'));

        return Self + name;
    }

    /// <summary>Un local; dentro de una lambda pide su captura.</summary>
    public string Local(string name)
    {
        if (InLambda) Capture(name);

        return name;
    }

    /// <summary>
    /// Acceso al servicio como lo emite LSL: propiedad o metodo, y <c>(await ...)</c> o bloqueo si su resolucion es async.
    /// Un servicio scoped se lee del ambito (<see cref="Scope"/>) si existe; el resto, del contenedor (<see cref="Self"/>).
    /// </summary>
    public string Resolve(in ServiceDescriptor service)
    {
        var name = service.MemberName ?? throw new InvalidOperationException(
            "'" + service.Export.FullName + "' is not exposed by the container and can't be resolved");
        var resolve = (service.Lifetime is LslLifetime.Scoped && Scope is { } scope ? Local(scope.TrimEnd('.')) + "." + name : Member(name))
            + (service.MemberIsMethodShaped ? "()" : null);

        return service.AsyncKind is LslAsyncKind.None ? resolve
            : CanAwait ? "(await " + resolve + ".ConfigureAwait(false))" : resolve + ".GetAwaiter().GetResult()";
    }

    internal string Text => code.ToString();

    internal IReadOnlyList<string> Captures => captures;

    private void Capture(string name)
    {
        if (!captures.Contains(name)) captures.Add(name);
    }
}
