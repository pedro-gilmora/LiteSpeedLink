using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// WAL del host para los logs Raft (Durability = LocalLog). Segmentos <c>wal-{n:D8}.log</c> de frames
/// <c>[len u32][crc payload u32][crc cabecera u32][payload]</c>; cada commit es un frame, asi que se aplica entero o no se aplica.
/// Registros por particion: Entries (sustituye desde un indice) y Snapshot (su contenido va en <c>snap-{unit}-{partition}-{indice}.bin</c>,
/// durable antes del registro). Un registro con Reset no depende de nada anterior de su particion: al reabrir se ignora lo que lo precede,
/// y un segmento se puede borrar cuando ninguna particion tiene su ultimo Reset en el o antes. Para liberar el segmento mas viejo se
/// reescribe cada particion anclada en el (copy-forward: Reset con su snapshot actual mas el sufijo vivo), de una en una mientras se llena
/// la cabeza (ver CompactSegments).
/// <para>
/// Un snapshot que el log contiene (compactacion, o uno instalado que coincide) no se escribe: el WAL ya tiene esos entries, asi que se
/// guarda de forma perezosa en el copy-forward (una vez por rotacion de segmento, no cada SnapshotEveryEntries): si es pequeno, dentro del
/// propio frame (InlineSnapshot, un solo fsync para todas las particiones); si no, en su fichero. Solo uno que sustituye el log
/// (instalacion de un seguidor atrasado) se escribe en la barrera, con fsync del fichero y del registro.
/// </para>
/// </summary>
internal sealed class RaftLogFiles : IDisposable
{
    const byte EntriesKind = 3;
    const byte SnapshotKind = 4;
    // Snapshot con su contenido en el propio registro (copy-forward de uno pequeno): sin fichero, cubierto por el CRC y el fsync del frame.
    const byte InlineSnapshotKind = 5;
    // Tope por snapshot para ir en el frame; y, por copy-forward, un cuarto del segmento para todos: el frame no llena el segmento que libera.
    // Fuera de el, cada snapshot paga fichero, fsync y renombrado con el commit parado (PG-3, 32 particiones activas con snapshots de 50 KB:
    // p99 del commit 2,2 -> 0,27 ms). Hasta AlwaysInlineMax va siempre en el frame; uno mayor solo si cambio desde su ultima copia en linea:
    // si sigue igual va una vez a su fichero y desde ahi solo se referencia (no se reescribe en cada vuelta de segmentos). Uno que ya tiene su
    // fichero (reabierto, instalado o sin hueco en el frame) tampoco vuelve al frame mientras no cambie.
    const int InlineSnapshotMax = 1024 * 1024;
    const int AlwaysInlineMax = 16 * 1024;
    const byte ResetFlag = 1;
    // El log en disco de la particion esta completo (todo lo que la replica confirmo esta aqui): solo entonces se entrega a una replica.
    const byte TrustedFlag = 2;
    const byte MarkerTrust = 1, MarkerResetUntrusted = 2, MarkerResetTrusted = 3;
    const int FrameHeader = 12;
    const int MaxRetainedPayload = 8 * 1024 * 1024;

    readonly string _dir;
    readonly long _segmentBytes;
    readonly int _maxSegments;
    int _segmentLimit;

    // Staging: el llamador tiene el cerrojo del almacen. Se intercambia con el lote al empezar el commit.
    List<Staged> _staged = new();
    List<Staged> _batch = new();
    List<RaftEntry> _stagedEntries = new();
    List<RaftEntry> _batchEntries = new();
    bool _stagedSync;
    bool _batchSync;

    // Solo desde el commit (el almacen lo serializa) y la apertura. Lo que hay en disco por particion, sin copiar datos.
    readonly Dictionary<(int Unit, int Partition), Part> _parts = new();
    readonly List<long> _segments = new();
    readonly List<Part> _anchored = new();
    readonly List<string> _obsolete = new();
    readonly List<((int Unit, int Partition) Key, Part Part)> _touched = new();
    volatile bool _syncPending;
    readonly List<RaftEntry> _slice = new();
    ArrayBufferWriter<byte> _payload = new();

    // Guardado por _fileLock: el segmento cabeza y lo escrito frente a lo sincronizado (el timer hace fsync fuera del cerrojo).
    // Dos handles del segmento cabeza: _head escribe y _headFlush solo hace fsync. Windows serializa la E/S de un handle sincrono, asi
    // que con uno solo cada escritura esperaba al fsync del intervalo (20-130 ms en un portatil, con el commit parado); y el segmento
    // nace con su tamano fijado (SetLength), porque una escritura que extiende el fichero tambien espera al fsync de los metadatos.
    readonly object _fileLock = new();
    SafeFileHandle _head;
    SafeFileHandle _headFlush;
    long _headLength;
    long _writeSeq;
    long _syncedSeq;
    bool _disposed;

    readonly Timer? _timer;
    long _fsyncs;
    // FlushTick en curso (1): el siguiente tic no se solapa.
    int _flushing;
    long _copyForwards;
    volatile Exception? _fault;

    sealed class Part
    {
        public RaftLog Log = new();
        public long Anchor;
        // Snapshot guardado en disco (-1 = ninguno) y su registro; el del log puede ser mas nuevo y aun no estar guardado.
        public long FileIndex = -1;
        // Ultimo snapshot que fue en un frame (-1 = ninguno).
        public long InlineIndex = -1;
        public long SnapshotLength;
        public uint SnapshotCrc;
        // Log completo: lo que la replica confirmo esta aqui (fresca, o aprendiz ya al dia). Si no, la replica vuelve como aprendiz.
        public bool Trusted;
        // Solo al abrir: hubo registros antes del primer Reset (muertos si luego aparece uno).
        public bool Anchored;
        public bool Skipped;
        // Solo al abrir: el snapshot vigente vino en un registro en linea (su contenido ya esta en el log espejo, no en un fichero).
        public bool Inline;
    }

    // Marker != 0: cambio de confianza (y, con Reset, log vaciado) sin entries.
    readonly record struct Staged(int Unit, int Partition, long From, int Offset, int Count, RaftSnapshot? Snapshot, byte Marker = 0);

    public RaftLogFiles(string directory, int flushMs, long segmentBytes, int maxSegments = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(flushMs);
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentBytes, 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegments, 2);
        _dir = directory;
        _segmentBytes = segmentBytes;
        _maxSegments = _segmentLimit = maxSegments;
        Directory.CreateDirectory(_dir);
        foreach (string temp in Directory.EnumerateFiles(_dir, "*.tmp")) File.Delete(temp);

        foreach (string file in Directory.EnumerateFiles(_dir, "wal-*.log"))
        {
            if (long.TryParse(Path.GetFileNameWithoutExtension(file)[4..], NumberStyles.None, CultureInfo.InvariantCulture, out long n)) _segments.Add(n);
        }

        _segments.Sort();
        for (int k = 0; k < _segments.Count; k++) Replay(_segments[k], last: k == _segments.Count - 1);
        Load();

        if (_segments.Count == 0)
        {
            _segments.Add(0);
            (_head, _headFlush) = CreateSegment(0);
        }
        else
        {
            // Replay ya recorto lo que siga al ultimo frame valido: la longitud es lo escrito.
            (_head, _headFlush) = OpenHead(SegmentPath(_segments[^1]), FileMode.Open);
            _headLength = RandomAccess.GetLength(_head);
            Preallocate();
        }

        if (flushMs > 0) _timer = new Timer(static s => ((RaftLogFiles)s!).FlushTick(), this, flushMs, flushMs);
    }

    public long Fsyncs => Interlocked.Read(ref _fsyncs);

    public long CopyForwards => Interlocked.Read(ref _copyForwards);

    public IReadOnlyCollection<(int Unit, int Partition)> Persisted { get; private set; } = [];

    public bool HasStaged => _staged.Count > 0;

    public Exception? Fault => _fault;

    /// <summary>
    /// Copia del log de la particion tal como quedara en disco: lo escrito mas lo staged pendiente. null si no hay nada o si no es de
    /// fiar (incompleto). El llamador tiene el gate de I/O del almacen (ningun lote a medias) y su cerrojo (staging quieto).
    /// </summary>
    public RaftLog? Copy(int unit, int partition)
    {
        var key = (unit, partition);
        bool any = _parts.TryGetValue(key, out var part);
        bool trusted = any && part!.Trusted;
        var log = new RaftLog();
        if (any) CopyInto(part!.Log, log);
        foreach (var record in _staged)
        {
            if (record.Unit != unit || record.Partition != partition) continue;
            if (record.Marker != 0)
            {
                if (record.Marker != MarkerTrust) log = new RaftLog();
                trusted = record.Marker != MarkerResetUntrusted;
            }
            else if (record.Snapshot is { } snapshot) log.Restore(snapshot);
            else log.ReplaceFrom(record.From, CollectionsMarshal.AsSpan(_stagedEntries).Slice(record.Offset, record.Count));
        }

        return trusted ? log : null;
    }

    void CopyInto(RaftLog source, RaftLog target)
    {
        if (source.Snapshot is { } snapshot) target.Restore(snapshot);
        _slice.Clear();
        source.Slice(source.FirstIndex, (int)(source.LastIndex - source.FirstIndex + 1), _slice);
        target.ReplaceFrom(source.FirstIndex, CollectionsMarshal.AsSpan(_slice));
    }

    public void StageEntries(int unit, int partition, long fromIndex, ReadOnlySpan<RaftEntry> entries, bool sync)
    {
        _staged.Add(new Staged(unit, partition, fromIndex, _stagedEntries.Count, entries.Length, null));
        _stagedEntries.AddRange(entries);
        _stagedSync |= sync;
    }

    // Sin fsync propio: solo el que sustituye el log se escribe en el commit, y ese fuerza el fsync alli.
    public void StageSnapshot(int unit, int partition, RaftSnapshot snapshot) =>
        _staged.Add(new Staged(unit, partition, 0, 0, 0, snapshot));

    // reset: vacia el log de la particion y fija trusted. Sin reset: el log en disco pasa a estar completo (trusted se ignora).
    public void StageLogState(int unit, int partition, bool reset, bool trusted) =>
        _staged.Add(new Staged(unit, partition, 0, 0, 0, null, reset ? trusted ? MarkerResetTrusted : MarkerResetUntrusted : MarkerTrust));

    // Pasa lo staged al lote del siguiente Commit; el llamador tiene el cerrojo del almacen.
    public void TakeStaged()
    {
        (_staged, _batch) = (_batch, _staged);
        (_stagedEntries, _batchEntries) = (_batchEntries, _stagedEntries);
        _batchSync = _stagedSync;
        _stagedSync = false;
    }

    // Tras cada fsync: (unidad, particion, indice, termino) durables de cada particion escrita en el lote sincronizado.
    public Action<int, int, long, long>? Synced { get; set; }

    // Un lote escrito cuyo fsync quedo para FinishSync (deferSync).
    public bool SyncPending => _syncPending;

    /// <summary>
    /// Escribe el lote (uno a la vez: el almacen lo llama con su gate de I/O). Si pide fsync y <paramref name="deferSync"/>, lo deja
    /// pendiente y devuelve true: <see cref="FinishSync"/> lo hace (el pump envia entre medias los Append de lider). Un fallo deja el WAL
    /// inutilizable (fail-stop).
    /// </summary>
    public bool Commit(bool deferSync = false)
    {
        if (_fault is { } fault) throw new InvalidOperationException("WAL de Raft inutilizable tras un fallo.", fault);
        FinishSync();
        if (_batch.Count == 0) return false;
        try
        {
            StartPayload();
            _anchored.Clear();
            bool sync = _batchSync;
            foreach (var record in _batch)
            {
                var key = (record.Unit, record.Partition);
                if (!_parts.TryGetValue(key, out var part)) _parts.Add(key, part = new Part());
                _touched.Add((key, part));

                if (record.Marker != 0)
                {
                    // Registro sin entries que lleva la nueva confianza; con reset vacia el log (y su snapshot en disco, tras el fsync).
                    bool drop = record.Marker != MarkerTrust;
                    part.Trusted = record.Marker != MarkerResetUntrusted;
                    if (drop && part.FileIndex >= 0)
                    {
                        _obsolete.Add(SnapshotPath(record.Unit, record.Partition, part.FileIndex));
                        part.FileIndex = -1;
                        sync = true;
                    }

                    long next = drop ? 1 : part.Log.LastIndex + 1;
                    bool anchor = drop || (next == 1 && part.Log.Snapshot is null);
                    if (anchor) Reanchor(part);
                    AppendEntries(part, anchor, key, next, default);
                }
                else if (record.Snapshot is { } snapshot)
                {
                    var log = part.Log;
                    // No mas nuevo que la base: Restore lo ignoraria (el diario no los reporta).
                    if (snapshot.LastIndex < log.FirstIndex) continue;

                    // El log lo contiene: los entries ya estan en el WAL; se guarda en el copy-forward.
                    if (snapshot.LastIndex <= log.LastIndex && log.Matches(snapshot.LastIndex, snapshot.LastTerm))
                    {
                        log.Restore(snapshot);
                        continue;
                    }

                    // Sustituye el log: durable antes del ack (barrera), y el fichero anterior se borra tras el fsync de este commit.
                    PersistSnapshot(part, key, snapshot);
                    Reanchor(part);
                    part.Log.Restore(snapshot);
                    AppendSnapshot(part, reset: true, key, snapshot.LastIndex, snapshot.LastTerm, part.SnapshotLength, part.SnapshotCrc);
                    sync = true;
                }
                else
                {
                    var entries = CollectionsMarshal.AsSpan(_batchEntries).Slice(record.Offset, record.Count);
                    bool reset = record.From == 1 && part.Log.Snapshot is null;
                    if (reset) Reanchor(part);
                    part.Log.ReplaceFrom(record.From, entries);
                    AppendEntries(part, reset, key, record.From, entries);
                }
            }

            if (_payload.WrittenCount > FrameHeader)
            {
                long segment = WriteFrame();
                foreach (var part in _anchored) part.Anchor = segment;
                if (_anchored.Count > 0) _anchorSeq = _writeSeq;
            }

            if (sync)
            {
                _syncPending = true;
                if (deferSync) return true;
                FinishSync();
                return false;
            }

            _touched.Clear();
            CompactSegments();
            return false;
        }
        catch (Exception ex)
        {
            _fault = ex;
            throw;
        }
        finally
        {
            _batch.Clear();
            _batchEntries.Clear();
            if (_payload.Capacity > MaxRetainedPayload) _payload = new ArrayBufferWriter<byte>();
        }
    }

    // Fsync pendiente: luego avisa a las particiones escritas, borra lo que los registros ya durables sustituyen y compacta segmentos.
    public void FinishSync()
    {
        if (!_syncPending) return;
        try
        {
            Sync();
            _syncPending = false;
            if (Synced is { } synced)
            {
                foreach (var ((unit, partition), part) in _touched) synced(unit, partition, part.Log.LastIndex, part.Log.LastTerm);
            }

            _touched.Clear();
            DeleteObsolete();
            CompactSegments();
        }
        catch (Exception ex)
        {
            _fault = ex;
            throw;
        }
    }

    void CompactSegments()
    {
        // ponytail: el tope de segmentos se adapta a lo vivo. Si liberar el mas viejo no baja la cuenta (lo vivo no cabe en el tope:
        // el copy-forward rueda a uno nuevo), se dobla en vez de reescribir en bucle; vuelve a bajar cuando sobra. Mejora: contar bytes vivos.
        while (_segments.Count > _segmentLimit && _segments[0] != _segments[^1])
        {
            int before = _segments.Count;
            FreeOldest();
            if (_segments.Count >= before)
            {
                _segmentLimit = 2 * _segments.Count;
                break;
            }
        }

        if (_segmentLimit > _maxSegments && _segments.Count * 4 <= _segmentLimit) _segmentLimit = Math.Max(_maxSegments, _segmentLimit / 2);

        // Copy-forward escalonado: con el tope justo lleno, el mas viejo se vacia de una particion por commit al ritmo al que se llena la
        // cabeza (todas movidas a media cabeza) y se borra en cuanto queda vacio. De golpe, el commit del host paraba la suma de todas: 16
        // particiones con snapshots de 330 KB, ~200 ms sin confirmar nada (el p99.9 de la carga de la prueba 4). Si la cabeza se llena
        // antes (pocos commits por segmento), el bucle de arriba mueve el resto de una vez, como antes.
        if (_segments.Count == _segmentLimit && _segments[0] != _segments[^1])
        {
            long oldest = _segments[0];
            int anchored = 0;
            foreach (var part in _parts.Values)
            {
                if (part.Anchor <= oldest) anchored++;
            }

            if (_pacedSegment != oldest) (_pacedSegment, _pacedTotal) = (oldest, anchored);
            if (anchored == 0) DropOldest(force: false);
            else if (_pacedTotal - anchored < 2.0 * _headLength / _segmentBytes * _pacedTotal + 1) FreeOldest(maxParts: 1);
        }
    }

    // Borra el mas viejo, que ya no ancla ninguna particion, cuando lo que lo sustituye (los registros que movieron sus anclas y los que dejaron
    // obsoletos sus ficheros de snapshot) es durable: casi siempre ya lo es por el fsync del intervalo o el del rodado, asi que el commit no
    // hace otro (antes el del rodado hacia dos: 125-172 ms en un disco lento). Si aun no lo es, sin force espera a un commit siguiente; con
    // force (el tope de segmentos ya pasado) hace el fsync.
    void DropOldest(bool force)
    {
        long synced;
        lock (_fileLock) synced = _syncedSeq;
        if (synced < Math.Max(_anchorSeq, _obsoleteSeq))
        {
            if (!force) return;
            Sync();
        }

        DeleteObsolete();
        File.Delete(SegmentPath(_segments[0]));
        _segments.RemoveAt(0);
    }

    // Frame mas reciente que movio el ancla de alguna particion (Reset) y el que dejo obsoleto algun fichero de snapshot en cola de borrado.
    long _anchorSeq, _obsoleteSeq;

    // Copy-forward escalonado: el segmento que se esta vaciando y las particiones ancladas en el cuando empezo.
    long _pacedSegment = -1;
    int _pacedTotal;

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_fileLock)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                // Cierre limpio: sin la cola preasignada (al reabrir no hay que recortarla).
                if (_fault is null)
                {
                    RandomAccess.SetLength(_head, _headLength);
                    RandomAccess.FlushToDisk(_headFlush);
                }
            }
            finally
            {
                _head.Dispose();
                _headFlush.Dispose();
            }
        }
    }

    void Reanchor(Part part)
    {
        part.Log = new RaftLog();
        _anchored.Add(part);
    }

    // Escribe el fichero (fsync y renombrado durable); el anterior queda para borrar tras el fsync del registro que lo sustituye. Un fichero
    // con el mismo nombre que estuviera en cola de borrado (la replica se recreo y el lider le reenvio el mismo snapshot) vuelve a estar en uso.
    void PersistSnapshot(Part part, (int Unit, int Partition) key, RaftSnapshot snapshot)
    {
        uint crc = WriteSnapshotFile(key.Unit, key.Partition, snapshot);
        _obsolete.Remove(SnapshotPath(key.Unit, key.Partition, snapshot.LastIndex));
        if (part.FileIndex >= 0 && part.FileIndex != snapshot.LastIndex) _obsolete.Add(SnapshotPath(key.Unit, key.Partition, part.FileIndex));
        part.FileIndex = snapshot.LastIndex;
        part.SnapshotLength = snapshot.Data.Length;
        part.SnapshotCrc = crc;
    }

    void DeleteObsolete()
    {
        foreach (string path in _obsolete) File.Delete(path);
        _obsolete.Clear();
    }

    // Copy-forward de las particiones ancladas en el segmento mas viejo (o antes), con fsync, y luego se borra. Aqui se guarda el snapshot
    // de una particion que solo lo tenia en memoria: en el frame si es pequeno (un fsync para todos), si no en su fichero (con el suyo).
    // maxParts: el copy-forward escalonado mueve una por commit y no borra (DropOldest lo borra cuando ya no queda ninguna anclada).
    void FreeOldest(int maxParts = int.MaxValue)
    {
        long oldest = _segments[0];
        long inlineBudget = _segmentBytes / 4;
        StartPayload();
        _anchored.Clear();
        foreach (var (key, part) in _parts)
        {
            if (part.Anchor > oldest) continue;
            if (_anchored.Count == maxParts) break;
            var log = part.Log;
            _slice.Clear();
            log.Slice(log.FirstIndex, (int)(log.LastIndex - log.FirstIndex + 1), _slice);
            if (log.Snapshot is { } snapshot)
            {
                int size = snapshot.Data.Length;
                if (size <= InlineSnapshotMax && size <= inlineBudget
                    && (size <= AlwaysInlineMax || (part.InlineIndex != snapshot.LastIndex && part.FileIndex != snapshot.LastIndex)))
                {
                    inlineBudget -= size;
                    AppendInlineSnapshot(part, key, snapshot);
                    // El fichero anterior deja de hacer falta cuando este frame es durable (DeleteObsolete va tras el Sync).
                    if (part.FileIndex >= 0) _obsolete.Add(SnapshotPath(key.Unit, key.Partition, part.FileIndex));
                    part.FileIndex = -1;
                    part.InlineIndex = snapshot.LastIndex;
                }
                else
                {
                    if (part.FileIndex != snapshot.LastIndex) PersistSnapshot(part, key, snapshot);
                    AppendSnapshot(part, reset: true, key, snapshot.LastIndex, snapshot.LastTerm, part.SnapshotLength, part.SnapshotCrc);
                }

                AppendEntries(part, reset: false, key, log.FirstIndex, CollectionsMarshal.AsSpan(_slice));
            }
            else
            {
                AppendEntries(part, reset: true, key, 1, CollectionsMarshal.AsSpan(_slice));
            }

            _anchored.Add(part);
        }

        if (_anchored.Count > 0)
        {
            long segment = WriteFrame();
            foreach (var part in _anchored) part.Anchor = segment;
            _anchorSeq = _writeSeq;
            Interlocked.Add(ref _copyForwards, _anchored.Count);
        }

        if (maxParts != int.MaxValue) return;

        DropOldest(force: true);
    }

    void StartPayload()
    {
        _payload.Clear();
        _payload.GetSpan(FrameHeader);
        _payload.Advance(FrameHeader);
    }

    // Devuelve el segmento donde quedo el frame. Rueda antes si no cabe (un frame mayor que un segmento va solo en el suyo).
    long WriteFrame()
    {
        var frame = MemoryMarshal.AsMemory(_payload.WrittenMemory).Span;
        var payload = frame[FrameHeader..];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame[4..], FileRaftStateStore.Crc32C(payload));
        BinaryPrimitives.WriteUInt32LittleEndian(frame[8..], FileRaftStateStore.Crc32C(frame[..8]));
        lock (_fileLock)
        {
            if (_headLength > 0 && _headLength + frame.Length > _segmentBytes) Roll();
            RandomAccess.Write(_head, frame, _headLength);
            _headLength += frame.Length;
            _writeSeq++;
            // Lo que esta en cola de borrado lo sustituye este frame o uno anterior (solo el escritor del WAL toca la cola).
            if (_obsolete.Count > 0) _obsoleteSeq = _writeSeq;
            return _segments[^1];
        }
    }

    // Con _fileLock: el segmento lleno queda sincronizado antes de abrir el siguiente, asi un tail roto solo puede estar en el ultimo; y
    // sin su cola preasignada (recortada y durable antes de crear el siguiente), asi que un segmento que no es el ultimo acaba en un frame.
    void Roll()
    {
        RandomAccess.SetLength(_head, _headLength);
        RandomAccess.FlushToDisk(_headFlush);
        Interlocked.Increment(ref _fsyncs);
        _syncedSeq = _writeSeq;

        _head.Dispose();
        _headFlush.Dispose();
        long next = _segments[^1] + 1;
        (_head, _headFlush) = CreateSegment(next);
        _segments.Add(next);
        _headLength = 0;
    }

    void Sync()
    {
        SafeFileHandle head;
        long mark;
        lock (_fileLock)
        {
            if (_writeSeq == _syncedSeq) return;
            head = _headFlush;
            mark = _writeSeq;
        }

        // Solo Commit rueda el segmento y Commit es quien llama: el handle sigue abierto.
        RandomAccess.FlushToDisk(head);
        Interlocked.Increment(ref _fsyncs);
        lock (_fileLock) _syncedSeq = Math.Max(_syncedSeq, mark);
    }

    void FlushTick()
    {
        // El temporizador no espera a la llamada anterior: un fsync mas lento que el intervalo solaparia el siguiente sobre el mismo fichero.
        if (Interlocked.Exchange(ref _flushing, 1) == 1) return;

        try
        {
            FlushHead();
        }
        finally
        {
            Volatile.Write(ref _flushing, 0);
        }
    }

    void FlushHead()
    {
        SafeFileHandle head;
        long mark;
        lock (_fileLock)
        {
            if (_disposed || _fault is not null || _writeSeq == _syncedSeq) return;
            head = _headFlush;
            mark = _writeSeq;
        }

        try
        {
            RandomAccess.FlushToDisk(head);
        }
        catch (ObjectDisposedException)
        {
            // Rodado o cerrado entre medias: ambos sincronizan antes de cerrar.
            return;
        }
        catch (Exception ex)
        {
            _fault = ex;
            return;
        }

        Interlocked.Increment(ref _fsyncs);
        lock (_fileLock) _syncedSeq = Math.Max(_syncedSeq, mark);
    }

    (SafeFileHandle Write, SafeFileHandle Flush) CreateSegment(long n)
    {
        var handles = OpenHead(SegmentPath(n), FileMode.CreateNew);
        if (!OperatingSystem.IsWindows()) FileRaftStateStore.SyncDirectory(_dir);
        RandomAccess.SetLength(handles.Write, _segmentBytes);
        return handles;
    }

    // Uno escribe y el otro solo hace fsync (FlushFileBuffers vacia el fichero, no un handle): asi el fsync no retiene las escrituras.
    static (SafeFileHandle Write, SafeFileHandle Flush) OpenHead(string path, FileMode mode)
    {
        var write = File.OpenHandle(path, mode, FileAccess.Write, FileShare.ReadWrite);
        try
        {
            return (write, File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
        }
        catch
        {
            write.Dispose();
            throw;
        }
    }

    // Cabeza reabierta: vuelve a tener su tamano fijado (lo escrito no cambia: _headLength).
    void Preallocate()
    {
        if (_headLength < _segmentBytes) RandomAccess.SetLength(_head, _segmentBytes);
    }

    uint WriteSnapshotFile(int unit, int partition, RaftSnapshot snapshot)
    {
        string path = SnapshotPath(unit, partition, snapshot.LastIndex);
        string temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0))
        {
            file.Write(snapshot.Data.Span);
            file.Flush(true);
        }

        FileRaftStateStore.DurableMove(temp, path);
        return FileRaftStateStore.Crc32C(snapshot.Data.Span);
    }

    void AppendEntries(Part part, bool reset, (int Unit, int Partition) key, long from, ReadOnlySpan<RaftEntry> entries)
    {
        AppendHead(EntriesKind, reset, part.Trusted, key);
        Varint.Write(_payload, (ulong)from);
        Varint.Write(_payload, (ulong)entries.Length);
        foreach (var entry in entries)
        {
            Varint.Write(_payload, (ulong)entry.Term);
            Varint.WriteByte(_payload, (byte)entry.Kind);
            Varint.Write(_payload, (ulong)entry.Data.Length);
            _payload.Write(entry.Data.Span);
        }
    }

    void AppendSnapshot(Part part, bool reset, (int Unit, int Partition) key, long index, long term, long length, uint crc)
    {
        AppendHead(SnapshotKind, reset, part.Trusted, key);
        Varint.Write(_payload, (ulong)index);
        Varint.Write(_payload, (ulong)term);
        Varint.Write(_payload, (ulong)length);
        Varint.Write(_payload, crc);
    }

    // Siempre con Reset: solo lo escribe el copy-forward, que reancla la particion.
    void AppendInlineSnapshot(Part part, (int Unit, int Partition) key, RaftSnapshot snapshot)
    {
        AppendHead(InlineSnapshotKind, reset: true, part.Trusted, key);
        Varint.Write(_payload, (ulong)snapshot.LastIndex);
        Varint.Write(_payload, (ulong)snapshot.LastTerm);
        Varint.Write(_payload, (ulong)snapshot.Data.Length);
        _payload.Write(snapshot.Data.Span);
    }

    // Cada registro lleva la confianza actual de su particion: al reabrir manda la del ultimo aplicado (sobrevive al copy-forward).
    void AppendHead(byte kind, bool reset, bool trusted, (int Unit, int Partition) key)
    {
        Varint.WriteByte(_payload, kind);
        Varint.WriteByte(_payload, (byte)((reset ? ResetFlag : 0) | (trusted ? TrustedFlag : 0)));
        Varint.Write(_payload, (ulong)key.Unit);
        Varint.Write(_payload, (ulong)key.Partition);
    }

    // Frames hasta el primero malo. Malo con otro valido detras, o fuera del ultimo segmento: corrupcion (un corte no la produce,
    // y cada segmento se sincroniza antes de abrir el siguiente). Si no, tail roto o la cola preasignada (ceros): se trunca.
    void Replay(long segment, bool last)
    {
        string path = SegmentPath(segment);
        byte[] bytes = File.ReadAllBytes(path);
        ReadOnlySpan<byte> source = bytes;
        while (!source.IsEmpty)
        {
            if (!TryReadFrame(ref source, out var payload))
            {
                // Una cola de ceros no puede contener un frame (su cabecera tendria longitud 0): sin recorrerla byte a byte.
                if (!last || (source.IndexOfAnyExcept((byte)0) >= 0 && HasFrameAfter(source))) throw new InvalidDataException($"Corrupcion en mitad del WAL de Raft ({Path.GetFileName(path)}).");
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write);
                RandomAccess.SetLength(handle, bytes.Length - source.Length);
                RandomAccess.FlushToDisk(handle);
                return;
            }

            ApplyFrame(payload, segment);
        }
    }

    void ApplyFrame(ReadOnlySpan<byte> payload, long segment)
    {
        while (!payload.IsEmpty)
        {
            byte kind = Varint.ReadByte(ref payload);
            byte flags = Varint.ReadByte(ref payload);
            bool reset = (flags & ResetFlag) != 0;
            var key = (ReadInt(ref payload), ReadInt(ref payload));
            if (!_parts.TryGetValue(key, out var part)) _parts.Add(key, part = new Part());
            if (reset)
            {
                part.Log = new RaftLog();
                part.Anchor = segment;
                part.Anchored = true;
            }

            if (part.Anchored)
            {
                part.Trusted = (flags & TrustedFlag) != 0;
            }

            switch (kind)
            {
                case EntriesKind:
                    long from = ReadLong(ref payload);
                    int count = ReadInt(ref payload);
                    _slice.Clear();
                    for (int k = 0; k < count; k++)
                    {
                        long term = ReadLong(ref payload);
                        byte entryKind = Varint.ReadByte(ref payload);
                        if (entryKind > (byte)RaftEntryKind.Config) throw new InvalidDataException("Tipo de entry desconocido en el WAL.");
                        int length = ReadInt(ref payload);
                        if (length > payload.Length) throw new InvalidDataException("Entry del WAL truncado.");
                        _slice.Add(new RaftEntry(term, 0, (RaftEntryKind)entryKind, payload[..length].ToArray()));
                        payload = payload[length..];
                    }

                    if (!part.Anchored)
                    {
                        part.Skipped = true;
                        break;
                    }

                    part.Log.ReplaceFrom(from, CollectionsMarshal.AsSpan(_slice));
                    break;
                case SnapshotKind:
                    long index = ReadLong(ref payload);
                    long snapshotTerm = ReadLong(ref payload);
                    long snapshotLength = ReadLong(ref payload);
                    ulong crc = Varint.Read(ref payload);
                    if (crc > uint.MaxValue) throw new InvalidDataException("Valor fuera de rango.");
                    if (!part.Anchored)
                    {
                        part.Skipped = true;
                        break;
                    }

                    part.Log.Restore(new RaftSnapshot(index, snapshotTerm, default));
                    if (part.Log.Snapshot!.LastIndex == index)
                    {
                        part.SnapshotLength = snapshotLength;
                        part.SnapshotCrc = (uint)crc;
                        part.Inline = false;
                    }

                    break;
                case InlineSnapshotKind:
                    long inlineIndex = ReadLong(ref payload);
                    long inlineTerm = ReadLong(ref payload);
                    int inlineLength = ReadInt(ref payload);
                    if (inlineLength > payload.Length) throw new InvalidDataException("Snapshot del WAL truncado.");
                    byte[] inlineData = payload[..inlineLength].ToArray();
                    payload = payload[inlineLength..];
                    if (!part.Anchored)
                    {
                        part.Skipped = true;
                        break;
                    }

                    part.Log.Restore(new RaftSnapshot(inlineIndex, inlineTerm, inlineData));
                    if (part.Log.Snapshot!.LastIndex == inlineIndex) part.Inline = true;
                    break;
                default:
                    throw new InvalidDataException("Tipo de registro desconocido en el WAL.");
            }
        }
    }

    // Logs para las replicas, con el contenido de cada snapshot vigente; borra los ficheros de snapshot que nadie referencia.
    void Load()
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, part) in _parts)
        {
            // Registros vivos cuyo Reset estaba en un segmento ya borrado: falta historia, no se adivina.
            if (!part.Anchored) throw new InvalidDataException($"El WAL de Raft no tiene el inicio de la particion {key.Unit}/{key.Partition}.");
            part.Skipped = false;

            var mirror = part.Log;
            var log = new RaftLog();
            if (mirror.Snapshot is { } inline && part.Inline)
            {
                log.Restore(inline);
                part.FileIndex = -1;
                part.InlineIndex = inline.LastIndex;
            }
            else if (mirror.Snapshot is { } placeholder)
            {
                string path = SnapshotPath(key.Unit, key.Partition, placeholder.LastIndex);
                if (!File.Exists(path)) throw new InvalidDataException($"Falta el snapshot {Path.GetFileName(path)} del WAL de Raft.");
                byte[] data = File.ReadAllBytes(path);
                if (data.Length != part.SnapshotLength || FileRaftStateStore.Crc32C(data) != part.SnapshotCrc)
                    throw new InvalidDataException($"El snapshot {Path.GetFileName(path)} no coincide con su registro.");
                log.Restore(new RaftSnapshot(placeholder.LastIndex, placeholder.LastTerm, data));
                part.FileIndex = placeholder.LastIndex;
                keep.Add(path);
            }

            _slice.Clear();
            mirror.Slice(mirror.FirstIndex, (int)(mirror.LastIndex - mirror.FirstIndex + 1), _slice);
            log.ReplaceFrom(mirror.FirstIndex, CollectionsMarshal.AsSpan(_slice));
            // Desde aqui el espejo lleva el contenido real del snapshot (Copy lo entrega).
            part.Log = log;
        }

        foreach (string file in Directory.EnumerateFiles(_dir, "snap-*.bin"))
        {
            if (!keep.Contains(file)) File.Delete(file);
        }

        Persisted = [.. _parts.Keys];
    }

    static bool TryReadFrame(ref ReadOnlySpan<byte> source, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (source.Length < FrameHeader) return false;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(source);
        if (length == 0 || BinaryPrimitives.ReadUInt32LittleEndian(source[8..]) != FileRaftStateStore.Crc32C(source[..8])) return false;
        if (length > (uint)(source.Length - FrameHeader)) return false;
        payload = source.Slice(FrameHeader, (int)length);
        if (FileRaftStateStore.Crc32C(payload) != BinaryPrimitives.ReadUInt32LittleEndian(source[4..])) return false;
        source = source[(FrameHeader + (int)length)..];
        return true;
    }

    // Lineal: la cabecera lleva su propio CRC, asi que casi ningun offset llega a calcular el CRC del payload.
    static bool HasFrameAfter(ReadOnlySpan<byte> failed)
    {
        for (int i = 1; i < failed.Length; i++)
        {
            ReadOnlySpan<byte> candidate = failed[i..];
            if (TryReadFrame(ref candidate, out _)) return true;
        }

        return false;
    }

    string SegmentPath(long n) => Path.Combine(_dir, $"wal-{n:D8}.log");

    string SnapshotPath(int unit, int partition, long index) => Path.Combine(_dir, $"snap-{unit}-{partition}-{index}.bin");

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
}
