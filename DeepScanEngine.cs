using System.Diagnostics;

namespace RecuperadorDisco;

/// <summary>Instantâneo do andamento da varredura profunda.</summary>
public sealed class DeepScanProgress
{
    public long BytesProcessed { get; init; }
    public long TotalBytes { get; init; }
    public double MegabytesPerSecond { get; init; }
    public int OrphanDirectories { get; init; }
    public int OrphanFiles { get; init; }
    public IReadOnlyDictionary<string, int> CountsByType { get; init; } = new Dictionary<string, int>();
}

/// <summary>Resultado (completo ou parcial) da varredura profunda.</summary>
public sealed class DeepScanResult
{
    public bool FullArea { get; init; }
    public bool IsNtfs { get; init; }
    public bool Cancelled { get; set; }
    public string? StopReason { get; set; }
    public TimeSpan Elapsed { get; set; }
    public long BytesProcessed { get; set; }
    public long TotalBytes { get; init; }
    public long UnreadableClusters { get; set; }

    public List<CarvedFile> Carved { get; } = new();
    public List<OrphanDirectory> Orphans { get; } = new();
    public JpegDiagnostics Jpeg { get; set; } = new();
    public Dictionary<string, int> RejectedByType { get; set; } = new();

    public IEnumerable<DeletedFileEntry> OrphanFiles => Orphans.SelectMany(o => o.Files);
}

/// <summary>
/// Percorre a área de dados em leituras sequenciais grandes (até 4 MB, alinhadas ao cluster),
/// alimentando o detector de pastas órfãs e o carving por assinatura. Só metadados ficam em memória.
/// </summary>
public sealed class DeepScanEngine
{
    private const long ChunkBytes = 4L * 1024 * 1024;
    private const int ProgressIntervalMs = 150;

    private readonly Win32VolumeReader _reader;
    private readonly IClusterGeometry _geo;

    // FAT32: tabela FAT para o espaço livre, pastas órfãs e reconstrução do FstClusHI.
    private readonly Fat32BootSector? _bpb;
    private readonly ScanResult? _quickScan;

    // NTFS: $Bitmap para o espaço livre e início (LCN) dos arquivos já listados pela MFT.
    private readonly NtfsBitmap? _ntfsBitmap;
    private readonly IReadOnlyDictionary<uint, string>? _ntfsKnownStarts;

    public DeepScanEngine(Win32VolumeReader reader, Fat32BootSector bpb, ScanResult quickScan)
    {
        _reader = reader;
        _geo = bpb;
        _bpb = bpb;
        _quickScan = quickScan;
    }

    private DeepScanEngine(Win32VolumeReader reader, NtfsBootSector boot, NtfsBitmap? bitmap, IReadOnlyDictionary<uint, string> knownStarts)
    {
        _reader = reader;
        _geo = boot;
        _ntfsBitmap = bitmap;
        _ntfsKnownStarts = knownStarts;
    }

    /// <summary>Carving num volume NTFS (sem pastas órfãs: a MFT já lista o que ainda tem nome).</summary>
    public static DeepScanEngine ForNtfs(Win32VolumeReader reader, NtfsBootSector boot, NtfsBitmap? bitmap,
        IReadOnlyDictionary<uint, string> knownStarts) => new(reader, boot, bitmap, knownStarts);

    public bool IsNtfs => _bpb is null;

    /// <summary>True se dá para separar o espaço livre (FAT ou $Bitmap disponíveis).</summary>
    public bool CanScanFreeSpaceOnly => _bpb is not null || _ntfsBitmap is not null;

    private static bool IsDeviceGone(int code) =>
        code is Win32ErrorText.ERROR_NOT_READY or Win32ErrorText.ERROR_DEVICE_NOT_CONNECTED
            or Win32ErrorText.ERROR_NO_MEDIA_IN_DRIVE or Win32ErrorText.ERROR_FILE_NOT_FOUND;

    public DeepScanResult Run(bool fullArea, CancellationToken cancellation, Action<DeepScanProgress>? progress)
    {
        long cs = _geo.ClusterSizeBytes;
        int clustersPerChunk = (int)Math.Max(1, ChunkBytes / cs);
        uint maxCluster = _geo.MaxValidCluster;
        uint firstCluster = _geo.FirstDataCluster;
        if (!CanScanFreeSpaceOnly) fullArea = true;

        Fat32FatTable? fat = _bpb is null ? null : new Fat32FatTable(_reader, _bpb);
        Fat32OrphanDirScanner? orphans = _bpb is null || fat is null || _quickScan is null
            ? null
            : new Fat32OrphanDirScanner(_reader, _bpb, fat, _quickScan);
        Func<uint, bool> isFree = fat is not null
            ? c => Fat32FatTable.IsFree(fat.GetEntry(c))
            : c => _ntfsBitmap?.IsFree(c) ?? true;
        var carver = new FileCarver(_reader, _geo);
        long scannedClusters = (long)maxCluster - firstCluster + 1;
        var result = new DeepScanResult { FullArea = fullArea, IsNtfs = IsNtfs, TotalBytes = scannedClusters * cs };

        var clock = Stopwatch.StartNew();
        long lastReport = -ProgressIntervalMs;
        uint skipUntil = 0;
        bool stop = false;

        void Report(bool force)
        {
            if (progress is null) return;
            long now = clock.ElapsedMilliseconds;
            if (!force && now - lastReport < ProgressIntervalMs) return;
            lastReport = now;
            double seconds = Math.Max(0.001, clock.Elapsed.TotalSeconds);
            progress(new DeepScanProgress
            {
                BytesProcessed = result.BytesProcessed,
                TotalBytes = result.TotalBytes,
                MegabytesPerSecond = result.BytesProcessed / 1048576.0 / seconds,
                OrphanDirectories = orphans?.Directories.Count ?? 0,
                OrphanFiles = orphans?.FileCount ?? 0,
                CountsByType = new Dictionary<string, int>(carver.CountsByType)
            });
        }

        try
        {
            for (long first = firstCluster; first <= maxCluster && !stop; first += clustersPerChunk)
            {
                if (cancellation.IsCancellationRequested) { result.Cancelled = true; break; }

                int count = (int)Math.Min(clustersPerChunk, maxCluster - first + 1);

                // Espaço livre: descobre pela FAT quais clusters interessam antes de ler o disco.
                bool[]? free = null;
                if (!fullArea)
                {
                    free = new bool[count];
                    bool any = false;
                    for (int i = 0; i < count; i++)
                    {
                        free[i] = isFree((uint)(first + i));
                        any |= free[i];
                    }
                    if (!any)
                    {
                        result.BytesProcessed = (first - firstCluster + count) * cs;
                        Report(false);
                        continue;
                    }
                }

                byte[]? data = null;
                try
                {
                    data = _reader.ReadBytes(_geo.ClusterToByteOffset((uint)first), (int)(count * cs));
                }
                catch (VolumeAccessException ex) when (IsDeviceGone(ex.Win32Error))
                {
                    result.StopReason = ex.Message;
                    break;
                }
                catch (IOException)
                {
                    data = null; // setor ruim no bloco: cai para a leitura cluster a cluster
                }

                for (int i = 0; i < count; i++)
                {
                    if (cancellation.IsCancellationRequested) { result.Cancelled = true; stop = true; break; }

                    uint cluster = (uint)(first + i);
                    if (cluster < skipUntil) continue;
                    if (free is not null && !free[i]) continue;

                    byte[] buffer;
                    int offset;
                    if (data is not null && (long)(i + 1) * cs <= data.Length)
                    {
                        buffer = data;
                        offset = (int)(i * cs);
                    }
                    else
                    {
                        try
                        {
                            buffer = _reader.ReadBytes(_geo.ClusterToByteOffset(cluster), (int)cs);
                            offset = 0;
                            if (buffer.Length < cs) { result.UnreadableClusters++; continue; }
                        }
                        catch (VolumeAccessException ex) when (IsDeviceGone(ex.Win32Error))
                        {
                            result.StopReason = ex.Message;
                            stop = true;
                            break;
                        }
                        catch (IOException)
                        {
                            result.UnreadableClusters++;
                            continue;
                        }
                    }

                    ReadOnlySpan<byte> span = buffer.AsSpan(offset, (int)cs);

                    if (orphans is not null && orphans.TryProcessCluster(cluster, span, freeOnly: !fullArea)) continue;

                    SignatureKind kind = FileCarver.DetectHeader(span[..Math.Min(16, span.Length)]);
                    if (kind == SignatureKind.None) continue;

                    CarvedFile? carved = carver.TryCarve(cluster, kind);
                    if (carved is null) continue; // rejeitado: avança só 1 cluster

                    carved.Index = result.Carved.Count + 1;
                    long spanClusters = Math.Max(1, (carved.EstimatedSizeBytes + cs - 1) / cs);
                    carved.BusyClusters = CountBusy(isFree, cluster, spanClusters);
                    result.Carved.Add(carved);

                    // Só pula o trecho quando o fim foi confirmado pela estrutura do arquivo.
                    if (carved.CleanEndFound && spanClusters > 1)
                        skipUntil = (uint)Math.Min(maxCluster + 1L, cluster + spanClusters);
                }

                result.BytesProcessed = Math.Min(result.TotalBytes, (first - firstCluster + count) * cs);
                Report(false);
            }
        }
        catch (IOException ex)
        {
            result.StopReason = ex.Message;
        }

        result.Jpeg = carver.Jpeg;
        result.RejectedByType = new Dictionary<string, int>(carver.RejectedByType);
        if (orphans is not null && fat is not null)
        {
            orphans.Finish();
            result.Orphans.AddRange(orphans.Directories);
            ReconstructOrphanFiles(result, fat);
        }
        result.Elapsed = clock.Elapsed;
        Report(true);

        MarkAlreadyIndexed(result);
        return result;
    }

    /// <summary>Arquivos de pastas órfãs também podem ter o FstClusHI zerado: aplica a mesma reconstrução.</summary>
    private void ReconstructOrphanFiles(DeepScanResult result, Fat32FatTable fat)
    {
        if (_bpb is null || _quickScan is null) return;
        var reconstructor = new Fat32ClusterReconstructor(_reader, _bpb, fat);
        foreach (DeletedFileEntry f in _quickScan.DeletedFiles)
            if (f.FirstCluster >= 2 && f.FileSize > 0) reconstructor.Claim(f.FirstCluster, f.FullPath);
        foreach (uint dir in _quickScan.DirectoryClusters)
            reconstructor.Claim(dir, "uma pasta já lida");
        foreach (OrphanDirectory o in result.Orphans)
            reconstructor.Claim(o.Cluster, $"a pasta órfã {o.Label}");
        try
        {
            Fat32Scanner.ReconstructFileClusters(result.OrphanFiles.ToList(), reconstructor, _bpb, fat);
        }
        catch (IOException ex)
        {
            result.StopReason ??= ex.Message;
        }
    }

    private static long CountBusy(Func<uint, bool> isFree, uint start, long clusters)
    {
        long busy = 0;
        try
        {
            for (long c = start; c < start + clusters; c++)
                if (!isFree((uint)c)) busy++;
        }
        catch (IOException)
        {
            // Sem a FAT não dá para contar; não é motivo para descartar o achado.
        }
        return busy;
    }

    /// <summary>
    /// Cruza os achados do carving com o índice usando o cluster efetivo (reconstruído quando o HI foi
    /// zerado). O cluster gravado só conta quando é o mesmo efetivo: se o HI foi reconstruído, o que está
    /// no cluster gravado é outro arquivo e não pode ser escondido como duplicata.
    /// </summary>
    private void MarkAlreadyIndexed(DeepScanResult result)
    {
        if (_ntfsKnownStarts is not null)
        {
            foreach (CarvedFile c in result.Carved)
            {
                c.AlreadyInIndex = _ntfsKnownStarts.TryGetValue(c.StartCluster, out string? ntfsName);
                c.IndexName = ntfsName;
            }
            return;
        }
        if (_quickScan is null) return;

        var known = new Dictionary<uint, string>();
        foreach (DeletedFileEntry f in _quickScan.DeletedFiles.Concat(result.OrphanFiles))
        {
            if (f.FirstCluster < 2 || f.FileSize == 0) continue;
            if (f.ClusterReconstruction == ClusterReconstructionStatus.NaoEncontrado) continue; // não é aquele arquivo
            known.TryAdd(f.FirstCluster, f.FullPath);
        }
        foreach (CarvedFile c in result.Carved)
        {
            c.AlreadyInIndex = known.TryGetValue(c.StartCluster, out string? name);
            c.IndexName = name;
        }
    }
}

