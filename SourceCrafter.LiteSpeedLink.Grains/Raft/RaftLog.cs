namespace SourceCrafter.LiteSpeedLink.Raft;

// Log en memoria. La posicion del entry de indice i es _entries[i - _baseIndex - 1]; _baseIndex es el ultimo indice cubierto por el snapshot (0 sin snapshot).
public sealed class RaftLog
{
    readonly List<RaftEntry> _entries = new();
    long _baseIndex, _baseTerm;
    RaftSnapshot? _snapshot;

    public long FirstIndex => _baseIndex + 1;
    public long LastIndex => _baseIndex + _entries.Count;
    public long LastTerm => _entries.Count == 0 ? _baseTerm : _entries[^1].Term;
    public RaftSnapshot? Snapshot => _snapshot;

    public bool TryTerm(long index, out long term)
    {
        if (index < _baseIndex || index > LastIndex)
        {
            term = 0;
            return false;
        }

        term = index == _baseIndex ? _baseTerm : _entries[(int)(index - _baseIndex - 1)].Term;
        return true;
    }

    public bool Matches(long index, long term) =>
        (index == 0 && term == 0) || (TryTerm(index, out long actual) && actual == term);

    // Devuelve el nuevo ultimo indice, o -1 si el prefijo no coincide. Los entries que ya coinciden se conservan: solo se trunca desde la primera discrepancia de termino.
    public long Append(long prevIndex, long prevTerm, ReadOnlySpan<RaftEntry> entries)
    {
        // Lo que cubre el snapshot ya esta comprometido y no se puede verificar: se omite.
        if (prevIndex < _baseIndex)
        {
            int covered = (int)Math.Min(entries.Length, _baseIndex - prevIndex);
            entries = entries[covered..];
            prevIndex = _baseIndex;
            prevTerm = _baseTerm;
        }

        if (prevIndex > LastIndex || !TryTerm(prevIndex, out long term) || term != prevTerm)
        {
            return -1;
        }

        int i = 0;
        while (i < entries.Length && prevIndex + 1 + i <= LastIndex && TermAt(prevIndex + 1 + i) == entries[i].Term)
        {
            i++;
        }

        if (i < entries.Length)
        {
            int position = (int)(prevIndex + 1 + i - _baseIndex - 1);
            _entries.RemoveRange(position, _entries.Count - position);
            for (int j = i; j < entries.Length; j++)
            {
                _entries.Add(entries[j] with { Index = prevIndex + 1 + j });
            }
        }

        return LastIndex;
    }

    public void AppendLeader(RaftEntry entry) => _entries.Add(entry with { Index = LastIndex + 1 });

    public void Slice(long from, int max, List<RaftEntry> into)
    {
        long index = Math.Max(from, FirstIndex);
        long end = Math.Min(LastIndex, index + max - 1);
        for (; index <= end; index++)
        {
            into.Add(_entries[(int)(index - _baseIndex - 1)]);
        }
    }

    public void Compact(RaftSnapshot snapshot)
    {
        if (snapshot.LastIndex <= _baseIndex)
        {
            return;
        }

        _entries.RemoveRange(0, (int)Math.Min(_entries.Count, snapshot.LastIndex - _baseIndex));
        SetBase(snapshot);
    }

    // Sustituye el log entero; lo usa el seguidor al instalar un snapshot mas nuevo que su log.
    public void Restore(RaftSnapshot snapshot)
    {
        _entries.Clear();
        SetBase(snapshot);
    }

    long TermAt(long index) => _entries[(int)(index - _baseIndex - 1)].Term;

    void SetBase(RaftSnapshot snapshot)
    {
        _baseIndex = snapshot.LastIndex;
        _baseTerm = snapshot.LastTerm;
        _snapshot = snapshot;
    }
}
