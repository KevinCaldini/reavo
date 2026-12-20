using System.Buffers.Binary;
using System.Diagnostics;

namespace RecuperadorDisco;

/// <summary>
/// Lê um atributo não residente como um fluxo contínuo, atravessando os data runs (fragmentos).
/// Trechos esparsos e lacunas voltam como zeros. Nunca carrega o atributo inteiro na memória.
/// </summary>
public sealed class NtfsRunStream
{
    private readonly Win32VolumeReader _reader;
    private readonly NtfsBootSector _boot;
    private readonly List<NtfsDataRun> _runs;

    public long Length { get; }

    public NtfsRunStream(Win32VolumeReader reader, NtfsBootSector boot, IEnumerable<NtfsDataRun> runs, long length)
    {
        _reader = reader;
        _boot = boot;
        _runs = runs.OrderBy(r => r.Vcn).ToList();
        Length = length;
    }

    /// <summary>Lê <paramref name="count"/> bytes a partir de <paramref name="offset"/> (posição no atributo).</summary>
    public byte[] Read(long offset, int count)
    {
        if (offset >= Length || count <= 0) return Array.Empty<byte>();
        count = (int)Math.Min(count, Length - offset);
        var buffer = new byte[count];
        long cs = _boot.ClusterSizeBytes;
        int done = 0;

        while (done < count)
        {
            long pos = offset + done;
            long vcn = pos / cs;
            NtfsDataRun? run = null;
            foreach (NtfsDataRun r in _runs)
                if (vcn >= r.Vcn && vcn < r.Vcn + r.Length) { run = r; break; }

            if (run is not { } found)
            {
                // Lacuna na lista de runs: avança até o próximo trecho conhecido (fica zerado).
                long nextVcn = _runs.Where(r => r.Vcn > vcn).Select(r => r.Vcn).DefaultIfEmpty(long.MaxValue).Min();
                long gapEnd = nextVcn == long.MaxValue ? offset + count : Math.Min(offset + count, nextVcn * cs);
                done += (int)Math.Max(1, gapEnd - pos);
                continue;
            }

            long runEnd = (found.Vcn + found.Length) * cs;
            int take = (int)Math.Min(count - done, runEnd - pos);
            if (!found.Sparse)
            {
                long disk = (found.Lcn + (vcn - found.Vcn)) * cs + pos % cs;
                byte[] part = _reader.ReadBytes(disk, take);
                Buffer.BlockCopy(part, 0, buffer, done, part.Length);
                if (part.Length < take) throw new IOException("a leitura terminou antes do fim do trecho (fim do volume).");
            }
            done += take;
        }
        return buffer;
    }
}

/// <summary>Mapa de clusters em uso ($Bitmap), lido sob demanda em blocos de 512 KB.</summary>
public sealed class NtfsBitmap
{
    private const int ChunkBytes = 512 * 1024;
    private const int MaxChunks = 64;

    private readonly NtfsRunStream _stream;
    private readonly long _totalClusters;
    private readonly Dictionary<long, byte[]> _cache = new();
    private readonly Queue<long> _order = new();

    public NtfsBitmap(NtfsRunStream stream, long totalClusters)
    {
        _stream = stream;
        _totalClusters = totalClusters;
    }

    public bool IsAllocated(long lcn)
    {
        if (lcn < 0 || lcn >= _totalClusters) return true;
        long byteIndex = lcn >> 3;
        long chunk = byteIndex / ChunkBytes;
        if (!_cache.TryGetValue(chunk, out byte[]? data))
        {
            data = _stream.Read(chunk * ChunkBytes, ChunkBytes);
            _cache[chunk] = data;
            _order.Enqueue(chunk);
            if (_order.Count > MaxChunks) _cache.Remove(_order.Dequeue());
        }
        int i = (int)(byteIndex - chunk * ChunkBytes);
        if (i >= data.Length) return true;
        return (data[i] & (1 << (int)(lcn & 7))) != 0;
    }

    public bool IsFree(long lcn) => !IsAllocated(lcn);

    public long CountAllocated(long lcn, long length)
    {
        long busy = 0;
        for (long c = lcn; c < lcn + length; c++)
            if (IsAllocated(c)) busy++;
        return busy;
    }
}

public sealed class NtfsScanProgress
{
    public long RecordsRead { get; init; }
    public long TotalRecords { get; init; }
    public int DeletedFiles { get; init; }
    public double MegabytesPerSecond { get; init; }
}

/// <summary>Resultado da leitura da MFT.</summary>
public sealed class NtfsScanResult
{
    public long MftSizeBytes { get; set; }
    public long TotalRecords { get; set; }
    public long RecordsRead { get; set; }
    public int MftFragments { get; set; }
    public bool MftRunListFromRecord0 { get; set; }
    public long InUseFiles { get; set; }
    public long InUseDirectories { get; set; }
    public long BadRecords { get; set; }
    public int DeletedDirectories { get; set; }
    public bool Cancelled { get; set; }
    public string? StopReason { get; set; }
    public TimeSpan Elapsed { get; set; }
    public List<NtfsDeletedFile> DeletedFiles { get; } = new();
    public List<string> Warnings { get; } = new();
    public NtfsBitmap? Bitmap { get; set; }
}

/// <summary>
/// Lê a MFT inteira em blocos grandes (4 MB) e lista os arquivos apagados com o caminho completo.
/// A lista de trechos da própria $MFT vem do $DATA do registro 0 (a MFT pode estar fragmentada).
/// </summary>
public sealed class NtfsScanner
{
    private const int ChunkBytes = 4 * 1024 * 1024;
    private const ulong RootRecord = 5;
    private const ulong BitmapRecord = 6;
    private const ulong FirstUserRecord = 24; // 0..15 são metadados do sistema e 16..23 são reservados
    private const int ProgressIntervalMs = 150;

    private readonly Win32VolumeReader _reader;
    private readonly NtfsBootSector _boot;

    private sealed record DirInfo(string Name, ulong Parent, ushort ParentSeq, ushort Sequence, bool InUse);

    private sealed record ExtensionData(long StartVcn, NtfsDataAttribute Data, ushort BaseSequence);

    public NtfsScanner(Win32VolumeReader reader, NtfsBootSector boot)
    {
        _reader = reader;
        _boot = boot;
    }

    /// <summary>Lê e valida um registro solto direto do disco (para o registro 0 e o $ATTRIBUTE_LIST da $MFT).</summary>
    private NtfsRecord? ReadRecordAt(long byteOffset, ulong number)
    {
        byte[] raw = _reader.ReadBytes(byteOffset, _boot.MftRecordSize);
        if (raw.Length < _boot.MftRecordSize || !NtfsRecord.ApplyFixup(raw)) return null;
        return NtfsRecord.Parse(raw, number, _boot);
    }

    /// <summary>Monta a lista completa de trechos da $MFT a partir do registro 0 (e das extensões dele).</summary>
    public (List<NtfsDataRun> Runs, long Size, bool FromRecord0, string? Warning) ResolveMftRuns()
    {
        long cs = _boot.ClusterSizeBytes;
        NtfsRecord? rec0 = null;
        try { rec0 = ReadRecordAt(_boot.MftStartByte, 0); }
        catch (IOException) { }

        if (rec0?.Data is { Resident: false, Runs: { Count: > 0 } runs } data && data.DataSize > 0)
        {
            var all = new List<NtfsDataRun>(runs);
            string? warning = null;

            // MFT muito fragmentada: o resto da lista de runs fica em registros de extensão.
            if (rec0.DataExtensionRecords.Count > 0)
            {
                var partial = new NtfsRunStream(_reader, _boot, all, data.DataSize);
                foreach (ulong ext in rec0.DataExtensionRecords)
                {
                    try
                    {
                        long offset = (long)ext * _boot.MftRecordSize;
                        byte[] raw = partial.Read(offset, _boot.MftRecordSize);
                        if (raw.Length < _boot.MftRecordSize || !NtfsRecord.ApplyFixup(raw)) continue;
                        if (NtfsRecord.Parse(raw, ext, _boot)?.Data is { Resident: false, Runs: { } extRuns })
                            all.AddRange(extRuns.Where(r => all.All(x => x.Vcn != r.Vcn)));
                    }
                    catch (IOException) { }
                }
            }

            long coveredClusters = all.Sum(r => r.Length);
            if (coveredClusters * cs < data.DataSize)
                warning = "A lista de trechos da $MFT parece incompleta; os registros finais podem não ser lidos.";
            return (all, data.DataSize, true, warning);
        }

        // Registro 0 ilegível: assume a MFT contígua a partir do LCN do setor de boot (até 12,5% do volume).
        long fallbackClusters = Math.Max(1, Math.Min(_boot.TotalClusters / 8, _boot.TotalClusters - _boot.MftClusterLcn));
        return (new List<NtfsDataRun> { new(0, _boot.MftClusterLcn, fallbackClusters, false) },
                fallbackClusters * cs, false,
                "O registro 0 da MFT ($MFT) não pôde ser lido; a MFT foi tratada como contígua a partir do setor de boot.");
    }

    public NtfsScanResult Scan(CancellationToken cancellation, Action<NtfsScanProgress>? progress)
    {
        var result = new NtfsScanResult();
        var clock = Stopwatch.StartNew();
        long lastReport = -ProgressIntervalMs;

        var (runs, size, fromRecord0, warning) = ResolveMftRuns();
        if (warning is not null) result.Warnings.Add(warning);
        result.MftSizeBytes = size;
        result.MftFragments = runs.Count(r => !r.Sparse);
        result.MftRunListFromRecord0 = fromRecord0;

        int recSize = _boot.MftRecordSize;
        long totalRecords = size / recSize;
        result.TotalRecords = totalRecords;
        var mft = new NtfsRunStream(_reader, _boot, runs, size);

        var dirs = new Dictionary<ulong, DirInfo>();
        var extensions = new Dictionary<ulong, List<ExtensionData>>();
        var deleted = new List<(NtfsRecord Rec, NtfsFileName Name)>();
        NtfsRecord? bitmapRecord = null;
        int consecutiveEmpty = 0;

        void Report(bool force)
        {
            if (progress is null) return;
            long now = clock.ElapsedMilliseconds;
            if (!force && now - lastReport < ProgressIntervalMs) return;
            lastReport = now;
            progress(new NtfsScanProgress
            {
                RecordsRead = result.RecordsRead,
                TotalRecords = totalRecords,
                DeletedFiles = deleted.Count,
                MegabytesPerSecond = result.RecordsRead * (double)recSize / 1048576.0 / Math.Max(0.001, clock.Elapsed.TotalSeconds)
            });
        }

        int recordsPerChunk = Math.Max(1, ChunkBytes / recSize);
        try
        {
            for (long first = 0; first < totalRecords; first += recordsPerChunk)
            {
                if (cancellation.IsCancellationRequested) { result.Cancelled = true; break; }

                int count = (int)Math.Min(recordsPerChunk, totalRecords - first);
                byte[] chunk;
                try
                {
                    chunk = mft.Read(first * recSize, count * recSize);
                }
                catch (VolumeAccessException ex) when (ex.Win32Error is Win32ErrorText.ERROR_NOT_READY
                    or Win32ErrorText.ERROR_DEVICE_NOT_CONNECTED or Win32ErrorText.ERROR_NO_MEDIA_IN_DRIVE)
                {
                    result.StopReason = ex.Message;
                    break;
                }
                catch (IOException)
                {
                    chunk = ReadChunkRecordByRecord(mft, first, count, result);
                }

                for (int i = 0; i < count; i++)
                {
                    ulong number = (ulong)(first + i);
                    Span<byte> raw = chunk.AsSpan(i * recSize, recSize);
                    result.RecordsRead++;

                    if (BinaryPrimitives.ReadUInt32LittleEndian(raw) != NtfsRecord.FileSignature)
                    {
                        // MFT no modo contíguo de emergência: para após muitos registros vazios seguidos.
                        if (!fromRecord0 && ++consecutiveEmpty > 65536) { first = totalRecords; break; }
                        continue;
                    }
                    consecutiveEmpty = 0;

                    if (!NtfsRecord.ApplyFixup(raw)) { result.BadRecords++; continue; }
                    NtfsRecord? rec = NtfsRecord.Parse(raw, number, _boot);
                    if (rec is null) { result.BadRecords++; continue; }
                    Collect(rec, result, dirs, extensions, deleted, ref bitmapRecord);
                }
                Report(false);
            }
        }
        catch (IOException ex)
        {
            result.StopReason = ex.Message;
        }

        result.Bitmap = OpenBitmap(bitmapRecord, result);
        BuildDeletedFiles(result, dirs, extensions, deleted);
        result.Elapsed = clock.Elapsed;
        Report(true);
        return result;
    }

    /// <summary>Bloco com setor ruim: lê registro a registro e deixa zerados os ilegíveis.</summary>
    private byte[] ReadChunkRecordByRecord(NtfsRunStream mft, long first, int count, NtfsScanResult result)
    {
        int recSize = _boot.MftRecordSize;
        var chunk = new byte[count * recSize];
        for (int i = 0; i < count; i++)
        {
            try
            {
                byte[] one = mft.Read((first + i) * recSize, recSize);
                Buffer.BlockCopy(one, 0, chunk, i * recSize, one.Length);
            }
            catch (IOException)
            {
                result.BadRecords++;
            }
        }
        return chunk;
    }

    private static void Collect(NtfsRecord rec, NtfsScanResult result, Dictionary<ulong, DirInfo> dirs,
        Dictionary<ulong, List<ExtensionData>> extensions, List<(NtfsRecord, NtfsFileName)> deleted, ref NtfsRecord? bitmapRecord)
    {
        if (rec.RecordNumber == BitmapRecord) bitmapRecord = rec;

        // Registro de extensão: guarda o $DATA para juntar com o registro base depois.
        if (rec.BaseRecord != 0)
        {
            if (rec.Data is { Resident: false } extData)
            {
                if (!extensions.TryGetValue(rec.BaseRecord, out var list))
                    extensions[rec.BaseRecord] = list = new List<ExtensionData>();
                list.Add(new ExtensionData(extData.StartVcn, extData, 0));
            }
            return;
        }

        NtfsFileName? name = rec.BestName;
        if (rec.IsDirectory)
        {
            if (name is not null)
                dirs[rec.RecordNumber] = new DirInfo(name.Name, name.ParentRecord, name.ParentSequence, rec.Sequence, rec.InUse);
            if (rec.InUse) result.InUseDirectories++;
            else if (rec.RecordNumber >= FirstUserRecord) result.DeletedDirectories++;
            return;
        }

        if (rec.InUse)
        {
            result.InUseFiles++;
            return;
        }

        // Metadados do sistema ($AttrDef, $Bitmap...) e registros sem $FILE_NAME ficam de fora.
        if (rec.RecordNumber < FirstUserRecord || name is null) return;
        deleted.Add((rec, name));
    }

    private NtfsBitmap? OpenBitmap(NtfsRecord? bitmapRecord, NtfsScanResult result)
    {
        if (bitmapRecord?.Data is { Resident: false, Runs: { Count: > 0 } runs } data)
            return new NtfsBitmap(new NtfsRunStream(_reader, _boot, runs, data.DataSize), _boot.TotalClusters);
        result.Warnings.Add("O mapa de clusters ($Bitmap) não pôde ser lido; não dá para saber quais trechos já foram reutilizados.");
        return null;
    }

    private void BuildDeletedFiles(NtfsScanResult result, Dictionary<ulong, DirInfo> dirs,
        Dictionary<ulong, List<ExtensionData>> extensions, List<(NtfsRecord Rec, NtfsFileName Name)> deleted)
    {
        var pathCache = new Dictionary<ulong, (string Path, bool Deleted, bool Unknown)>();
        // Chave do cache: registro da pasta-mãe + sequência esperada.
        long cs = _boot.ClusterSizeBytes;

        foreach (var (rec, name) in deleted)
        {
            var (folder, parentDeleted, parentUnknown) = ResolvePath(name.ParentRecord, name.ParentSequence, dirs, pathCache);
            var file = new NtfsDeletedFile
            {
                RecordNumber = rec.RecordNumber,
                Sequence = rec.Sequence,
                Name = name.Name,
                FolderPath = folder,
                ParentDeleted = parentDeleted,
                ParentUnknown = parentUnknown,
                ParentRecord = name.ParentRecord,
                ParentSequence = name.ParentSequence,
                Created = rec.Created,
                Modified = rec.Modified ?? name.Modified,
                FileAttributes = rec.FileAttributes
            };

            NtfsDataAttribute? data = rec.Data;
            var runs = new List<NtfsDataRun>();
            bool invalid = false;

            if (data is { Resident: true })
            {
                file.ResidentData = data.ResidentData;
                file.FileSize = data.DataSize;
                file.InitializedSize = data.DataSize;
            }
            else
            {
                if (data is { Resident: false })
                {
                    invalid |= data.RunsInvalid;
                    if (data.Runs is not null) runs.AddRange(data.Runs);
                }
                if (extensions.TryGetValue(rec.RecordNumber, out var ext))
                {
                    foreach (ExtensionData e in ext.OrderBy(x => x.StartVcn))
                    {
                        invalid |= e.Data.RunsInvalid;
                        if (e.Data.Runs is null) continue;
                        foreach (NtfsDataRun r in e.Data.Runs)
                            if (runs.All(x => x.Vcn != r.Vcn)) runs.Add(r);
                    }
                    data ??= ext.OrderBy(x => x.StartVcn).First().Data;
                }

                runs.Sort((a, b) => a.Vcn.CompareTo(b.Vcn));
                file.Runs = runs;
                // O tamanho real vem do $DATA com VCN inicial 0; se faltar, usa o do $FILE_NAME.
                long dataSize = data is { StartVcn: 0, DataSize: > 0 } ? data.DataSize : name.RealSize;
                file.FileSize = Math.Max(0, dataSize);
                file.InitializedSize = data is { StartVcn: 0 } ? Math.Min(data.InitializedSize, file.FileSize) : file.FileSize;
                file.Compressed = data?.Compressed ?? false;
                file.Encrypted = data?.Encrypted ?? (rec.FileAttributes & 0x4000) != 0;

                long needed = (file.FileSize + cs - 1) / cs;
                long covered = runs.Sum(r => r.Length);
                file.RunsIncomplete = needed > 0 && covered < needed;
            }

            Classify(file, invalid, result.Bitmap);
            result.DeletedFiles.Add(file);
        }

        result.DeletedFiles.Sort((a, b) =>
        {
            int c = string.Compare(a.FolderPath, b.FolderPath, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static void Classify(NtfsDeletedFile f, bool runsInvalid, NtfsBitmap? bitmap)
    {
        if (f.FileSize == 0) { f.Status = NtfsRecoveryStatus.Empty; return; }
        if (f.ResidentData is not null) { f.Status = NtfsRecoveryStatus.Resident; return; }
        if (f.Encrypted) { f.Status = NtfsRecoveryStatus.Encrypted; return; }
        if (runsInvalid || f.FragmentCount == 0) { f.Status = NtfsRecoveryStatus.NoRuns; return; }
        if (f.Compressed) { f.Status = NtfsRecoveryStatus.Compressed; return; }

        if (bitmap is not null)
        {
            try
            {
                f.BusyClusters = f.Runs.Where(r => !r.Sparse).Sum(r => bitmap.CountAllocated(r.Lcn, r.Length));
            }
            catch (IOException)
            {
                f.BusyClusters = 0;
            }
        }
        f.Status = f.BusyClusters > 0 ? NtfsRecoveryStatus.PossibleOverwrite
                 : f.FragmentCount == 1 ? NtfsRecoveryStatus.Contiguous
                 : NtfsRecoveryStatus.Fragmented;
    }

    /// <summary>
    /// Sobe pela cadeia de pastas-mãe usando o cache de nomes. A sequência da referência precisa bater com
    /// a do registro da pasta (ou ser uma a menos, quando a pasta também foi apagada); se não bater, o
    /// registro foi reaproveitado por outra pasta e o caminho vira "\(pasta desconhecida #N)".
    /// </summary>
    private static (string Path, bool Deleted, bool Unknown) ResolvePath(ulong parent, ushort parentSeq,
        Dictionary<ulong, DirInfo> dirs, Dictionary<ulong, (string, bool, bool)> cache)
    {
        ulong key = ((ulong)parentSeq << 48) | parent;
        if (cache.TryGetValue(key, out var cached)) return cached;

        var parts = new List<string>();
        bool deletedAncestor = false, unknown = false;
        ulong current = parent;
        ushort expectedSeq = parentSeq;
        var seen = new HashSet<ulong>();

        for (int depth = 0; depth < 256; depth++)
        {
            if (current == RootRecord) break;
            if (!seen.Add(current) || !dirs.TryGetValue(current, out DirInfo? dir) || !SequenceMatches(dir, expectedSeq))
            {
                parts.Add($"(pasta desconhecida #{current})");
                unknown = true;
                break;
            }
            if (!dir.InUse) deletedAncestor = true;
            parts.Add(dir.Name);
            current = dir.Parent;
            expectedSeq = dir.ParentSeq;
        }

        parts.Reverse();
        string path = parts.Count == 0 ? "\\" : "\\" + string.Join("\\", parts);
        cache[key] = (path, deletedAncestor, unknown);
        return (path, deletedAncestor, unknown);
    }

    private static bool SequenceMatches(DirInfo dir, ushort expected) =>
        expected == 0 || dir.Sequence == expected || (!dir.InUse && (ushort)(dir.Sequence - 1) == expected);
}

