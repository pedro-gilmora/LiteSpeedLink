using System.Globalization;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// <see cref="IGrainStorage"/> en memoria del proceso, con la misma semantica de etag que los almacenes externos (version creciente por
/// registro, lapida al borrar). Para pruebas, un solo host, o estado que puede perderse con el proceso.
/// </summary>
public sealed class MemoryGrainStorage : IGrainStorage
{
    // ponytail: un cerrojo para todo el almacen (cada operacion es una busqueda y una copia); por unidad o por franjas si llega a contender.
    readonly Dictionary<(string Unit, byte[] Key), (byte[]? State, long Version)> _records = new(RecordKeyComparer.Instance);
    readonly Lock _gate = new();

    public ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key)
    {
        // Copia: quien lee no puede cambiar lo guardado.
        lock (_gate)
            return new(_records.TryGetValue((unit, key.ToArray()), out var record) ? (record.State?.ToArray(), Etag(record.Version)) : (null, null));
    }

    public ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag)
    {
        var copy = state.ToArray();

        lock (_gate)
        {
            var version = Check(unit, key.ToArray(), etag, out var id);
            _records[id] = (copy, ++version);
            return new(Etag(version));
        }
    }

    public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag)
    {
        lock (_gate)
        {
            var version = Check(unit, key.ToArray(), etag, out var id);

            if (version == 0) return new((string?)null);

            _records[id] = (null, ++version);
            return new(Etag(version));
        }
    }

    // La version guardada (0 sin registro) si coincide con el etag; si no, el conflicto.
    long Check(string unit, byte[] key, string? etag, out (string, byte[]) id)
    {
        id = (unit, key);
        var stored = _records.TryGetValue(id, out var record) ? record.Version : 0;

        if (etag is null ? stored != 0 : stored == 0 || !long.TryParse(etag, NumberStyles.None, CultureInfo.InvariantCulture, out var expected) || expected != stored)
            throw new GrainStateConflictException(unit, stored == 0 ? null : Etag(stored), etag);

        return stored;
    }

    static string Etag(long version) => version.ToString(CultureInfo.InvariantCulture);

    sealed class RecordKeyComparer : IEqualityComparer<(string Unit, byte[] Key)>
    {
        public static readonly RecordKeyComparer Instance = new();

        public bool Equals((string Unit, byte[] Key) x, (string Unit, byte[] Key) y) => x.Unit == y.Unit && x.Key.AsSpan().SequenceEqual(y.Key);

        public int GetHashCode((string Unit, byte[] Key) obj)
        {
            HashCode hash = new();
            hash.Add(obj.Unit);
            hash.AddBytes(obj.Key);
            return hash.ToHashCode();
        }
    }
}
