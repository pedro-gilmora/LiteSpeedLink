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

    // Lectura, escritura y borrado de uno en uno: los miembros [Interleave] o un grain reentrante no se pisan el etag.
    readonly SemaphoreSlim _gate = new(1, 1);

    // Reutilizado entre escrituras de la activacion (bajo _gate).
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
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            var (data, etag) = await _storage.ReadAsync(_unit, _key).ConfigureAwait(false);

            State = data is null ? TCodec.Create() : TCodec.Read(data);
            Etag = etag;
            RecordExists = data is not null;
            Stale = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask WriteStateAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        var buffer = _buffer ?? new ArrayBufferWriter<byte>();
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
        catch (Exception)
        {
            // Otro fallo (almacen caido, tanda fallida, timeout): no se sabe si se guardo, y el estado en memoria lleva el cambio de una
            // llamada que fallo. La activacion se desaloja y la siguiente lee el almacen: si no, la proxima escritura guardaria ese cambio y
            // un reintento del cliente lo aplicaria dos veces.
            Stale = true;
            throw;
        }
        finally
        {
            // Tras otro fallo (un timeout del cliente del almacen) el envio podria seguir leyendo el buffer: no se reutiliza.
            if (settled) buffer.ResetWrittenCount();

            _buffer = settled ? buffer : null;
            _gate.Release();
        }
    }

    public async ValueTask ClearStateAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            Etag = await _storage.ClearAsync(_unit, _key, Etag).ConfigureAwait(false);
            State = TCodec.Create();
            RecordExists = false;
        }
        catch (Exception)
        {
            // Conflicto u otro fallo: el estado en memoria ya no es de fiar (ver WriteStateAsync).
            Stale = true;
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }
}
