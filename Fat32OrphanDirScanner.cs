using System.Buffers.Binary;

namespace RecuperadorDisco;

/// <summary>Uma pasta apagada cuja entrada se perdeu, encontrada pelo conteúdo do cluster.</summary>
public sealed class OrphanDirectory
{
    public required uint Cluster { get; init; }
    public int ClusterCount { get; set; } = 1;

    /// <summary>Nome da pasta, quando foi possível descobrir (pela pasta-mãe ou pelo diagnóstico da varredura rápida).</summary>
    public string? RecoveredName { get; set; }

    /// <summary>Rótulo usado na tabela e como nome da subpasta em Pastas_Orfas.</summary>
    public string Label { get; set; } = "";

    public List<DeletedFileEntry> Files { get; } = new();
    public int Subdirectories { get; set; }
    public int DuplicatesSkipped { get; set; }
}

/// <summary>
/// Reconhece clusters de pastas FAT32 órfãs durante a varredura sequencial da área de dados
/// e lista os arquivos que elas contêm (apagados ou ainda não marcados, já que a pasta-mãe foi apagada).
/// </summary>
public sealed class Fat32OrphanDirScanner
{
    public const int MaxContinuationClusters = 16;

    private readonly Win32VolumeReader _reader;
    private readonly Fat32BootSector _bpb;
    private readonly Fat32FatTable _fat;
    private readonly HashSet<uint> _knownDirClusters;
    private readonly HashSet<(uint Cluster, uint Size)> _knownFiles;
    private readonly IReadOnlyList<DeletedFolderDiagnostic> _diagnostics;
    private readonly Dictionary<uint, string> _childDirNames = new();
    private readonly HashSet<uint> _consumed = new();

    public List<OrphanDirectory> Directories { get; } = new();
    public int FileCount => Directories.Sum(d => d.Files.Count);

    public Fat32OrphanDirScanner(
        Win32VolumeReader reader,
        Fat32BootSector bpb,
        Fat32FatTable fat,
        ScanResult quickScan)
    {
        _reader = reader;
        _bpb = bpb;
        _fat = fat;
        _knownDirClusters = new HashSet<uint>(quickScan.DirectoryClusters);
        // Inclui o cluster gravado (com o HI zerado) e o reconstruído: a mesma entrada pode reaparecer nas duas formas.
        _knownFiles = quickScan.DeletedFiles
            .Where(f => f.FileSize > 0)
            .SelectMany(f => new[] { (f.FirstCluster, f.FileSize), (f.RawFirstCluster, f.FileSize) })
            .Where(k => k.Item1 >= 2)
            .ToHashSet();
        _diagnostics = quickScan.DeletedFolders;
    }

    /// <summary>
    /// Cabeçalho de pasta: "." + 10 espaços (attr 0x10) e ".." + 9 espaços (attr 0x10), com os 16 bits
    /// baixos do cluster de "." iguais aos do cluster atual (funciona mesmo se FstClusHI foi zerado).
    /// </summary>
    public static bool IsDirectoryHeader(ReadOnlySpan<byte> data, uint cluster)
    {
        if (data.Length < 64) return false;
        if (data[0] != (byte)'.') return false;
        for (int i = 1; i < 11; i++) if (data[i] != (byte)' ') return false;
        if ((data[11] & FatConstants.AttrDirectory) == 0) return false;

        if (data[32] != (byte)'.' || data[33] != (byte)'.') return false;
        for (int i = 34; i < 43; i++) if (data[i] != (byte)' ') return false;
        if ((data[43] & FatConstants.AttrDirectory) == 0) return false;

        uint dot = Fat32Scanner.GetFirstCluster(data[..32]);
        if ((dot & 0xFFFF) != (cluster & 0xFFFF)) return false;
        uint high = dot >> 16;
        return high == 0 || high == cluster >> 16;
    }

    /// <summary>
    /// Examina um cluster da varredura sequencial. Retorna true se ele pertence a uma pasta
    /// (conhecida ou órfã), para que o carving não o trate como início de arquivo.
    /// </summary>
    public bool TryProcessCluster(uint cluster, ReadOnlySpan<byte> data, bool freeOnly)
    {
        if (_consumed.Contains(cluster)) return true;
        if (!IsDirectoryHeader(data, cluster)) return false;
        if (_knownDirClusters.Contains(cluster)) return true;

        var dir = new OrphanDirectory { Cluster = cluster };
        _consumed.Add(cluster);

        using var ms = new MemoryStream();
        ms.Write(data);

        if (!Fat32Scanner.ContainsEndOfDirectory(data))
        {
            uint next = cluster + 1;
            for (int i = 0; i < MaxContinuationClusters && _bpb.IsValidDataCluster(next); i++, next++)
            {
                if (_knownDirClusters.Contains(next)) break;
                try
                {
                    if (freeOnly && !Fat32FatTable.IsFree(_fat.GetEntry(next))) break;
                    byte[] cont = _reader.ReadBytes(_bpb.ClusterToByteOffset(next), (int)_bpb.ClusterSizeBytes);
                    if (cont.Length < _bpb.ClusterSizeBytes) break;
                    if (IsDirectoryHeader(cont, next) || !IsPlausibleContinuation(cont)) break;
                    ms.Write(cont, 0, cont.Length);
                    _consumed.Add(next);
                    dir.ClusterCount++;
                    if (Fat32Scanner.ContainsEndOfDirectory(cont)) break;
                }
                catch (IOException)
                {
                    break;
                }
            }
        }

        Parse(ms.ToArray(), dir);
        Directories.Add(dir);
        return true;
    }

    /// <summary>Um cluster só é continuação se todas as entradas até o 0x00 parecem entradas de pasta válidas.</summary>
    private static bool IsPlausibleContinuation(byte[] data)
    {
        int valid = 0;
        for (int off = 0; off + 32 <= data.Length; off += 32)
        {
            ReadOnlySpan<byte> e = data.AsSpan(off, 32);
            byte b0 = e[0];
            if (b0 == FatConstants.EndOfDirectory) break;

            if (Fat32Scanner.IsLfnEntry(e))
            {
                if (e[12] != 0 || e[26] != 0 || e[27] != 0) return false;
                if (b0 != FatConstants.DeletedMarker)
                {
                    int seq = b0 & 0x1F;
                    if (seq == 0 || seq > 20 || (b0 & 0xA0) != 0) return false;
                }
                valid++;
                continue;
            }

            if ((e[11] & 0xC0) != 0) return false;
            if (b0 != FatConstants.DeletedMarker && !Fat32Scanner.IsPlausibleFirstShortByte(b0)) return false;
            if (!Fat32Scanner.IsPlausibleShortName(e)) return false;
            valid++;
        }
        return valid > 0;
    }

    private void Parse(byte[] data, OrphanDirectory dir)
    {
        var deletedLfn = new List<byte[]>();
        var activeLfn = new List<byte[]>();

        for (int off = 0; off + 32 <= data.Length; off += 32)
        {
            byte[] e = data.AsSpan(off, 32).ToArray();
            byte b0 = e[0];
            byte attr = e[11];
            if (b0 == FatConstants.EndOfDirectory) break;

            if (Fat32Scanner.IsLfnEntry(e))
            {
                if (b0 == FatConstants.DeletedMarker)
                {
                    activeLfn.Clear();
                    if (Fat32Scanner.IsDeletedLfnCandidate(e)) deletedLfn.Add(e);
                    else deletedLfn.Clear();
                }
                else
                {
                    deletedLfn.Clear();
                    if ((b0 & 0x40) != 0) activeLfn.Clear();
                    activeLfn.Add(e);
                }
                continue;
            }

            bool deleted = b0 == FatConstants.DeletedMarker;
            bool skip =
                (attr & FatConstants.AttrVolumeId) != 0 ||
                (attr & 0xC0) != 0 ||
                b0 == (byte)'.' ||
                (deleted && Fat32Scanner.IsDeletedDotEntry(e)) ||
                (!deleted && !Fat32Scanner.IsPlausibleFirstShortByte(b0)) ||
                !Fat32Scanner.IsPlausibleShortName(e);

            if (!skip) HandleShortEntry(e, deleted, deletedLfn, activeLfn, dir);

            deletedLfn.Clear();
            activeLfn.Clear();
        }
    }

    private void HandleShortEntry(byte[] e, bool deleted, List<byte[]> deletedLfn, List<byte[]> activeLfn, OrphanDirectory dir)
    {
        string shortName = Fat32Scanner.DecodeShortName(e, deleted);
        bool confirmed = false;
        string? longName = deleted
            ? Fat32Scanner.TryAssembleDeletedLfn(deletedLfn, e, out confirmed)
            : Fat32Scanner.TryAssembleActiveLfn(activeLfn, e);
        if (!deleted && longName is not null) confirmed = true;

        string name = longName ?? shortName;
        uint cluster = Fat32Scanner.GetFirstCluster(e);

        if ((e[11] & FatConstants.AttrDirectory) != 0)
        {
            dir.Subdirectories++;
            if (_bpb.IsValidDataCluster(cluster)) _childDirNames.TryAdd(cluster, name);
            return;
        }

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(28, 4));
        if (size > 0 && cluster >= 2 && _knownFiles.Contains((cluster, size)))
        {
            dir.DuplicatesSkipped++;
            return;
        }

        var entry = new DeletedFileEntry
        {
            DisplayName = name,
            ShortName = shortName,
            NameFromLfn = longName is not null,
            LfnChecksumConfirmed = confirmed,
            FolderPath = "\\",
            InsideDeletedFolder = true,
            IsOrphan = true,
            OrphanDirCluster = dir.Cluster,
            SourceLabel = $"Pasta órfã (cluster {dir.Cluster})",
            HadDeletedMarker = deleted,
            RawFirstCluster = cluster,
            FirstCluster = cluster,
            ParentCluster = dir.Cluster,
            FileSize = size,
            Modified = Fat32Scanner.DecodeModified(e),
            Attributes = e[11]
        };

        // A classificação acontece depois, junto com a reconstrução do FstClusHI (DeepScanEngine).
        dir.Files.Add(entry);
    }

    /// <summary>Dá nome às pastas órfãs e ajusta o caminho exibido dos arquivos. Chamar ao fim da varredura.</summary>
    public void Finish()
    {
        foreach (OrphanDirectory dir in Directories)
        {
            string? name = _childDirNames.TryGetValue(dir.Cluster, out string? child) ? child : null;
            name ??= _diagnostics.FirstOrDefault(d =>
                d.FirstCluster == dir.Cluster ||
                d.ResolvedCluster == dir.Cluster ||
                (!d.WasScanned && d.ClusterHigh == 0 && d.ClusterLow == (dir.Cluster & 0xFFFF)))?.Name;

            dir.RecoveredName = name;
            dir.Label = name is not null ? $"{name} (c{dir.Cluster})" : $"orfa_c{dir.Cluster:D6}";
            foreach (DeletedFileEntry f in dir.Files)
                f.FolderPath = "\\" + dir.Label;
        }
    }
}
