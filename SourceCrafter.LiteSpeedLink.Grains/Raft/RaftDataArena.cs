namespace SourceCrafter.LiteSpeedLink.Raft;

/// <summary>
/// Datos de los entries de un <see cref="RaftLog"/>, contiguos en bloques del Pinned Object Heap: el GC nunca los mueve ni los copia, asi
/// que un entry que espera la compactacion no cuesta en cada coleccion efimera (sin esto, cada entry era un byte[] que sobrevivia a gen0 y
/// gen1 y se copiaba dos veces). Solo se anade; un bloque lleno no se reutiliza: lo libera el GC cuando ya nada apunta a el (el log compacta en
/// orden, asi que los bloques mueren en orden). Quien guarde bytes de un entry mas alla de su compactacion debe copiarlos (lo hace el estado
/// de la particion al aplicar); si no, retendria el bloque entero. Un solo hilo (el del log).
/// </summary>
sealed class RaftDataArena
{
    // Una particion poco activa se queda en bloques pequenos; una activa crece hasta MaxChunk.
    const int MinChunk = 4096, MaxChunk = 65536;

    byte[]? _chunk;
    int _used, _next = MinChunk;

    public ReadOnlyMemory<byte> Copy(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return default;
        }

        if (data.Length > MaxChunk / 4)
        {
            byte[] own = GC.AllocateUninitializedArray<byte>(data.Length, pinned: true);
            data.CopyTo(own);
            return own;
        }

        if (_chunk is null || _chunk.Length - _used < data.Length)
        {
            _chunk = GC.AllocateUninitializedArray<byte>(Math.Max(_next, data.Length), pinned: true);
            _used = 0;
            _next = Math.Min(_next * 2, MaxChunk);
        }

        data.CopyTo(_chunk.AsSpan(_used));
        var copy = new ReadOnlyMemory<byte>(_chunk, _used, data.Length);
        _used += data.Length;
        return copy;
    }
}
