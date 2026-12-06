using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SourceCrafter.LiteSpeedLink.Raft;

// Log en memoria. La posicion del entry de indice i es _entries[i - _baseIndex - 1]; _baseIndex es el ultimo indice cubierto por el snapshot (0 sin snapshot).
// Los datos de cada entry se copian a bloques propios del log (RaftDataArena): el llamador puede reutilizar su buffer y los entries no son
// objetos del heap que el GC copie en cada coleccion mientras esperan la compactacion.
public sealed class RaftLog
{
    readonly List<RaftEntry> _entries = new();
    readonly RaftDataArena _arena = new();
    long _baseIndex, _baseTerm;
    RaftSnapshot? _snapshot;

    /// <summary>Recibe cada cambio del log para guardarlo (null = solo en memoria).</summary>
    public IRaftLogJournal? Journal { get; set; }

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

    public bool TryEntry(long index, out RaftEntry entry)
    {
        if (index <= _baseIndex || index > LastIndex)
        {
            entry = default;
            return false;
        }

        entry = _entries[(int)(index - _baseIndex - 1)];
        return true;
    }

    public bool Matches(long index, long term) =>
        (index == 0 && term == 0) || (TryTerm(index, out long actual) && actual == term);

    /// <summary>
    /// Mayor indice &lt;= <paramref name="index"/> (y &lt;= LastIndex) cuyo termino no supera <paramref name="term"/> (findConflictByTerm de
    /// etcd): ahi termina lo que pudo coincidir con un log cuyo entry en <paramref name="index"/> es de <paramref name="term"/>, porque los
    /// terminos no bajan a lo largo del log. Para en la base del snapshot.
    /// </summary>
    public long FindConflictByTerm(long index, long term)
    {
        index = Math.Min(index, LastIndex);
        while (index > _baseIndex && TermAt(index) > term)
        {
            index--;
        }

        return index;
    }

    /// <summary>
    /// Aplica entries tras (prevIndex, prevTerm). Devuelve el indice de coincidencia prevIndex + entries.Length, o -1 si el prefijo no coincide.
    /// Solo se trunca desde la primera discrepancia de termino; los entries que ya coinciden se conservan.
    /// El seguidor debe usar este valor, no LastIndex, para el commit: el log puede tener un sufijo no verificado.
    /// </summary>
    public long Append(long prevIndex, long prevTerm, ReadOnlySpan<RaftEntry> entries)
    {
        long matchIndex = prevIndex + entries.Length;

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
                Debug.Assert(entries[j].Index is 0 || entries[j].Index == prevIndex + 1 + j);
                _entries.Add(entries[j] with { Index = prevIndex + 1 + j, Data = _arena.Copy(entries[j].Data.Span) });
            }

            Journal?.Appended(prevIndex + 1 + i, CollectionsMarshal.AsSpan(_entries)[position..]);
        }

        return matchIndex;
    }

    public void AppendLeader(RaftEntry entry)
    {
        Debug.Assert(entry.Term >= LastTerm);
        _entries.Add(entry with { Index = LastIndex + 1, Data = _arena.Copy(entry.Data.Span) });
        Journal?.Appended(LastIndex, CollectionsMarshal.AsSpan(_entries)[^1..]);
    }

    /// <summary>
    /// Reaplicacion de un <see cref="IRaftLogJournal.Appended"/> guardado: descarta desde <paramref name="fromIndex"/> y anade
    /// <paramref name="entries"/> (con sus indices). <paramref name="fromIndex"/> debe estar en [FirstIndex, LastIndex + 1]; si no, los
    /// datos guardados no son un log coherente.
    /// </summary>
    public void ReplaceFrom(long fromIndex, ReadOnlySpan<RaftEntry> entries)
    {
        if (fromIndex < FirstIndex || fromIndex > LastIndex + 1)
        {
            throw new InvalidDataException($"Log entries from {fromIndex} do not follow a log of [{FirstIndex}, {LastIndex}].");
        }

        int position = (int)(fromIndex - _baseIndex - 1);
        _entries.RemoveRange(position, _entries.Count - position);
        for (int j = 0; j < entries.Length; j++)
        {
            _entries.Add(entries[j] with { Index = fromIndex + j, Data = _arena.Copy(entries[j].Data.Span) });
        }

        Journal?.Appended(fromIndex, CollectionsMarshal.AsSpan(_entries)[position..]);
    }

    // Vacio si from ya esta compactado: en ese caso el lider debe enviar el snapshot. Hasta max entries y maxBytes bytes de datos;
    // siempre al menos uno aunque pase de maxBytes (si no, un entry grande no saldria nunca).
    public void Slice(long from, int max, List<RaftEntry> into, int maxBytes = int.MaxValue)
    {
        if (from < FirstIndex)
        {
            return;
        }

        long index = from;
        long end = Math.Min(LastIndex, index + max - 1);
        long bytes = 0;
        for (; index <= end; index++)
        {
            RaftEntry entry = _entries[(int)(index - _baseIndex - 1)];
            bytes += entry.Data.Length;
            if (bytes > maxBytes && index > from)
            {
                break;
            }

            into.Add(entry);
        }
    }

    public void Compact(RaftSnapshot snapshot)
    {
        if (snapshot.LastIndex <= _baseIndex)
        {
            return;
        }

        CompactCore(snapshot);
        Journal?.Restored(snapshot);
    }

    void CompactCore(RaftSnapshot snapshot)
    {
        Debug.Assert(snapshot.LastIndex > LastIndex || TermAt(snapshot.LastIndex) == snapshot.LastTerm);
        _entries.RemoveRange(0, (int)Math.Min(_entries.Count, snapshot.LastIndex - _baseIndex));
        SetBase(snapshot);
    }

    // Un snapshot no mas nuevo que la base se ignora. Si el log contiene su (indice, termino), se conserva el sufijo posterior; si no, el log se sustituye.
    public void Restore(RaftSnapshot snapshot)
    {
        if (snapshot.LastIndex <= _baseIndex)
        {
            return;
        }

        if (snapshot.LastIndex <= LastIndex && Matches(snapshot.LastIndex, snapshot.LastTerm))
        {
            CompactCore(snapshot);
        }
        else
        {
            _entries.Clear();
            SetBase(snapshot);
        }

        Journal?.Restored(snapshot);
    }

    long TermAt(long index) => _entries[(int)(index - _baseIndex - 1)].Term;

    void SetBase(RaftSnapshot snapshot)
    {
        _baseIndex = snapshot.LastIndex;
        _baseTerm = snapshot.LastTerm;
        _snapshot = snapshot;
    }
}
