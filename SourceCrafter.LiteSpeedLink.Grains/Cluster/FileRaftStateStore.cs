using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Fichero de frames: cada escritura es [len varint][crc32c LE][registros]. Los registros son append-only y cada commit
// es un solo frame, asi que se aplica entero o no se aplica. Al abrir se compacta a un frame con un registro por particion
// (mas la encarnacion maxima), con temporal, fsync y renombrado durable.
public sealed partial class FileRaftStateStore : IRaftStateStore
{
    const byte HardStateKind = 1;
    const byte IncarnationKind = 2;

    readonly string _path;
    readonly object _lock = new();
    // Guardado por _lock.
    readonly Dictionary<(int Unit, int Partition), HardState> _durable = new();
    readonly Dictionary<(int Unit, int Partition), HardState> _staged = new();
    long _stageSeq;
    long _flushedSeq;
    // Guardado por _ioGate: escrituras, fsync y el lote del commit en curso.
    readonly SemaphoreSlim _ioGate = new(1, 1);
    readonly ArrayBufferWriter<byte> _payload = new();
    readonly ArrayBufferWriter<byte> _header = new();
    readonly Dictionary<(int Unit, int Partition), HardState> _batch = new();
    readonly FileStream _file;
    readonly RaftLogFiles _log;
    long _incarnation;
    Exception? _fault;
    int _commitCount;

    /// <param name="path">Fichero del estado duro; el WAL de los logs (LocalLog) va en el directorio <c>path + ".log"</c>.</param>
    /// <param name="logFlushMs">Intervalo de fsync del WAL para lo staged sin <c>sync</c> (0 = solo al rodar y al cerrar).</param>
    public FileRaftStateStore(string path, int logFlushMs = 100) : this(path, logFlushMs, 64L * 1024 * 1024)
    {
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public FileRaftStateStore(string path, int logFlushMs, long logSegmentBytes)
    {
        _path = LongPathSafe(Path.GetFullPath(path));
        if (File.Exists(_path)) Replay(File.ReadAllBytes(_path));
        Compact();
        _log = new RaftLogFiles(_path + ".log", logFlushMs, logSegmentBytes);
        _file = RetryShared(() => new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.None, bufferSize: 0));
    }

    // Flushes que han escrito datos (los commits sin nada staged no cuentan).
    public int CommitCount => Volatile.Read(ref _commitCount);

    /// <summary>fsyncs del WAL (diagnostico).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long LogFsyncs => _log.Fsyncs;

    /// <summary>Particiones reescritas por el copy-forward del WAL (diagnostico).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long LogCopyForwards => _log.CopyForwards;

    public IReadOnlyCollection<(int Unit, int Partition)> PersistedPartitions => _log.Persisted;

    public bool KeepsLogs => true;

    public void StageLogState(int unit, int partition, bool reset, bool trusted)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(unit);
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        lock (_lock)
        {
            _log.StageLogState(unit, partition, reset, trusted);
            _stageSeq++;
        }
    }

    // Copia de lo que habra en disco (escrito y staged), sin un commit a medias: espera al gate de I/O (solo al crear o reconstruir una replica).
    public RaftLog? LoadLog(int unit, int partition)
    {
        _ioGate.Wait();
        try
        {
            lock (_lock) return _log.Copy(unit, partition);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public void StageEntries(int unit, int partition, long fromIndex, ReadOnlySpan<RaftEntry> entries, bool sync)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(unit);
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        ArgumentOutOfRangeException.ThrowIfLessThan(fromIndex, 1);
        lock (_lock)
        {
            _log.StageEntries(unit, partition, fromIndex, entries, sync);
            _stageSeq++;
        }
    }

    // sync se ignora: solo el snapshot que sustituye el log se escribe en la barrera, y con fsync; uno que el log contiene (compactacion)
    // lo guarda el copy-forward del WAL.
    public void StageSnapshot(int unit, int partition, RaftSnapshot snapshot, bool sync)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(unit);
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_lock)
        {
            _log.StageSnapshot(unit, partition, snapshot);
            _stageSeq++;
        }
    }

    // Lo staged, si existe; si no, lo durable. Un voto staged sin commit ya es visible para una replica reconstruida.
    public HardState Load(int unit, int partition)
    {
        lock (_lock)
        {
            if (_staged.TryGetValue((unit, partition), out var staged)) return staged;
            return _durable.TryGetValue((unit, partition), out var state) ? state : default;
        }
    }

    public void Stage(int unit, int partition, HardState state)
    {
        // Los registros codifican sin signo: un negativo produciria un frame con CRC bueno que el open rechazaria.
        RaftStateValidation.Validate(unit, partition, state);
        lock (_lock)
        {
            RaftStateValidation.CheckSuccessor(_staged, _durable, unit, partition, state);
            _staged[(unit, partition)] = state;
            _stageSeq++;
        }
    }

    public bool HasStaged
    {
        get { lock (_lock) return _staged.Count > 0 || _log.HasStaged; }
    }

    public ValueTask CommitAsync(CancellationToken token)
    {
        ValueTask<bool> write = WriteCoreAsync(token, deferLogSync: false);
        return write.IsCompletedSuccessfully ? default : new ValueTask(write.AsTask());
    }

    public ValueTask<bool> WriteAsync(CancellationToken token) => WriteCoreAsync(token, deferLogSync: true);

    // Fsync del log que dejo pendiente WriteAsync; despues avisa (OnLogSynced) y borra lo que el registro durable sustituye.
    public async ValueTask SyncLogAsync(CancellationToken token)
    {
        await _ioGate.WaitAsync(token);
        try
        {
            ThrowIfFaulted();
            try
            {
                _log.FinishSync();
            }
            catch (Exception ex)
            {
                _fault ??= ex;
                throw;
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public void OnLogSynced(Action<int, int, long, long> callback) => _log.Synced = callback;

    async ValueTask<bool> WriteCoreAsync(CancellationToken token, bool deferLogSync)
    {
        long target;
        lock (_lock)
        {
            target = _stageSeq;
            if (_flushedSeq >= target && (deferLogSync || !_log.SyncPending)) return false;
        }

        await _ioGate.WaitAsync(token);
        try
        {
            ThrowIfFaulted();
            long covered;
            lock (_lock)
            {
                // Un flush que ya corria pudo cubrir este Stage mientras esperabamos el gate.
                if (_flushedSeq >= target && (deferLogSync || !_log.SyncPending)) return false;
                covered = _stageSeq;
                _batch.Clear();
                foreach (var entry in _staged) _batch.Add(entry.Key, entry.Value);
                _log.TakeStaged();
            }

            if (_batch.Count > 0)
            {
                _payload.Clear();
                foreach (var entry in _batch) AppendHardState(_payload, entry.Key, entry.Value);
                Persist();
                Interlocked.Increment(ref _commitCount);
            }

            // Despues del estado duro y antes de que salga ningun mensaje (el pump espera a este commit).
            bool syncPending;
            try
            {
                syncPending = _log.Commit(deferLogSync);
            }
            catch (Exception ex)
            {
                _fault ??= ex;
                throw;
            }

            lock (_lock)
            {
                foreach (var entry in _batch)
                {
                    _durable[entry.Key] = entry.Value;
                    // Si un Stage posterior dejo el mismo valor ya es durable; si cambio, se conserva para el siguiente commit.
                    if (_staged.TryGetValue(entry.Key, out var staged) && staged == entry.Value) _staged.Remove(entry.Key);
                }
                _flushedSeq = covered;
            }

            return syncPending;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public long NextIncarnation()
    {
        _ioGate.Wait();
        try
        {
            ThrowIfFaulted();
            _payload.Clear();
            AppendIncarnation(_payload, _incarnation + 1);
            Persist();
            return ++_incarnation;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _ioGate.WaitAsync();
        try
        {
            // Tras un fallo no hay nada que vaciar: el error de cierre no aporta y ocultaria el original.
            try
            {
                await _file.DisposeAsync();
            }
            catch (Exception) when (_fault is not null)
            {
            }
            finally
            {
                _log.Dispose();
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    // Recorre frames completos. Un frame corto o con CRC malo corta la lectura: si tras el hay algun frame valido es corrupcion
    // en mitad del fichero (un corte no la produce) y se falla; si no, es un tail roto y se descarta al compactar.
    void Replay(ReadOnlySpan<byte> file)
    {
        ReadOnlySpan<byte> source = file;
        while (!source.IsEmpty)
        {
            if (!TryReadFrame(ref source, out ReadOnlySpan<byte> payload))
            {
                if (HasFrameAfter(source)) throw new InvalidDataException("Corrupcion en mitad del fichero de estado Raft.");
                return;
            }
            ApplyFrame(payload);
        }
    }

    // ponytail: solo corre al fallar un frame y cuesta un CRC por offset, O(bytes x tamaño de frame) en el open. Tope: un
    // fichero de decenas de MB con corrupcion temprana tarda segundos. Mejora: CRC de cabecera para rechazar la longitud sin leer el payload.
    static bool HasFrameAfter(ReadOnlySpan<byte> failed)
    {
        for (int i = 1; i < failed.Length; i++)
        {
            ReadOnlySpan<byte> candidate = failed[i..];
            if (TryReadFrame(ref candidate, out _)) return true;
        }
        return false;
    }

    static bool TryReadFrame(ref ReadOnlySpan<byte> source, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        ReadOnlySpan<byte> rest = source;
        ulong length;
        try
        {
            length = Varint.Read(ref rest);
        }
        catch (InvalidDataException)
        {
            return false;
        }
        // Un frame vacio no lo escribe nadie; un tail a ceros (len 0, crc 0) no debe pasar por valido.
        if (length == 0 || rest.Length < 4 || length > (ulong)(rest.Length - 4)) return false;

        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(rest);
        rest = rest[4..];
        payload = rest[..(int)length];
        if (Crc32C(payload) != crc) return false;

        source = rest[(int)length..];
        return true;
    }

    // Un frame con CRC bueno pero registros invalidos es corrupcion real: el constructor falla y no aplica nada a medias.
    void ApplyFrame(ReadOnlySpan<byte> payload)
    {
        while (!payload.IsEmpty)
        {
            switch (Varint.ReadByte(ref payload))
            {
                case HardStateKind:
                    int unit = ReadInt(ref payload);
                    int partition = ReadInt(ref payload);
                    long term = ReadLong(ref payload);
                    int votedFor = ReadInt(ref payload);
                    if (_durable.TryGetValue((unit, partition), out var previous) && term < previous.CurrentTerm)
                        throw new InvalidDataException("El termino de una particion retrocede: corrupcion.");
                    _durable[(unit, partition)] = new HardState(term, votedFor);
                    break;
                case IncarnationKind:
                    _incarnation = Math.Max(_incarnation, ReadLong(ref payload));
                    break;
                default:
                    throw new InvalidDataException("Tipo de registro desconocido.");
            }
        }
    }

    void Compact()
    {
        _payload.Clear();
        if (_incarnation > 0) AppendIncarnation(_payload, _incarnation);
        foreach (var entry in _durable) AppendHardState(_payload, entry.Key, entry.Value);

        string temp = _path + ".compact";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0))
        {
            WriteFrame(file);
            file.Flush(true);
        }
        DurableMove(temp, _path);
    }

    // Llamar con _ioGate tomado. Un fallo deja el almacen inutilizable: un frame a medias seguido de mas escrituras
    // se perderia al releer, asi que no se reintenta.
    void Persist()
    {
        try
        {
            WriteFrame(_file);
            _file.Flush(true);
        }
        catch (Exception ex)
        {
            _fault = ex;
            throw;
        }
    }

    // Escribe [len][crc][registros] de _payload; no hace flush.
    void WriteFrame(FileStream file)
    {
        if (_payload.WrittenCount == 0) return;
        _header.Clear();
        Varint.Write(_header, (ulong)_payload.WrittenCount);
        BinaryPrimitives.WriteUInt32LittleEndian(_header.GetSpan(4), Crc32C(_payload.WrittenSpan));
        _header.Advance(4);
        file.Write(_header.WrittenSpan);
        file.Write(_payload.WrittenSpan);
    }

    void ThrowIfFaulted()
    {
        if (_fault is not null) throw new InvalidOperationException("Almacen de estado Raft inutilizable tras un fallo de escritura.", _fault);
    }

    static void AppendHardState(ArrayBufferWriter<byte> writer, (int Unit, int Partition) key, HardState state)
    {
        Varint.WriteByte(writer, HardStateKind);
        Varint.Write(writer, (ulong)key.Unit);
        Varint.Write(writer, (ulong)key.Partition);
        Varint.Write(writer, (ulong)state.CurrentTerm);
        Varint.Write(writer, (ulong)state.VotedFor);
    }

    static void AppendIncarnation(ArrayBufferWriter<byte> writer, long incarnation)
    {
        Varint.WriteByte(writer, IncarnationKind);
        Varint.Write(writer, (ulong)incarnation);
    }

    static int ReadInt(ref ReadOnlySpan<byte> source)
    {
        ulong value = Varint.Read(ref source);
        if (value > int.MaxValue) throw new InvalidDataException("Valor fuera de rango.");
        return (int)value;
    }

    static long ReadLong(ref ReadOnlySpan<byte> source)
    {
        ulong value = Varint.Read(ref source);
        if (value > long.MaxValue) throw new InvalidDataException("Valor fuera de rango.");
        return (long)value;
    }

    // CRC-32C estandar: semilla y xor final de 0xFFFFFFFF; el instruccion CRC32 procesa bytes en orden little-endian.
    internal static uint Crc32C(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        int i = 0;
        for (; i + 8 <= data.Length; i += 8) crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data[i..]));
        for (; i < data.Length; i++) crc = BitOperations.Crc32C(crc, data[i]);
        return ~crc;
    }
}

public sealed partial class FileRaftStateStore
{
    const uint MoveFileReplaceExisting = 0x1;
    const uint MoveFileWriteThrough = 0x8;

    // Windows: sin prefijo, las rutas de mas de 260 caracteres fallan; el margen de 240 deja sitio al temporal ".compact".
    static string LongPathSafe(string fullPath)
    {
        if (!OperatingSystem.IsWindows() || fullPath.Length <= 240 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)) return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    // Renombrado que sobrevive a un corte: en Windows MOVEFILE_WRITE_THROUGH; en Unix, fsync del directorio tras el rename.
    internal static void DurableMove(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            RetryShared(() =>
            {
                if (!MoveFileExW(source, destination, MoveFileReplaceExisting | MoveFileWriteThrough))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                return true;
            });
            return;
        }

        File.Move(source, destination, overwrite: true);
        SyncDirectory(Path.GetDirectoryName(destination)!);
    }

    // Windows: un antivirus, el indexador o una copia de seguridad abren un archivo recien escrito o cerrado unos milisegundos (uso compartido o
    // acceso denegado). Se reintenta hasta ~1 s; despues el error sale (un permiso de verdad o un archivo de otro proceso).
    // ponytail: espera fija y creciente con Thread.Sleep: solo al abrir el almacen y al rotar snapshots, nunca por llamada.
    internal static T RetryShared<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < 20 && OperatingSystem.IsWindows() && IsTransientShare(ex))
            {
                Thread.Sleep(Math.Min(10 * attempt, 100));
            }
        }
    }

    // ERROR_ACCESS_DENIED (5), ERROR_SHARING_VIOLATION (32), ERROR_LOCK_VIOLATION (33).
    static bool IsTransientShare(Exception ex) => (ex is Win32Exception w ? w.NativeErrorCode : ex is IOException or UnauthorizedAccessException ? ex.HResult & 0xFFFF : 0) is 5 or 32 or 33;

    internal static void SyncDirectory(string directory)
    {
        const int OReadOnly = 0;
        int fd = OpenDirectory(directory, OReadOnly);
        if (fd < 0) throw new IOException($"No se pudo abrir el directorio {directory} (errno {Marshal.GetLastPInvokeError()}).");
        try
        {
            if (FSync(fd) != 0) throw new IOException($"fsync del directorio {directory} fallo (errno {Marshal.GetLastPInvokeError()}).");
        }
        finally
        {
            Close(fd);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string existingFileName, string newFileName, uint flags);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenDirectory(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FSync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);
}
