// Fuente compartida por el arnes en memoria (PartialHarness) y el cargador real: marcadores y contadores que el
// codigo escrito por los parciales de prueba llama. Se compila en el proyecto de pruebas (EndToEndTest) y el arnes
// lee este mismo archivo como recurso incrustado para sus compilaciones en memoria.
namespace PartialProbe
{
    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkA : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkB : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkReplace : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkThrow : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkThrowRead : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkAwait : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkCallAwait : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkAll : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkContainer : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkToken : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkSelf : global::System.Attribute { }

    [global::System.AttributeUsage(global::System.AttributeTargets.All)] public sealed class MarkLifecycle : global::System.Attribute { }

    /// <summary>Pasos del ciclo de vida que escribe TestA (<c>MarkLifecycle</c>) y la liberacion de un recurso del contenedor, en orden.</summary>
    public static class Lifecycle
    {
        private static readonly global::System.Collections.Concurrent.ConcurrentQueue<string> steps = new();

        public static string[] Steps => steps.ToArray();

        public static global::System.Threading.Tasks.ValueTask Step(string name, object provider, global::System.Threading.CancellationToken token = default)
        {
            steps.Enqueue(name);
            return default;
        }

        public static void Clear() => steps.Clear();
    }

    /// <summary>Recurso singleton del contenedor: registra su liberacion en <see cref="Lifecycle"/>.</summary>
    public sealed class LifecycleResource : global::System.IDisposable
    {
        public void Dispose() => _ = Lifecycle.Step("disposed", this);
    }

    public static class Counters
    {
        private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<string, int> counts = new();
        private static int open;

        public static int Enter(string op) => counts.AddOrUpdate(op, 1, static (_, c) => c + 1);

        public static global::System.IDisposable EnterScope(string op)
        {
            Enter(op);
            global::System.Threading.Interlocked.Increment(ref open);
            return new Scope();
        }

        public static T Pass<T>(object token, T value) => value;

        public static void Hit(string name) => Enter(name);

        public static T Route<T>(T connection)
        {
            Enter("Route");
            return connection;
        }

        public static int Count(string name) => counts.TryGetValue(name, out var c) ? c : 0;

        public static bool ScopeOpen => global::System.Threading.Volatile.Read(ref open) > 0;

        public static void Reset()
        {
            counts.Clear();
            global::System.Threading.Volatile.Write(ref open, 0);
        }

        private sealed class Scope : global::System.IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (global::System.Threading.Interlocked.Exchange(ref disposed, 1) == 0)
                    global::System.Threading.Interlocked.Decrement(ref open);
            }
        }
    }

    public sealed class Disposable : global::System.IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }
}
