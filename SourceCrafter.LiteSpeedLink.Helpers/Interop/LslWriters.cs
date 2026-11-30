using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SourceCrafter.LiteSpeedLink.Generation;

/// <summary>
/// Base comun de los escritores de un parcial LSL. Estilo visitor de EF Core: cada aspecto es un virtual cuya
/// implementacion base escribe la capa inferior (<see cref="CodeWriter.Lower"/>); se sobrescribe y se llama a
/// <c>base</c> para componer, o no se llama para reemplazarla.
///
/// <para>
/// <b>Identidad de tipo.</b> El generador y el parcial compilan cada uno su copia de este archivo: el generador
/// enlaza por nombre y reflexion las entradas estaticas <see cref="__Write"/> y <see cref="__OnContainer"/>, que
/// solo reciben tipos BCL y de Roslyn.
/// </para>
/// </summary>
public abstract class LslWriterBase
{
#if LSL_CONTRACT_MISMATCH
    public const int ContractVersion = 0;
#else
    // 2: filas "starter"/"stopper" (un parcial que las necesita no debe cargar en un generador que las ignoraria).
    public const int ContractVersion = 2;
#endif

    /// <summary>Orden ascendente (empates por nombre de tipo): el primero queda justo encima del codigo de LSL.</summary>
    public virtual int Priority => 0;

    /// <summary>Aporta archivos, diagnosticos o liberadores al contenedor; todo ya renderizado.</summary>
    public virtual void OnContainer(in ContainerDescriptor container, PartialOutput output) { }

    /// <summary>
    /// Entrada de frontera de un aspecto. <paramref name="descriptor"/> es <c>{ contenedor, objetivo }</c> (filas de
    /// <see cref="LslCodec"/>; el objetivo es la operacion o la unidad, e ignorado en los aspectos de contenedor).
    /// Devuelve el texto a profundidad 0 y anade a <paramref name="captures"/> las capturas pedidas.
    /// </summary>
    public static string __Write(object writer, int aspect, object?[] descriptor, object?[] context, Func<string> lower, List<string> captures)
    {
        var container = LslCodec.DecodeContainerDescriptor((object?[])descriptor[0]!);
        var target = descriptor.Length > 1 ? descriptor[1] as object?[] : null;
        CodeWriter w = new(container, LslCodec.DecodeEmissionContext(context), lower);

        switch (writer)
        {
            case LslHostWriter host: WriteHost(host, (HostAspect)aspect, container, target, w); break;
            case LslClientWriter client: WriteClient(client, (ClientAspect)aspect, container, target, w); break;
            default: throw new ArgumentException("Not an LSL writer: " + writer?.GetType().FullName, nameof(writer));
        }

        foreach (var capture in w.Captures)
            if (!captures.Contains(capture)) captures.Add(capture);

        return w.Text;
    }

    /// <summary>
    /// Entrada de frontera de <see cref="OnContainer"/>. Filas: <c>{"file", nombre, codigo}</c>,
    /// <c>{"diagnostic", Diagnostic}</c>, <c>{"disposer", miembro, "1"|"2"}</c> (Disposable/AsyncDisposable), <c>{"starter", expresion}</c>
    /// y <c>{"stopper", expresion, "1"|"0"}</c> (antes/despues de los servicios). Filas desconocidas se ignoran: un tipo nuevo sube
    /// <see cref="ContractVersion"/> solo si perderlo cambia el comportamiento (como starter/stopper).
    /// </summary>
    public static object?[][] __OnContainer(object writer, object?[] container)
    {
        PartialOutput output = new();
        ((LslWriterBase)writer).OnContainer(LslCodec.DecodeContainerDescriptor(container), output);
        return [.. output.Rows];
    }

    private static void WriteHost(LslHostWriter h, HostAspect aspect, ContainerDescriptor c, object?[]? target, CodeWriter w)
    {
        switch (aspect)
        {
            case HostAspect.Usings: h.WriteUsings(c, w); return;
            case HostAspect.Start: h.WriteStart(c, w); return;
            case HostAspect.Dispatch: h.WriteDispatch(c, w); return;
            case HostAspect.Members: h.WriteMembers(c, w); return;
        }

        var op = LslCodec.DecodeOperationDescriptor(target!);

        switch (aspect)
        {
            case HostAspect.Scope: h.WriteScope(op, w); break;
            case HostAspect.RequestRead: h.WriteRequestRead(op, w); break;
            case HostAspect.BeforeCall: h.WriteBeforeCall(op, w); break;
            case HostAspect.Resolution: h.WriteResolution(op, w); break;
            case HostAspect.Invocation: h.WriteInvocation(op, w); break;
            case HostAspect.Response: h.WriteResponse(op, w); break;
            default: throw new ArgumentOutOfRangeException(nameof(aspect), aspect, null);
        }
    }

    private static void WriteClient(LslClientWriter cl, ClientAspect aspect, ContainerDescriptor c, object?[]? target, CodeWriter w)
    {
        switch (aspect)
        {
            case ClientAspect.Connection: cl.WriteConnection(c, w); return;
            case ClientAspect.UnitAccessor: cl.WriteUnitAccessor(LslCodec.DecodeUnitDescriptor(target!), w); return;
        }

        var op = LslCodec.DecodeOperationDescriptor(target!);

        switch (aspect)
        {
            case ClientAspect.ConnectionChoice: cl.WriteConnectionChoice(op, w); break;
            case ClientAspect.CallShape: cl.WriteCallShape(op, w); break;
            case ClientAspect.RequestWriter: cl.WriteRequestWriter(op, w); break;
            case ClientAspect.ResponseReader: cl.WriteResponseReader(op, w); break;
            default: throw new ArgumentOutOfRangeException(nameof(aspect), aspect, null);
        }
    }
}

/// <summary>Aspectos del host generado.</summary>
public abstract class LslHostWriter : LslWriterBase
{
    /// <summary>Usings y atributos de tipo.</summary>
    public virtual void WriteUsings(in ContainerDescriptor c, CodeWriter w) => w.Append(w.Lower);

    /// <summary>Metodos <c>Start</c>.</summary>
    public virtual void WriteStart(in ContainerDescriptor c, CodeWriter w) => w.Append(w.Lower);

    /// <summary>El <c>switch</c> por id de operacion.</summary>
    public virtual void WriteDispatch(in ContainerDescriptor c, CodeWriter w) => w.Append(w.Lower);

    /// <summary>Miembros extra del contenedor.</summary>
    public virtual void WriteMembers(in ContainerDescriptor c, CodeWriter w) => w.Append(w.Lower);

    /// <summary>Creacion del ambito.</summary>
    public virtual void WriteScope(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);

    /// <summary>Deserializacion de la peticion y su lector auxiliar.</summary>
    public virtual void WriteRequestRead(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);

    /// <summary>Sentencias justo antes de la llamada, fuera de la cadena de middleware y del bucle de reintento.</summary>
    public virtual void WriteBeforeCall(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);

    /// <summary>La expresion del manejador, incluido el <c>(await ...)</c> si se resuelve async.</summary>
    public virtual void WriteResolution(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);

    /// <summary>La llamada en si.</summary>
    public virtual void WriteInvocation(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);

    /// <summary>Escritura de la respuesta y su escritor auxiliar.</summary>
    public virtual void WriteResponse(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);
}

/// <summary>Aspectos del cliente generado; los de operacion se llaman una vez por variante (async y sync).</summary>
public abstract class LslClientWriter : LslWriterBase
{
    /// <summary>Campo de conexion y constructores.</summary>
    public virtual void WriteConnection(in ContainerDescriptor c, CodeWriter w) => w.Append(w.Lower);

    /// <summary>La propiedad de la unidad.</summary>
    public virtual void WriteUnitAccessor(in UnitDescriptor unit, CodeWriter w) => w.Append(w.Lower);

    /// <summary>La expresion de la conexion.</summary>
    public virtual void WriteConnectionChoice(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);

    /// <summary>El cuerpo del metodo que llama a la conexion.</summary>
    public virtual void WriteCallShape(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);

    /// <summary>El escritor <c>__ReqN</c> (las operaciones stream no tienen).</summary>
    public virtual void WriteRequestWriter(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);

    /// <summary>El lector <c>__ResN</c> (las operaciones stream no tienen).</summary>
    public virtual void WriteResponseReader(in OperationDescriptor op, CodeWriter w) => w.Append(w.Lower);
}

/// <summary>Lo que un escritor aporta al contenedor; se reenvia al <c>PartialContribution</c> de DI.</summary>
public sealed class PartialOutput
{
    private readonly List<object?[]> rows = [];

    /// <summary>Anade un archivo ya renderizado; el nombre va sin extension.</summary>
    public void AddSource(string fileName, string code)
    {
        if (fileName is { Length: > 0 } && code is not null) rows.Add(["file", fileName, code]);
    }

    public void ReportDiagnostic(Diagnostic d)
    {
        if (d is not null) rows.Add(["diagnostic", d]);
    }

    /// <summary>Incluye un miembro de instancia que el escritor declara en el contenedor en su <c>Dispose</c>/<c>DisposeAsync</c> raiz.</summary>
    public void AddDisposer(string member, bool asyncDisposable)
    {
        if (member is { Length: > 0 }) rows.Add(["disposer", member, asyncDisposable ? "2" : "1"]);
    }

    /// <summary>
    /// Host: <paramref name="awaitable"/> (una expresion <c>Task</c>/<c>ValueTask</c> sobre <c>provider</c>, el contenedor, y
    /// <c>cancelToken</c>) se espera en <c>Start</c> antes de escuchar, en el orden en que se anaden. Si el arranque falla, se ejecutan
    /// todos los <see cref="AddStopper"/> (en orden inverso) y se relanza.
    /// </summary>
    public void AddStarter(string awaitable)
    {
        if (awaitable is { Length: > 0 }) rows.Add(["starter", awaitable]);
    }

    /// <summary>
    /// Host: <paramref name="awaitable"/> (<c>Task</c>/<c>ValueTask</c> sobre <c>provider</c>) se espera al parar el servidor, en orden
    /// inverso: antes de liberar el contenedor si <paramref name="beforeServices"/> (sus servicios siguen vivos; la liberacion corre aunque
    /// falle), o despues. Debe ser idempotente y tolerar que su arranque no llegara a terminar.
    /// </summary>
    public void AddStopper(string awaitable, bool beforeServices)
    {
        if (awaitable is { Length: > 0 }) rows.Add(["stopper", awaitable, beforeServices ? "1" : "0"]);
    }

    internal IReadOnlyList<object?[]> Rows => rows;
}

/// <summary>
/// Solo existe para que Roslyn cargue el ensamblado parcial (sin un analizador o generador descarta el <c>.dll</c>).
/// Sin reglas, como el <c>PartialLoadTrigger</c> de DI.
/// </summary>
#pragma warning disable RS1041 // Las extensiones del compilador deben implementarse en ensamblados que tengan como destino netstandard2.0
[DiagnosticAnalyzer(LanguageNames.CSharp)]
#pragma warning restore RS1041
sealed class LslPartialLoadTrigger : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
    }
}
