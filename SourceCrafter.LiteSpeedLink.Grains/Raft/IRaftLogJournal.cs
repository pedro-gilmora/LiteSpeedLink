namespace SourceCrafter.LiteSpeedLink.Raft;

/// <summary>
/// Cambios de un <see cref="RaftLog"/>, en orden, para guardarlos (Durability = LocalLog). Reaplicarlos sobre un log vacio con
/// <see cref="RaftLog.ReplaceFrom"/> y <see cref="RaftLog.Restore"/> da el mismo log. Se llaman dentro de la operacion del log, en el hilo
/// de su replica; los entries son los del log (su memoria no cambia despues).
/// </summary>
public interface IRaftLogJournal
{
    /// <summary>El log tiene <paramref name="entries"/> desde <paramref name="fromIndex"/>; lo que hubiera desde ahi se descarta.</summary>
    void Appended(long fromIndex, ReadOnlySpan<RaftEntry> entries);

    /// <summary>
    /// Base nueva: <paramref name="snapshot"/>. Compactacion (se conserva el sufijo que la sigue) o instalacion (el log se sustituye):
    /// <see cref="RaftLog.Restore"/> distingue las dos al reaplicar.
    /// </summary>
    void Restored(RaftSnapshot snapshot);
}
