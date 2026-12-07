using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.Grains;

/// <summary>
/// Una unidad <c>[Grain]</c>: su validez se decide una vez por contrato. Una unidad invalida solo aporta diagnosticos y se genera como
/// LSL normal. <c>[Grain]</c> va en la clase o en el contrato; <c>Replicas</c>/<c>Partitions</c> solo en el contrato, que es lo unico
/// que ve el cliente generado.
/// </summary>
internal sealed class GrainModel
{
    private const string Category = "SourceCrafter.LiteSpeedLink.Grains";
    private const string GrainAttribute = "SourceCrafter.LiteSpeedLink.GrainAttribute";
    private const string GrainKeyAttribute = "SourceCrafter.LiteSpeedLink.GrainKeyAttribute";
    private const string GrainClusterAttribute = "SourceCrafter.LiteSpeedLink.GrainClusterAttribute";
    private const string InterleaveAttribute = "SourceCrafter.LiteSpeedLink.InterleaveAttribute";
    private const string DurableAttribute = "SourceCrafter.LiteSpeedLink.DurableAttribute";
    private const string ReadOnlyAttribute = "SourceCrafter.LiteSpeedLink.ReadOnlyAttribute";
    private const string GrainState = "SourceCrafter.LiteSpeedLink.Grain<TState>";
    private const string GrainEvents = "SourceCrafter.LiteSpeedLink.Grain<TState, TEvent>";
    private const string PersistentGrain = "SourceCrafter.LiteSpeedLink.IPersistentGrain<TState>";
    private const string GrainStorage = "global::SourceCrafter.LiteSpeedLink.IGrainStorage";
    private const string ServiceUnit = "SourceCrafter.LiteSpeedLink.IServiceUnit";
    private const string CancellationToken = "System.Threading.CancellationToken";
    internal const string NetworkNode = "SourceCrafter.LiteSpeedLink.Grains.Network.GrainsNode";

    private static readonly DiagnosticDescriptor KeyCount = new("LSLGR001", "Grain operation needs exactly one [GrainKey]",
        "Operation '{1}' of grain unit '{0}' must have exactly one [GrainKey] parameter.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor MixedKeys = new("LSLGR002", "Grain unit with mixed [GrainKey] types",
        "Grain unit '{0}' uses different [GrainKey] types across its operations.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor NotTransient = new("LSLGR003", "Grain unit not registered Transient",
        "Grain unit '{0}' must be registered Transient and exposed by the container ([ServiceProvider(exportTransients: true)]).", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor AsyncResolved = new("LSLGR004", "Grain unit resolved asynchronously",
        "Grain unit '{0}' is resolved asynchronously; async factories are not supported for grains yet.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor KeyOffWire = new("LSLGR005", "[GrainKey] parameter not on the wire",
        "The [GrainKey] parameter of '{1}' in '{0}' must travel on the wire (not a CancellationToken, [Service] or out parameter).",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BadTimeouts = new("LSLGR006", "Grain unit with non-positive timeouts",
        "Grain unit '{0}' has invalid timeouts: IdleTimeoutMs and TurnTimeoutMs must be positive.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReferenceKey = new("LSLGR007", "[GrainKey] type without value equality",
        "The [GrainKey] type '{1}' of grain unit '{0}' must have value equality: use a value type, string, a record, or a type implementing IEquatable<T>.",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BadReplication = new("LSLGR008", "Invalid grain replication",
        "Grain unit '{0}' has Replicas = {1} and Partitions = {2}: Replicas must be 1, 3 or 5 and Partitions between 1 and 65536.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BadMaxReplicas = new("LSLGR036", "Invalid MaxReplicas",
        "Grain unit '{0}' has MaxReplicas = {1}: it must be 0 or an odd number >= Replicas ({2}), and only on a replicated unit.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor InputReturns = new("LSLGR009", "Replicated input returns a value",
        "Operation '{1}' of replicated grain unit '{0}' returns a value but is not [Durable]: a replicated input returns no value (ValueTask, Task or void).",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReplicatedStream = new("LSLGR010", "Replicated stream operation",
        "Operation '{1}' of replicated grain unit '{0}' must stream GrainEvent<TEvent> matching the grain's event type.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor StreamShape = new("LSLGR031", "Invalid replicated stream parameters",
        "Stream operation '{1}' of replicated grain unit '{0}' accepts only its key and an optional CancellationToken.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor MissingState = new("LSLGR011", "Replicated grain without Grain<TState>",
        "Replicated grain '{0}' must derive from Grain<TState> (or Grain<TState, TEvent>).", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor DurableNotReplicated = new("LSLGR012", "[Durable] on a non-replicated unit",
        "Operation '{1}' of unit '{0}' is [Durable], but the unit is not a replicated grain (Replicas = 3 or 5 on the contract's [Grain]).",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReadOnlyNotReplicated = new("LSLGR028", "[ReadOnly] on a non-replicated unit",
        "Operation '{1}' of unit '{0}' is [ReadOnly], but the unit is not a replicated grain (Replicas = 3 or 5 on the contract's [Grain]).",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BadReadOnly = new("LSLGR029", "Invalid [ReadOnly] operation",
        "Operation '{1}' of replicated grain unit '{0}' is [ReadOnly] but {2}.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BoxedEventCase = new("LSLGR032", "Value-type case in a grain event union",
        "Event union '{1}' of grain unit '{0}' has value-type case '{2}': a union stores its case as object, so each publish boxes it. Prefer a record class.",
        Category, DiagnosticSeverity.Info, true);

    private static readonly DiagnosticDescriptor NonDeterministicCall = new("LSLGR033", "Non-deterministic call in a Log-mode grain",
        "Grain unit '{0}' is Replication = Log, and operation '{1}' uses '{2}': a replica that replays the call gets another value. Use the grain's Clock or Random, and keep I/O out of Log handlers.",
        Category, DiagnosticSeverity.Warning, true);

    private static readonly DiagnosticDescriptor NotVersionTolerant = new("LSLGR037", "Replicated type without a version-tolerant layout",
        "Type '{1}' of replicated grain unit '{0}' is stored and replicated with MemoryPack's default layout, which an older reader can't read once the type changes: during a rolling upgrade, a host still on the old version that leads fails on that key. Mark it [MemoryPackable(GenerateType.VersionTolerant)] (a few more bytes per write), or upgrade with a full stop.",
        Category, DiagnosticSeverity.Warning, true);

    private static readonly DiagnosticDescriptor AsyncLogOperation = new("LSLGR034", "Asynchronous operation in a Log-mode grain",
        "Operation '{1}' of grain unit '{0}' is async, but the unit is Replication = Log: every replica replays its calls synchronously.",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor LogNotReplicated = new("LSLGR035", "Replication = Log on a non-replicated unit",
        "Grain unit '{0}' sets Replication = Log, but it is not replicated (Replicas = 3 or 5 on the contract's [Grain]).", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReplicatedInterleave = new("LSLGR013", "Reentrant or [Interleave] on a replicated unit",
        "Replicated grain unit '{0}' uses Reentrant or [Interleave]; replicated grains run one call per key at a time.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReplicatedShape = new("LSLGR014", "Unsupported replicated operation shape",
        "Operation '{1}' of replicated grain unit '{0}' has {2}; replicated operations take by-value wire parameters and an optional CancellationToken, without processors, retries or a client or server cache.",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BadState = new("LSLGR015", "Invalid replicated grain state",
        "The state type '{1}' of replicated grain '{0}' must be [MemoryPackable] with a parameterless constructor.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor KeyNotEquatable = new("LSLGR016", "Replicated [GrainKey] type without IEquatable<T>",
        "The [GrainKey] type '{1}' of replicated grain unit '{0}' must implement IEquatable<{1}>.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor NetworkMissing = new("LSLGR017", "Replicated grains need the network runtime",
        "Grain unit '{0}' is replicated or placed across hosts ([GrainCluster]) and needs a reference to SourceCrafter.LiteSpeedLink.Grains.Network.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReplicationOnClass = new("LSLGR018", "Replication declared on the grain class",
        "Grain '{0}' sets Replicas, MaxReplicas, Partitions, Id, Durability or Replication on its class; declare them on the contract's [Grain], which is what the generated client sees.",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ClientRule = new("LSLGR019", "Client of an invalid grain contract",
        "Client '{0}' can't route grain contract '{1}': {2} ({3})", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor UnitIdCollision = new("LSLGR020", "Grain unit id collision",
        "Grain contracts '{0}' and '{1}' share unit id {2} in '{3}': give one of them a distinct [Grain(Id = ...)].", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BadUnitId = new("LSLGR027", "Invalid grain unit id",
        "Grain unit '{0}' sets Id = {1}; a unit id is positive (or 0 to derive it from the contract name).", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReplicatedStorage = new("LSLGR021", "Storage on a replicated grain unit",
        "Grain unit '{0}' sets Storage but is replicated (Replicas = {1}): replicated grains keep their state in the cluster, not in an IGrainStorage.",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor PersistentMismatch = new("LSLGR022", "Storage and IPersistentGrain<TState> go together",
        "Grain '{0}' must both set Storage on its [Grain] and implement IPersistentGrain<TState> exactly once, or do neither.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BadPersistentState = new("LSLGR023", "Invalid persistent grain state",
        "The state type '{1}' of persistent grain '{0}' must be [MemoryPackable] with a parameterless constructor.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor StorageMissing = new("LSLGR024", "Grain storage not registered",
        "Grain unit '{0}' uses Storage = \"{1}\": the host container must register exactly one Singleton IGrainStorage with key \"{1}\", resolved synchronously (for example [Singleton<IGrainStorage, MemoryGrainStorage>(\"{1}\")]).",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor PlacedClassOnly = new("LSLGR025", "Placed grain without [Grain] on its contract",
        "Grain unit '{0}' is placed across hosts ([GrainCluster] on '{1}') but declares [Grain] only on its class: put it on the contract, which is what the generated client routes by.",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor PlacedShape = new("LSLGR026", "Unsupported placed operation shape",
        "Operation '{1}' of grain unit '{0}', placed across hosts ([GrainCluster]), has {2}; placed operations are unary, take by-value wire parameters and an optional CancellationToken, without processors, retries or a server cache.",
        Category, DiagnosticSeverity.Error, true);

    private GrainModel(string unitName, string field, string grainFullName, string memberCall) =>
        (UnitName, Field, GrainFullName, MemberCall, Alias) = (unitName, field, grainFullName, memberCall, unitName);

    /// <summary>El nombre de la unidad: el del contrato sin la <c>I</c> inicial (como <c>UnitDescriptor.Name</c>).</summary>
    public string UnitName { get; }

    /// <summary>Cliente: nombre de sus miembros (<c>&lt;Alias&gt;Failover</c>), unico entre las unidades replicadas del contenedor.</summary>
    public string Alias { get; private set; }

    /// <summary>Nombre completo del contrato (sin <c>global::</c>): de el sale <see cref="UnitId"/>.</summary>
    public string ContractName { get; private set; } = "";

    /// <summary>
    /// Tipo de la instancia en la tabla: el contrato expuesto, que es el tipo del miembro del contenedor y el que LSL invoca
    /// (sin conversion y valido con implementaciones explicitas).
    /// </summary>
    public string GrainFullName { get; }

    /// <summary>Acceso del contenedor a la implementacion: <c>Member</c> o <c>Member()</c>.</summary>
    public string MemberCall { get; }

    public string KeyFullName { get; private set; } = "";

    public int IdleTimeoutMs { get; private set; } = 900_000;

    public int TurnTimeoutMs { get; private set; } = 30_000;

    public bool Reentrant { get; private set; }

    public int Replicas { get; private set; } = 1;

    public int MaxReplicas { get; private set; }

    public int Partitions { get; private set; } = 1024;

    public bool IsReplicated => Replicas != 1;

    /// <summary>
    /// <c>Replicas = 1</c> en un contenedor con <c>[GrainCluster]</c>: una activacion por clave en los hosts del cluster (el host la sirve
    /// tambien por su <c>GrainsNode</c>; el cliente enruta al dueno por el <c>GrainsClient</c>).
    /// </summary>
    public bool IsPlaced { get; private set; }

    /// <summary>Va al cluster: replicada o colocada.</summary>
    public bool IsClustered => IsReplicated || IsPlaced;

    /// <summary>Id de la unidad en el cluster: el <c>[Grain(Id)]</c> del contrato o, sin el, un hash estable de su nombre (igual en host y cliente).</summary>
    public int UnitId { get; private set; }

    /// <summary><c>[Grain(Id)]</c> del contrato (0 = sin fijar).</summary>
    public int ExplicitId { get; private set; }

    /// <summary><c>[Grain(Durability)]</c> del contrato: valor de <c>GrainDurability</c> (0 = LocalLog).</summary>
    public int Durability { get; private set; }

    /// <summary>Expresion de <c>GrainDurability</c> para el codigo generado (un valor fuera del enum va como conversion).</summary>
    public string DurabilityExpression => Durability switch
    {
        0 => "global::SourceCrafter.LiteSpeedLink.GrainDurability.LocalLog",
        1 => "global::SourceCrafter.LiteSpeedLink.GrainDurability.LocalLogSync",
        2 => "global::SourceCrafter.LiteSpeedLink.GrainDurability.Memory",
        _ => $"(global::SourceCrafter.LiteSpeedLink.GrainDurability)({Durability})",
    };

    /// <summary><c>[Grain(Replication)]</c> del contrato: valor de <c>GrainReplication</c> (0 = State, 1 = Log).</summary>
    public int Replication { get; private set; }

    /// <summary>Operaciones replicadas o colocadas; <c>Index</c> solo nombra sus miembros generados (el cable lleva el id de operacion de LSL).</summary>
    public List<ReplicatedOp> Operations { get; } = [];

    public ITypeSymbol? KeyType { get; private set; }

    public string StateFullName { get; private set; } = "";

    /// <summary>Tipo de evento si el grain deriva de <c>Grain&lt;TState, TEvent&gt;</c> (spec 6.9); null si no publica.</summary>
    public string? EventFullName { get; private set; }

    public ITypeSymbol? EventType { get; private set; }

    public ITypeSymbol? StreamEventType { get; private set; }

    /// <summary>Clave del <c>IGrainStorage</c> de un grain persistente (<c>[Grain(Storage)]</c>, solo <c>Replicas = 1</c>), o null.</summary>
    public string? Storage { get; private set; }

    public bool IsPersistent => Storage is not null && !IsReplicated;

    /// <summary>Host: acceso del contenedor al <c>IGrainStorage</c> de <see cref="Storage"/> (<c>Member</c> o <c>Member()</c>).</summary>
    public string StorageCall { get; private set; } = "";

    /// <summary>Host: como se libera la instancia por llamada de un grain replicado (0 nada, 1 Dispose, 2 DisposeAsync).</summary>
    public int Disposal { get; private set; }

    public List<Diagnostic> Diagnostics { get; } = [];

    // Solo los errores invalidan la unidad: un aviso (LSLGR032) no debe dejarla sin generar.
    // Sin clave (ninguna operacion) no hay nada que enrutar ni tabla que tipar: no se emite nada para la unidad (antes, "GrainTable<, ...>").
    public bool IsValid => KeyType is not null && !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>Campo de la tabla: lleva el nombre del miembro del contenedor, unico aunque dos contratos se llamen igual.</summary>
    public string Field { get; }

    /// <summary>Si <paramref name="contract"/> es una unidad de servicio de LSL.</summary>
    public static bool IsUnit(ITypeSymbol contract) => contract.AllInterfaces.Any(i => i.ToDisplayString() == ServiceUnit);

    public static bool IsKey(IParameterSymbol p) => Has(p, GrainKeyAttribute);

    public static bool IsInterleaved(IMethodSymbol m) => Has(m, InterleaveAttribute);

    public static bool IsDurable(IMethodSymbol m) => Has(m, DurableAttribute);

    public static bool IsReadOnly(IMethodSymbol m) => Has(m, ReadOnlyAttribute);

    // MaxStalenessMs de [ReadOnly] (0 por defecto).
    private static int StalenessOf(IMethodSymbol m) =>
        m.GetAttributes().First(a => a.AttributeClass?.ToDisplayString() == ReadOnlyAttribute).NamedArguments
            .FirstOrDefault(a => a.Key == "MaxStalenessMs").Value.Value is int ms ? ms : 0;

    /// <summary>El modelo de la unidad del host, o <see langword="null"/> si ni su implementacion ni su contrato llevan <c>[Grain]</c>.</summary>
    public static GrainModel? Create(ITypeSymbol contract, in ServiceDescriptor service, in ContainerDescriptor container)
    {
        var compilation = container.Compilation;
        var classGrain = service.Implementation.Symbol is { } impl ? Grain(impl) : null;
        var contractGrain = Grain(contract);

        if (classGrain is null && contractGrain is null) return null;

        var name = UnitNameOf(contract);
        var field = "__grains_" + new string((service.MemberName ?? name).Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        GrainModel model = new(name, field, service.Export.FullName, service.MemberName + (service.MemberIsMethodShaped ? "()" : ""));
        var unitLocation = service.Implementation.Symbol?.Locations.FirstOrDefault() ?? contract.Locations.FirstOrDefault();

        // Ajustes del turno: los de la clase si lleva [Grain]; si no, los del contrato. La replicacion, solo del contrato.
        model.ReadTurn((classGrain ?? contractGrain)!);
        model.ReadReplication(contractGrain);
        model.IsPlaced = !model.IsReplicated && container.Symbol is { } host && PlacesGrains(host);

        if (model.IsPlaced && contractGrain is null)
            model.Diagnostics.Add(Diagnostic.Create(PlacedClassOnly, unitLocation, name, container.Symbol!.Name));

        if (classGrain?.NamedArguments.Any(a => a.Key is "Replicas" or "MaxReplicas" or "Partitions" or "Id" or "Durability" or "Replication") == true)
            model.Diagnostics.Add(Diagnostic.Create(ReplicationOnClass, unitLocation, name));

        if (model.IdleTimeoutMs <= 0 || model.TurnTimeoutMs <= 0)
            model.Diagnostics.Add(Diagnostic.Create(BadTimeouts, unitLocation, name));

        // Sin miembro expuesto (un transient sin exportTransients) la tabla no tiene de donde crear la instancia.
        if (service.Lifetime is not LslLifetime.Transient || service.MemberName is null)
            model.Diagnostics.Add(Diagnostic.Create(NotTransient, unitLocation, name));

        if (service.AsyncKind is not LslAsyncKind.None)
            model.Diagnostics.Add(Diagnostic.Create(AsyncResolved, unitLocation, name));

        model.ReadContract(contract, unitLocation, compilation, NetworkNode);

        if (model.IsReplicated)
        {
            if (model.Reentrant)
                model.Diagnostics.Add(Diagnostic.Create(ReplicatedInterleave, unitLocation, name));

            model.ReadState(service.Implementation.Symbol, unitLocation);
            if (model.Replication == 1) model.ReadDeterminism(service.Implementation.Symbol, compilation);
            model.ReadVersionTolerance(unitLocation);
        }
        else if (model.Replication == 1)
            model.Diagnostics.Add(Diagnostic.Create(LogNotReplicated, unitLocation, name));

        // Storage: el de la clase si lo pone; si no, el del contrato.
        model.Storage = StorageOf(classGrain) ?? StorageOf(contractGrain);

        if (model.IsReplicated)
        {
            if (model.Storage is not null)
                model.Diagnostics.Add(Diagnostic.Create(ReplicatedStorage, unitLocation, name, model.Replicas));
        }
        else
            model.ReadPersistence(service.Implementation.Symbol, unitLocation, container.Services);

        return model;
    }

    private static string? StorageOf(AttributeData? grain) =>
        grain?.NamedArguments.FirstOrDefault(a => a.Key == "Storage").Value.Value as string;

    /// <summary>Grain persistente: Storage e <c>IPersistentGrain&lt;TState&gt;</c> juntos (LSLGR022), su estado (LSLGR023) y su almacen (LSLGR024).</summary>
    private void ReadPersistence(ITypeSymbol? impl, Location? unitLocation, System.Collections.Immutable.ImmutableArray<ServiceDescriptor> services)
    {
        var states = impl?.AllInterfaces.Where(i => i.OriginalDefinition.ToDisplayString() == PersistentGrain).ToArray() ?? [];

        if (Storage is null)
        {
            if (states.Length > 0) Diagnostics.Add(Diagnostic.Create(PersistentMismatch, unitLocation, UnitName));
            return;
        }

        if (states.Length != 1)
        {
            Diagnostics.Add(Diagnostic.Create(PersistentMismatch, unitLocation, UnitName));
            return;
        }

        var state = states[0].TypeArguments[0];
        StateFullName = state.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        if (!Creatable(state) || Wire.KindOf(state) is not Wire.Kind.Packable)
            Diagnostics.Add(Diagnostic.Create(BadPersistentState, unitLocation, UnitName, state.ToDisplayString()));

        // Decidido en compilacion: el miembro del contenedor que resuelve el almacen; un transient abriria uno por activacion.
        var storages = services.Where(s => s.Export.FullName == GrainStorage && s.Key == Storage).ToArray();

        if (Storage.Length == 0 || storages is not [{ Lifetime: LslLifetime.Singleton, AsyncKind: LslAsyncKind.None, MemberName: { } member } storage])
            Diagnostics.Add(Diagnostic.Create(StorageMissing, unitLocation, UnitName, Storage));
        else
            StorageCall = member + (storage.MemberIsMethodShaped ? "()" : "");
    }

    private static bool Creatable(ITypeSymbol state) =>
        state.IsValueType
        || state is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } named
            && named.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);

    /// <summary>
    /// Cliente: el modelo del contrato si es una unidad replicada o colocada valida (solo reglas del contrato), o <see langword="null"/>. Nunca cae
    /// en silencio al camino de LSL: un contrato replicado invalido, o un <c>[Durable]</c> sin replicacion, da LSLGR019 en
    /// <paramref name="client"/> con la primera regla rota (el detalle lo da el host).
    /// </summary>
    /// <param name="alias">Nombre de los miembros del cliente (<c>__grains_&lt;alias&gt;</c>, <c>&lt;alias&gt;Failover</c>), unico en el contenedor.</param>
    public static GrainModel? ForClient(ITypeSymbol contract, Compilation compilation, string alias, INamedTypeSymbol client, out Diagnostic? error)
    {
        error = null;
        GrainModel model = new(UnitNameOf(contract), "__grains_" + alias, contract.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), "") { Alias = alias };

        if (Grain(contract) is { } grain)
        {
            model.ReadTurn(grain);
            model.ReadReplication(grain);
            model.IsPlaced = !model.IsReplicated && PlacesGrains(client);
        }

        if (model.IsClustered) model.ReadContract(contract, contract.Locations.FirstOrDefault(), compilation, "SourceCrafter.LiteSpeedLink.Grains.Network.GrainsClient");
        else if (DurableOutsideReplication(contract).FirstOrDefault() is { } durable) model.Diagnostics.Add(durable);

        if (model.Diagnostics.FirstOrDefault() is { } first)
            error = Diagnostic.Create(ClientRule, client.Locations.FirstOrDefault(), client.Name, contract.ToDisplayString(), first.GetMessage(), first.Id);

        return model.IsClustered && model.IsValid ? model : null;
    }

    /// <summary>Si el contenedor coloca sus grains de un host en el cluster (<c>[GrainCluster]</c>).</summary>
    public static bool PlacesGrains(INamedTypeSymbol container) => Has(container, GrainClusterAttribute);

    /// <summary>Si el contrato lleva <c>[Grain]</c>.</summary>
    public static bool IsGrainContract(ITypeSymbol contract) => Grain(contract) is not null;

    /// <summary>Si el <c>[Grain]</c> del contrato lo replica (<c>Replicas</c> distinto de 1).</summary>
    public static bool IsReplicatedContract(ITypeSymbol contract) =>
        Grain(contract)?.NamedArguments.Any(a => a.Key == "Replicas" && a.Value.Value is int replicas && replicas != 1) == true;

    /// <summary>Nombre de la unidad: el del contrato sin la <c>I</c> inicial.</summary>
    public static string UnitNameOf(ITypeSymbol contract) =>
        contract.Name is ['I', var second, ..] && char.IsUpper(second) ? contract.Name.Substring(1) : contract.Name;

    /// <summary>
    /// LSLGR020: dos unidades replicadas del mismo contenedor con el mismo id (hash de 31 bits del nombre del contrato). Las dos quedan
    /// invalidas: una llamada de una ejecutaria la otra.
    /// </summary>
    public static IEnumerable<Diagnostic> CheckUnitIds(IEnumerable<GrainModel> models, INamedTypeSymbol container)
    {
        Dictionary<int, GrainModel> seen = [];

        foreach (var model in models)
        {
            if (!seen.TryGetValue(model.UnitId, out var other))
            {
                seen[model.UnitId] = model;
                continue;
            }

            var d = Diagnostic.Create(UnitIdCollision, container.Locations.FirstOrDefault(), other.ContractName, model.ContractName, model.UnitId, container.Name);
            other.Diagnostics.Add(d);
            model.Diagnostics.Add(d);
            yield return d;
        }
    }

    /// <summary>LSLGR012/LSLGR028 en una unidad que no es grain replicado (sus operaciones <c>[Durable]</c> o <c>[ReadOnly]</c>).</summary>
    public static IEnumerable<Diagnostic> DurableOutsideReplication(ITypeSymbol contract) =>
        Methods(contract).Where(m => IsDurable(m) || IsReadOnly(m)).Select(m => Diagnostic.Create(
            IsDurable(m) ? DurableNotReplicated : ReadOnlyNotReplicated, m.Locations.FirstOrDefault(), UnitNameOf(contract), m.Name));

    private void ReadTurn(AttributeData grain)
    {
        foreach (var arg in grain.NamedArguments)
        {
            switch (arg.Key)
            {
                case "IdleTimeoutMs" when arg.Value.Value is int idle: IdleTimeoutMs = idle; break;
                case "TurnTimeoutMs" when arg.Value.Value is int turn: TurnTimeoutMs = turn; break;
                case "Reentrant" when arg.Value.Value is bool reentrant: Reentrant = reentrant; break;
            }
        }
    }

    private void ReadReplication(AttributeData? grain)
    {
        foreach (var arg in grain?.NamedArguments ?? [])
        {
            switch (arg.Key)
            {
                case "Replicas" when arg.Value.Value is int replicas: Replicas = replicas; break;
                case "MaxReplicas" when arg.Value.Value is int maxReplicas: MaxReplicas = maxReplicas; break;
                case "Partitions" when arg.Value.Value is int partitions: Partitions = partitions; break;
                case "Id" when arg.Value.Value is int id: ExplicitId = id; break;
                case "Durability" when arg.Value.Value is int durability: Durability = durability; break;
                case "Replication" when arg.Value.Value is int replication: Replication = replication; break;
            }
        }
    }

    /// <summary>Reglas del contrato: claves (LSLGR001/002/005/007) y, si va al cluster, las de replicacion (LSLGR008-010, 012-014, 016, 017) o las de colocacion (LSLGR008, 017, 026).</summary>
    private void ReadContract(ITypeSymbol contract, Location? unitLocation, Compilation compilation, string networkType)
    {
        var name = UnitName;
        var replicated = IsReplicated;
        var clustered = IsClustered;

        if (replicated && (Replicas is not (3 or 5) || Partitions is <= 0 or > 65536))
            Diagnostics.Add(Diagnostic.Create(BadReplication, unitLocation, name, Replicas, Partitions));
        if (MaxReplicas != 0 && (!replicated || MaxReplicas < Replicas || MaxReplicas % 2 == 0))
            Diagnostics.Add(Diagnostic.Create(BadMaxReplicas, unitLocation, name, MaxReplicas, Replicas));

        // Colocada: Partitions reparte las claves entre los hosts (Replicas = 1 ya es valido).
        else if (IsPlaced && Partitions is <= 0 or > 65536)
            Diagnostics.Add(Diagnostic.Create(BadReplication, unitLocation, name, Replicas, Partitions));

        if (clustered && compilation.GetTypeByMetadataName(networkType) is null)
            Diagnostics.Add(Diagnostic.Create(NetworkMissing, unitLocation, name));

        ITypeSymbol? keyType = null;
        var mixed = false;
        // Orden ordinal de la firma: nombres generados estables sea cual sea el orden de declaracion o de metadatos.
        var methods = Methods(contract).OrderBy(m => m.ToDisplayString(), System.StringComparer.Ordinal).ToArray();

        foreach (var method in methods)
        {
            var location = method.Locations.FirstOrDefault();
            var keys = method.Parameters.Where(IsKey).ToArray();

            if (!replicated && IsDurable(method))
                Diagnostics.Add(Diagnostic.Create(DurableNotReplicated, location, name, method.Name));

            if (!replicated && IsReadOnly(method))
                Diagnostics.Add(Diagnostic.Create(ReadOnlyNotReplicated, location, name, method.Name));

            if (replicated && IsInterleaved(method))
                Diagnostics.Add(Diagnostic.Create(ReplicatedInterleave, location ?? unitLocation, name));

            if (keys.Length != 1)
            {
                Diagnostics.Add(Diagnostic.Create(KeyCount, location, name, method.Name));
                continue;
            }

            var key = keys[0];

            if (!OnWire(key))
            {
                Diagnostics.Add(Diagnostic.Create(KeyOffWire, key.Locations.FirstOrDefault() ?? location, name, method.Name));
                continue;
            }

            if (keyType is null) keyType = key.Type;
            else if (!SymbolEqualityComparer.Default.Equals(keyType, key.Type)) mixed = true;

            if (clustered) ReadOperation(method, key, location);
        }

        if (mixed) Diagnostics.Add(Diagnostic.Create(MixedKeys, unitLocation, name));
        else if (keyType is not null && !HasValueEquality(keyType))
            Diagnostics.Add(Diagnostic.Create(ReferenceKey, unitLocation, name, keyType.ToDisplayString()));
        else if (replicated && keyType is not null && !Equatable(keyType))
            Diagnostics.Add(Diagnostic.Create(KeyNotEquatable, unitLocation, name, keyType.ToDisplayString()));

        if (keyType is not null)
        {
            KeyType = keyType;
            KeyFullName = keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        if (ExplicitId < 0)
            Diagnostics.Add(Diagnostic.Create(BadUnitId, unitLocation, name, ExplicitId));

        ContractName = contract.ToDisplayString();
        UnitId = ExplicitId > 0 ? ExplicitId : StableId(ContractName);
    }

    private void ReadOperation(IMethodSymbol method, IParameterSymbol key, Location? location)
    {
        var durable = IsDurable(method);
        var readOnly = !IsPlaced && IsReadOnly(method);
        int staleness = readOnly ? StalenessOf(method) : 0;
        var (result, awaitable, stream) = Shape(method);

        if (stream)
        {
            if (IsPlaced)
                Diagnostics.Add(Diagnostic.Create(PlacedShape, location, UnitName, method.Name, "a streamed result"));
            else if (method.ReturnType is not INamedTypeSymbol returnType
                || returnType.OriginalDefinition.ToDisplayString() != "System.Collections.Generic.IAsyncEnumerable<T>"
                || returnType.TypeArguments[0] is not INamedTypeSymbol eventType
                || eventType.OriginalDefinition.ToDisplayString() != "SourceCrafter.LiteSpeedLink.GrainEvent<TEvent>"
                || StreamEventType is not null && !SymbolEqualityComparer.Default.Equals(StreamEventType, eventType.TypeArguments[0]))
                Diagnostics.Add(Diagnostic.Create(ReplicatedStream, location, UnitName, method.Name));
            else if (readOnly || method.Parameters.Any(p => !SymbolEqualityComparer.Default.Equals(p, key) && p.Type.ToDisplayString() != CancellationToken)
                || method.Parameters.Count(p => p.Type.ToDisplayString() == CancellationToken) > 1
                || method.Parameters.Any(p => p.RefKind is not RefKind.None || HasProcessors(p.GetAttributes()))
                || HasProcessors(method.GetReturnTypeAttributes()) || NotReplicable(method) is not null)
                Diagnostics.Add(Diagnostic.Create(StreamShape, location, UnitName, method.Name));
            else
            {
                StreamEventType = eventType.TypeArguments[0];
                Operations.Add(new(method, Operations.Count, durable, key, [key],
                    method.Parameters.FirstOrDefault(p => p.Type.ToDisplayString() == CancellationToken), null, false, StreamEvent: StreamEventType));
            }
            return;
        }

        if (readOnly)
        {
            string? bad = durable ? "is also [Durable]" : result is null ? "returns no value" : staleness < 0 ? "has a negative MaxStalenessMs" : null;
            if (bad is not null)
            {
                Diagnostics.Add(Diagnostic.Create(BadReadOnly, location, UnitName, method.Name, bad));
                return;
            }
        }

        // Colocada: un solo host ejecuta la llamada, asi que una operacion sin [Durable] puede devolver valor. Una lectura tambien.
        if (result is not null && !durable && !readOnly && !IsPlaced)
            Diagnostics.Add(Diagnostic.Create(InputReturns, location, UnitName, method.Name));

        IParameterSymbol? token = null;
        List<IParameterSymbol> wire = [];
        string? unsupported = HasProcessors(method.GetReturnTypeAttributes()) ? "a processor on its result" : NotReplicable(method);

        // [ClientCache] en una replicada devolveria el resultado anterior sin ejecutar la operacion (un cargo); para leer con cache estan
        // las lecturas [ReadOnly(MaxStalenessMs)]. En una colocada (consulta a un solo host) se mantiene.
        if (!IsPlaced && Has(method, "SourceCrafter.LiteSpeedLink.ClientCacheAttribute")) unsupported ??= "[ClientCache]";

        foreach (var p in method.Parameters)
        {
            if (p.RefKind is not RefKind.None) unsupported ??= "the " + p.RefKind.ToString().ToLowerInvariant() + " parameter '" + p.Name + "'";
            else if (p.Type.ToDisplayString() == CancellationToken)
            {
                if (token is null) token = p;
                else unsupported ??= "a second CancellationToken '" + p.Name + "'";
            }
            else if (!OnWire(p)) unsupported ??= "the injected parameter '" + p.Name + "'";
            else if (HasProcessors(p.GetAttributes())) unsupported ??= "a processor on '" + p.Name + "'";
            else wire.Add(p);
        }

        if (unsupported is not null)
        {
            Diagnostics.Add(IsPlaced
                ? Diagnostic.Create(PlacedShape, location, UnitName, method.Name, unsupported)
                : Diagnostic.Create(ReplicatedShape, location, UnitName, method.Name, unsupported));
            return;
        }

        Operations.Add(new(method, Operations.Count, durable, key, wire, token, result, awaitable, readOnly ? staleness : -1));
    }

    private void ReadState(ITypeSymbol? impl, Location? unitLocation)
    {
        ITypeSymbol? state = null;
        for (var type = impl?.BaseType; type is not null; type = type.BaseType)
        {
            var definition = type.OriginalDefinition.ToDisplayString();
            if (definition == GrainEvents && EventFullName is null)
            {
                EventType = type.TypeArguments[1];
                EventFullName = EventType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            }
            else if (definition == GrainState)
            {
                state = type.TypeArguments[0];
                break;
            }
        }

        if (state is null)
        {
            Diagnostics.Add(Diagnostic.Create(MissingState, unitLocation, UnitName));
            return;
        }

        foreach (var op in Operations.Where(op => op.StreamEvent is not null))
            if (!SymbolEqualityComparer.Default.Equals(EventType, op.StreamEvent))
                Diagnostics.Add(Diagnostic.Create(ReplicatedStream, op.Method.Locations.FirstOrDefault() ?? unitLocation, UnitName, op.Method.Name));

        StateFullName = state.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        _stateType = state;

        if (!Creatable(state) || Wire.KindOf(state) is not Wire.Kind.Packable)
            Diagnostics.Add(Diagnostic.Create(BadState, unitLocation, UnitName, state.ToDisplayString()));

        if (EventType is not null && Wire.UnionCases(EventType) is { } cases)
            foreach (var boxed in cases.Where(c => c.IsValueType))
                Diagnostics.Add(Diagnostic.Create(BoxedEventCase, unitLocation, UnitName, EventType.ToDisplayString(), boxed.ToDisplayString()));

        Disposal = impl!.AllInterfaces.Any(i => i.ToDisplayString() == "System.IAsyncDisposable") ? 2
            : impl.AllInterfaces.Any(i => i.ToDisplayString() == "System.IDisposable") ? 1
            : 0;
    }

    private ITypeSymbol? _stateType;

    /// <summary>
    /// LSLGR037: lo que se guarda en el log y los snapshots y viaja entre replicas (estado, eventos, resultados; con Log tambien los
    /// argumentos, que se reaplican) con el layout por defecto de MemoryPack. Un aviso por tipo; recorre casos de union, argumentos genericos,
    /// elementos de array y miembros publicos.
    /// </summary>
    private void ReadVersionTolerance(Location? unitLocation)
    {
        var roots = new List<ITypeSymbol>();
        if (_stateType is not null) roots.Add(_stateType);
        if (EventType is not null) roots.Add(EventType);
        foreach (var op in Operations)
        {
            if (op.Result is not null) roots.Add(op.Result);
            if (Replication == 1) roots.AddRange(op.Wire.Select(p => p.Type));
        }

        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var reported = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var root in roots)
            foreach (var type in DefaultLayout(root, seen))
                if (reported.Add(type))
                    Diagnostics.Add(Diagnostic.Create(NotVersionTolerant, unitLocation, UnitName, type.ToDisplayString()));
    }

    private static IEnumerable<ITypeSymbol> DefaultLayout(ITypeSymbol type, HashSet<ITypeSymbol> seen)
    {
        if (!seen.Add(type)) yield break;
        if (type is IArrayTypeSymbol array)
        {
            foreach (var t in DefaultLayout(array.ElementType, seen)) yield return t;
            yield break;
        }

        if (type is not INamedTypeSymbol named) yield break;

        var nested = new List<ITypeSymbol>(named.TypeArguments);
        if (Wire.UnionCases(named) is { } cases) nested.AddRange(cases);
        foreach (var attribute in named.GetAttributes())
        {
            switch (attribute.AttributeClass?.ToDisplayString())
            {
                case "MemoryPack.MemoryPackableAttribute":
                    // GenerateType.VersionTolerant (1) y CircularReference (2) escriben cada miembro con su longitud.
                    if (!attribute.ConstructorArguments.Any(a => a.Type?.ToDisplayString() == "MemoryPack.GenerateType" && a.Value is 1 or 2))
                        yield return named;
                    nested.AddRange(named.GetMembers().Where(m => !m.IsStatic && m.DeclaredAccessibility == Accessibility.Public)
                        .Select(m => m switch { IFieldSymbol f => f.Type, IPropertySymbol p => p.Type, _ => null })
                        .OfType<ITypeSymbol>());
                    break;
                case "MemoryPack.MemoryPackUnionAttribute" when attribute.ConstructorArguments is [_, { Value: ITypeSymbol unionCase }]:
                    nested.Add(unionCase);
                    break;
            }
        }

        foreach (var inner in nested)
            foreach (var t in DefaultLayout(inner, seen)) yield return t;
    }

    // Spec 6.11: llamadas cuyo valor cambia entre la ejecucion en el lider y su reaplicacion. Sintactico y solo en el cuerpo de la operacion:
    // cubre los casos comunes, no todos (un metodo auxiliar que los use no se ve).
    private static readonly HashSet<string> NonDeterministicMembers =
    [
        "System.DateTime.Now", "System.DateTime.UtcNow", "System.DateTime.Today", "System.DateTimeOffset.Now", "System.DateTimeOffset.UtcNow",
        "System.Environment.TickCount", "System.Environment.TickCount64", "System.Random.Shared", "System.Guid.NewGuid", "System.Threading.Tasks.Task.Delay",
    ];

    private static readonly HashSet<string> NonDeterministicTypes =
    [
        "System.Diagnostics.Stopwatch", "System.IO.File", "System.IO.Directory", "System.IO.FileStream", "System.Net.Http.HttpClient",
        "System.Net.Sockets.Socket", "System.Console",
    ];

    /// <summary>Unidad Log (spec 6.1, 6.11): cada operacion de escritura de la clase es sincrona (LSLGR034) y sin llamadas no deterministas comunes (LSLGR033).</summary>
    private void ReadDeterminism(ITypeSymbol? impl, Compilation compilation)
    {
        if (impl is null) return;
        foreach (var op in Operations.Where(op => op.ReadStalenessMs < 0 && op.StreamEvent is null))
        {
            if (impl.FindImplementationForInterfaceMember(op.Method) is not IMethodSymbol method) continue;
            if (method.IsAsync)
                Diagnostics.Add(Diagnostic.Create(AsyncLogOperation, method.Locations.FirstOrDefault(), UnitName, op.Method.Name));

            var reported = new HashSet<string>();
            foreach (var reference in method.DeclaringSyntaxReferences)
            {
                var body = reference.GetSyntax();
                var semantic = compilation.GetSemanticModel(body.SyntaxTree);
                foreach (var node in body.DescendantNodes())
                {
                    if (node is not (MemberAccessExpressionSyntax or BaseObjectCreationExpressionSyntax)) continue;
                    if (semantic.GetSymbolInfo(node).Symbol is not { } symbol || NonDeterministic(symbol) is not { } what || !reported.Add(what)) continue;
                    Diagnostics.Add(Diagnostic.Create(NonDeterministicCall, node.GetLocation(), UnitName, op.Method.Name, what));
                }
            }
        }
    }

    private static string? NonDeterministic(ISymbol symbol)
    {
        var type = symbol.ContainingType?.ToDisplayString();
        if (type is null) return null;
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor)
            return type == "System.Random" && constructor.Parameters.Length == 0 ? "new Random()"
                : NonDeterministicTypes.Contains(type) ? "new " + symbol.ContainingType!.Name + "(...)"
                : null;

        var member = type + "." + symbol.Name;
        return NonDeterministicMembers.Contains(member) || NonDeterministicTypes.Contains(type) ? member : null;
    }

    /// <summary>Resultado (null si no devuelve), si se espera, y si es un stream (IAsyncEnumerable/IEnumerable, como LSL).</summary>
    private static (ITypeSymbol? Result, bool Awaitable, bool Stream) Shape(IMethodSymbol method)
    {
        var type = method.ReturnType;

        if (method.ReturnsVoid) return (null, false, false);

        if (type is INamedTypeSymbol named)
        {
            switch (named.OriginalDefinition.ToDisplayString())
            {
                case "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask": return (null, true, false);
                case "System.Threading.Tasks.Task<TResult>" or "System.Threading.Tasks.ValueTask<TResult>": return (named.TypeArguments[0], true, false);
                case "System.Collections.Generic.IAsyncEnumerable<T>" or "System.Collections.Generic.IEnumerable<T>": return (null, false, true);
            }
        }

        return (type, false, false);
    }

    private static AttributeData? Grain(ITypeSymbol symbol) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == GrainAttribute);

    private static IEnumerable<IMethodSymbol> Methods(ITypeSymbol contract) =>
        contract.GetMembers().OfType<IMethodSymbol>().Where(m => m is { MethodKind: MethodKind.Ordinary, IsStatic: false });

    /// <summary>FNV-1a de 31 bits: estable entre procesos y compilaciones (nunca <c>GetHashCode</c>).</summary>
    private static int StableId(string text)
    {
        unchecked
        {
            var hash = 2166136261u;

            foreach (var ch in text) hash = (hash ^ ch) * 16777619u;

            return (int)(hash & 0x7FFFFFFF);
        }
    }

    /// <summary>
    /// La tabla busca por <c>Equals</c>/<c>GetHashCode</c>: con igualdad por referencia cada llamada traeria una clave nueva y crearia
    /// otra activacion.
    /// </summary>
    private static bool HasValueEquality(ITypeSymbol type) =>
        type.IsValueType
        || type.SpecialType is SpecialType.System_String
        || type.IsRecord
        || type is { TypeKind: TypeKind.Class } && Equatable(type);

    private static bool Equatable(ITypeSymbol type) => type.AllInterfaces.Any(i =>
        i.OriginalDefinition.ToDisplayString() == "System.IEquatable<T>" && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));

    /// <summary>La misma regla que el host aplica para leer un parametro de la peticion.</summary>
    private static bool OnWire(IParameterSymbol p) =>
        p.RefKind is not RefKind.Out
        && p.Type.ToDisplayString() != CancellationToken
        && !(p.Type is INamedTypeSymbol { IsGenericType: true } logger && logger.ConstructedFrom.ToDisplayString() == "Microsoft.Extensions.Logging.ILogger<TCategoryName>")
        && !p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is
            "SourceCrafter.DependencyInjection.Attributes.SingletonAttribute"
            or "SourceCrafter.DependencyInjection.Attributes.ScopedAttribute"
            or "SourceCrafter.DependencyInjection.Attributes.TransientAttribute");

    /// <summary>La regla de LSL para <c>[ClientProcessor&lt;T&gt;]</c>/<c>[ServerProcessor&lt;T&gt;]</c> (otra forma de llamada en el cliente).</summary>
    private static bool HasProcessors(IEnumerable<AttributeData> attributes) => attributes.Any(a =>
        a.AttributeClass is { IsGenericType: true, Name: "ClientProcessorAttribute" or "ServerProcessorAttribute" } ac
        && ac.ContainingNamespace?.ToDisplayString() == "SourceCrafter.LiteSpeedLink");

    /// <summary>
    /// <c>[ClientRetry]</c> repetiria la llamada con otro seq (la mutacion se aplicaria dos veces); <c>[ServerRetry]</c> y
    /// <c>[ServerCache]</c> nunca corren, porque el host LSL no sirve la operacion.
    /// </summary>
    private static string? NotReplicable(IMethodSymbol method) =>
        method.GetAttributes().Select(a => a.AttributeClass?.ToDisplayString()).FirstOrDefault(n => n is
            "SourceCrafter.LiteSpeedLink.ClientRetryAttribute" or "SourceCrafter.LiteSpeedLink.ServerRetryAttribute" or "SourceCrafter.LiteSpeedLink.ServerCacheAttribute")
            is { } name ? "[" + name.Substring(name.LastIndexOf('.') + 1).Replace("Attribute", "") + "]" : null;

    private static bool Has(ISymbol symbol, string attribute) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attribute);
}

/// <summary>
/// Operacion de una unidad replicada: <c>Index</c> (solo para nombrar sus miembros generados), sus parametros del cable (orden de LSL) y
/// su resultado. Su id en el cable es el de LSL (<c>OperationDescriptor.OpId</c>).
/// </summary>
internal sealed record ReplicatedOp(
    IMethodSymbol Method,
    int Index,
    bool Durable,
    IParameterSymbol Key,
    IReadOnlyList<IParameterSymbol> Wire,
    IParameterSymbol? Token,
    ITypeSymbol? Result,
    bool Awaitable,
    // MaxStalenessMs de una lectura [ReadOnly] (>= 0); -1 si no es lectura.
    int ReadStalenessMs = -1,
    ITypeSymbol? StreamEvent = null);
