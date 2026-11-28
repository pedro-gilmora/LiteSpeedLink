using System.Buffers;
using System.ComponentModel;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Base del estado persistente que crea el codigo generado; la tabla de grains lo lee al activar y desaloja la activacion cuyo estado
/// quedo <see cref="Stale"/>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Advanced)]
public abstract class PersistentState
{
    private protected PersistentState() { }

    /// <summary>Un conflicto de etag sin lectura posterior: el estado en memoria ya no es el del almacen.</summary>
    internal volatile bool Stale;

    public abstract ValueTask ReadStateAsync();
}

/// <summary>Estado de una clave en un <see cref="IGrainStorage"/>, con el codec generado de <typeparamref name="TState"/> (MemoryPack, sin reflexion).</summary>
[EditorBrowsable(EditorBrowsableState.Advanced)]
public sealed class PersistentState<TState, TCodec> : PersistentState, IPersistentState<TState> where TCodec : IStateCodec<TState>
{
    readonly IGrainStorage _storage;
    readonly string _unit;
    readonly ReadOnlyMemory<byte> _key;

    // Reutilizado entre escrituras de la activacion; dos escrituras a la vez (grain reentrante) no lo comparten.
    // ponytail: queda con el tamano del mayor estado escrito mientras vive la activacion; un pool si los estados grandes abundan.
    ArrayBufferWriter<byte>? _buffer;

    public PersistentState(IGrainStorage storage, string unit, ReadOnlyMemory<byte> key)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(unit);
        _storage = storage;
        _unit = unit;
        _key = key;
        State = TCodec.Create();
    }

    public TState State { get; set; }

    public string? Etag { get; private set; }

    public bool RecordExists { get; private set; }

    public override async ValueTask ReadStateAsync()
    {
        var (data, etag) = await _storage.ReadAsync(_unit, _key).ConfigureAwait(false);

        State = data is null ? TCodec.Create() : TCodec.Read(data);
        Etag = etag;
        RecordExists = data is not null;
        Stale = false;
    }

    public async ValueTask WriteStateAsync()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null) ?? new ArrayBufferWriter<byte>();
        var settled = false;

        try
        {
            TCodec.Write(buffer, State);
            Etag = await _storage.WriteAsync(_unit, _key, buffer.WrittenMemory, Etag).ConfigureAwait(false);
            RecordExists = true;
            settled = true;
        }
        catch (GrainStateConflictException)
        {
            settled = true;
            Stale = true;
            throw;
        }
        finally
        {
            // Tras otro fallo (un timeout del cliente del almacen) el envio podria seguir leyendo el buffer: no se reutiliza.
            if (settled)
            {
                buffer.ResetWrittenCount();
                _buffer = buffer;
            }
        }
    }

    public async ValueTask ClearStateAsync()
    {
        try
        {
            Etag = await _storage.ClearAsync(_unit, _key, Etag).ConfigureAwait(false);
        }
        catch (GrainStateConflictException)
        {
            Stale = true;
            throw;
        }

        State = TCodec.Create();
        RecordExists = false;
    }
}
