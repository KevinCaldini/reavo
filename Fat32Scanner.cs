using System.Buffers.Binary;
using System.Text;

namespace RecuperadorDisco;

/// <summary>
/// Leitor somente leitura da FAT1, com cache em blocos alinhados ao setor.
/// Todas as entradas são mascaradas para 28 bits (os 4 bits superiores são reservados).
/// </summary>
public sealed class Fat32FatTable
{
    private const int ChunkBytes = 512 * 1024;   // múltiplo de 4096: sempre alinhado ao setor
    private const int MaxCachedChunks = 128;      // até 64 MB em cache

    private readonly Win32VolumeReader _reader;
    private readonly Fat32BootSector _bpb;
    private readonly Dictionary<long, byte[]> _chunks = new();

    public Fat32FatTable(Win32VolumeReader reader, Fat32BootSector bpb)
    {
        _reader = reader;
        _bpb = bpb;
    }

    /// <summary>Valor da entrada da FAT para o cluster (já mascarado com 0x0FFFFFFF).</summary>
    public uint GetEntry(uint cluster)
    {
        if (cluster > _bpb.MaxValidCluster) return FatConstants.BadCluster;
        long byteIndex = (long)cluster * 4;
        if (byteIndex + 4 > _bpb.FatSizeBytes) return FatConstants.BadCluster;

        long chunkIndex = byteIndex / ChunkBytes;
        if (!_chunks.TryGetValue(chunkIndex, out byte[]? chunk))
        {
            if (_chunks.Count >= MaxCachedChunks) _chunks.Clear();
            long chunkStart = chunkIndex * ChunkBytes;
            int length = (int)Math.Min(ChunkBytes, _bpb.FatSizeBytes - chunkStart);
            chunk = _reader.ReadBytes(_bpb.FatStartByte + chunkStart, length);
            if (chunk.Length < length)
                throw new IOException("A tabela FAT terminou antes do esperado (leitura incompleta).");
            _chunks[chunkIndex] = chunk;
        }

        int index = (int)(byteIndex - chunkIndex * ChunkBytes);
        return BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(index, 4)) & FatConstants.EntryMask;
    }

    public static bool IsFree(uint entry) => entry == FatConstants.FreeCluster;
    public static bool IsBad(uint entry) => entry == FatConstants.BadCluster;
    public static bool IsEndOfChain(uint entry) => entry >= FatConstants.EndOfChainMin;
}

/// <summary>
/// Varre recursivamente as pastas de um volume FAT32 e lista arquivos apagados,
/// reconstruindo nomes longos (LFN) mesmo com o checksum quebrado pelo 0xE5.
/// </summary>
public sealed class Fat32Scanner
{
    public const int MaxDepth = 64;
    private const int MaxDirectoryBytes = 2 * 1024 * 1024; // FAT32: no máximo 65.536 entradas por pasta
    private const int MaxLfnParts = 20;                    // 20 x 13 = 260 caracteres

    private static readonly Encoding Oem = CreateOemEncoding();
    private static readonly HashSet<char> InvalidLongNameChars = new("\\/:*?\"<>|");
    private static readonly HashSet<byte> InvalidShortNameBytes =
        new("\"*+,/:;<=>?[\\]|"u8.ToArray());

    private readonly Win32VolumeReader _reader;
    private readonly Fat32BootSector _bpb;
    private readonly HashSet<uint> _visited = new();
    private readonly Dictionary<uint, string> _dirOwner = new();
    private ScanResult _result = new();

    /// <summary>Andamento da verificação dos clusters dos arquivos (feitos, total).</summary>
    public Action<int, int>? OnReconstructProgress { get; set; }

    public Fat32FatTable Fat { get; }

    /// <summary>Chamado a cada pasta visitada (para exibir progresso).</summary>
    public Action<string>? OnDirectory { get; set; }

    public Fat32Scanner(Win32VolumeReader reader, Fat32BootSector bpb)
    {
        _reader = reader;
        _bpb = bpb;
        Fat = new Fat32FatTable(reader, bpb);
    }

    private static Encoding CreateOemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(850); // OEM padrão do Windows em português
        }
        catch (Exception)
        {
            return Encoding.Latin1;
        }
    }

    public ScanResult Scan(CancellationToken cancellation = default)
    {
        _visited.Clear();
        _dirOwner.Clear();
        _result = new ScanResult();
        _dirOwner[_bpb.RootCluster] = "\\";
        ScanActiveDirectory(_bpb.RootCluster, "\\", 0);

        var reconstructor = new Fat32ClusterReconstructor(_reader, _bpb, Fat);
        foreach (var (cluster, owner) in _dirOwner)
            reconstructor.Claim(cluster, owner == "\\" ? "a pasta raiz" : $"a pasta {owner}");
        ReconstructFileClusters(_result.DeletedFiles, reconstructor, _bpb, Fat, OnReconstructProgress, cancellation);

        _result.DeletedFiles.Sort((a, b) =>
        {
            int c = string.Compare(a.FolderPath, b.FolderPath, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });
        _result.DirectoryClusters = new HashSet<uint>(_visited);
        return _result;
    }

    // ------------------------------------------------------------------
    // Travessia
    // ------------------------------------------------------------------

    private sealed record PendingDeletedDir(uint Cluster, string Path, DeletedFolderDiagnostic Diagnostic, uint ParentCluster, byte[] Entry);

    private sealed record DirOption(PendingDeletedDir Pending, uint Cluster, byte[] Data, int Score, bool Rebuilt);

    private string Owner(uint cluster) =>
        _dirOwner.TryGetValue(cluster, out string? path) ? (path == "\\" ? "a pasta raiz" : path) : "outra pasta já lida";

    private void ScanActiveDirectory(uint startCluster, string path, int depth)
    {
        if (depth > MaxDepth)
        {
            _result.Warnings.Add($"Profundidade máxima ({MaxDepth}) atingida em {path}; subpastas ignoradas.");
            return;
        }

        OnDirectory?.Invoke(path);

        byte[] data;
        try
        {
            data = ReadActiveDirectory(startCluster, path);
        }
        catch (IOException ex)
        {
            _result.Warnings.Add($"Não foi possível ler a pasta {path}: {ex.Message}");
            return;
        }

        var activeSubdirs = new List<(uint Cluster, string Path)>();
        var deletedSubdirs = new List<PendingDeletedDir>();
        ParseDirectory(data, startCluster, path, depth, insideDeletedFolder: false, activeSubdirs, deletedSubdirs);

        foreach (var (cluster, childPath) in activeSubdirs)
            ScanActiveDirectory(cluster, childPath, depth + 1);
        ResolveAndScanDeletedDirs(deletedSubdirs, depth + 1);
    }

    /// <summary>
    /// Resolve juntas as pastas apagadas de uma mesma pasta-mãe. Para cada uma testa o cluster gravado e,
    /// se FstClusHI veio zerado, todos os HI possíveis com o mesmo LO, pulando os já usados por outras pastas
    /// e seguindo para os próximos (nunca para no primeiro). Pastas irmãs com o mesmo LO (ex.: "\Boston" e
    /// "\fotos para imprimir") disputam os candidatos pelo horário de criação gravado na entrada ".".
    /// </summary>
    private void ResolveAndScanDeletedDirs(List<PendingDeletedDir> pending, int depth)
    {
        if (pending.Count == 0) return;
        if (depth > MaxDepth)
        {
            foreach (PendingDeletedDir p in pending) p.Diagnostic.Outcome = DeletedFolderOutcome.MaxDepth;
            return;
        }

        var options = new List<DirOption>();
        var notes = new Dictionary<PendingDeletedDir, List<string>>();
        uint maxHigh = _bpb.MaxValidCluster >> 16;

        foreach (PendingDeletedDir p in pending)
        {
            var pNotes = new List<string>();
            notes[p] = pNotes;
            DeletedFolderDiagnostic diag = p.Diagnostic;
            uint expectedParent = p.ParentCluster == _bpb.RootCluster ? 0 : p.ParentCluster;
            bool highZeroed = diag.ClusterHigh == 0 && diag.ClusterLow != 0;
            uint raw = p.Cluster;

            // 1) Cluster gravado na entrada.
            if (_visited.Contains(raw))
            {
                diag.Outcome = DeletedFolderOutcome.AlreadyVisited;
                pNotes.Add($"o cluster gravado {raw:N0} pertence a {Owner(raw)}");
            }
            else if (!Fat32FatTable.IsFree(Fat.GetEntry(raw)))
            {
                diag.Outcome = DeletedFolderOutcome.ClusterInUse;
                pNotes.Add($"o cluster gravado {raw:N0} está em uso por outro arquivo");
            }
            else
            {
                try
                {
                    byte[] data = ReadCluster(raw);
                    bool ok = highZeroed
                        ? LooksLikeDirectoryCluster(data, raw) && DotDotMatches(data, expectedParent)
                        : LooksLikeDirectoryCluster(data, raw);
                    if (ok)
                        options.Add(new DirOption(p, raw, data, 100 + TimestampScore(data, p.Entry), false));
                    else
                    {
                        diag.Outcome = DeletedFolderOutcome.NotDirectoryContent;
                        pNotes.Add($"o cluster gravado {raw:N0} não tem cabeçalho de pasta");
                    }
                }
                catch (IOException)
                {
                    diag.Outcome = DeletedFolderOutcome.ReadError;
                    pNotes.Add($"erro de leitura no cluster {raw:N0}");
                }
            }

            // 2) FstClusHI zerado: testa todos os HI (k << 16 | LO), sem parar nos já usados.
            if (!highZeroed) continue;
            for (uint high = 1; high <= maxHigh; high++)
            {
                uint candidate = (high << 16) | diag.ClusterLow;
                if (!_bpb.IsValidDataCluster(candidate)) continue;
                if (_visited.Contains(candidate))
                {
                    pNotes.Add($"{candidate:N0} (HI {high}) já pertence a {Owner(candidate)}");
                    continue;
                }
                byte[] probe;
                try { probe = ReadCluster(candidate); }
                catch (IOException) { continue; }
                if (!IsStrictDirectoryCluster(probe, candidate, expectedParent)) continue;

                bool inUse = !Fat32FatTable.IsFree(Fat.GetEntry(candidate));
                options.Add(new DirOption(p, candidate, probe, TimestampScore(probe, p.Entry) - (inUse ? 1 : 0), true));
            }
        }

        // Atribuição gulosa: o par (pasta, cluster) mais compatível primeiro; cada cluster vai para uma pasta só.
        var assigned = new Dictionary<PendingDeletedDir, DirOption>();
        var taken = new HashSet<uint>();
        foreach (DirOption o in options.OrderByDescending(o => o.Score))
        {
            if (assigned.ContainsKey(o.Pending) || taken.Contains(o.Cluster)) continue;
            assigned[o.Pending] = o;
            taken.Add(o.Cluster);
        }
        foreach (DirOption o in assigned.Values)
        {
            _visited.Add(o.Cluster);
            _dirOwner[o.Cluster] = o.Pending.Path;
        }

        foreach (PendingDeletedDir p in pending)
        {
            DeletedFolderDiagnostic diag = p.Diagnostic;
            int optionCount = options.Count(o => o.Pending == p);

            if (assigned.TryGetValue(p, out DirOption? chosen))
            {
                diag.Outcome = chosen.Rebuilt ? DeletedFolderOutcome.ScannedWithRebuiltHigh : DeletedFolderOutcome.Scanned;
                diag.ResolvedCluster = chosen.Rebuilt ? chosen.Cluster : null;
                if (optionCount > 1)
                    diag.Note = $"Havia {optionCount} clusters possíveis; escolhido pelo horário de criação da pasta.";
                ScanResolvedDeletedDir(p, chosen.Cluster, chosen.Data, depth);
                continue;
            }

            List<string> pNotes = notes[p];
            if (optionCount > 0)
                pNotes.Add("os clusters válidos ficaram com outra pasta apagada de horário mais compatível");

            if (diag.ClusterHigh == 0 && diag.ClusterLow != 0)
            {
                diag.Outcome = DeletedFolderOutcome.NoValidCandidate;
                diag.Note = (pNotes.Count > 0 ? "Detalhes: " + string.Join("; ", pNotes) + ". " : "") +
                            "Os arquivos dela ainda podem aparecer na varredura profunda (pastas órfãs e assinaturas).";
            }
            else if (pNotes.Count > 0)
            {
                diag.Note = "Detalhes: " + string.Join("; ", pNotes) + ".";
            }
        }
    }

    private void ScanResolvedDeletedDir(PendingDeletedDir pending, uint cluster, byte[] data, int depth)
    {
        OnDirectory?.Invoke(pending.Path);

        var activeSubdirs = new List<(uint Cluster, string Path)>();
        var deletedSubdirs = new List<PendingDeletedDir>();
        ParseDirectory(data, cluster, pending.Path, depth, insideDeletedFolder: true, activeSubdirs, deletedSubdirs);

        ResolveAndScanDeletedDirs(deletedSubdirs, depth + 1);
    }

    /// <summary>O ".." do candidato aponta para a pasta-mãe (raiz = 0)?</summary>
    private static bool DotDotMatches(byte[] data, uint expectedParent)
    {
        if (data.Length < 64) return false;
        uint parent = GetFirstCluster(data.AsSpan(32, 32));
        return parent == expectedParent || (parent & 0xFFFF) == (expectedParent & 0xFFFF);
    }

    /// <summary>Compara os horários da entrada "." do candidato com os da entrada apagada da pasta.</summary>
    private static int TimestampScore(byte[] dirData, byte[] entry)
    {
        if (dirData.Length < 32 || entry.Length < 32) return 0;
        ushort dotCrtTime = BinaryPrimitives.ReadUInt16LittleEndian(dirData.AsSpan(14, 2));
        ushort dotCrtDate = BinaryPrimitives.ReadUInt16LittleEndian(dirData.AsSpan(16, 2));
        ushort dotWrtDate = BinaryPrimitives.ReadUInt16LittleEndian(dirData.AsSpan(24, 2));
        ushort crtTime = BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(14, 2));
        ushort crtDate = BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(16, 2));
        ushort wrtDate = BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(24, 2));

        int score = 0;
        if (crtDate != 0 && dotCrtDate == crtDate) score += dotCrtTime == crtTime ? 4 : 2;
        if (wrtDate != 0 && dotWrtDate == wrtDate) score += 1;
        return score;
    }

    /// <summary>Lê uma pasta ativa seguindo a cadeia da FAT, com proteção contra ciclos.</summary>
    private byte[] ReadActiveDirectory(uint startCluster, string path)
    {
        using var ms = new MemoryStream();
        uint cluster = startCluster;

        while (true)
        {
            if (!_bpb.IsValidDataCluster(cluster))
            {
                _result.Warnings.Add($"Cadeia de clusters inválida na pasta {path} (cluster {cluster}).");
                break;
            }
            if (!_visited.Add(cluster))
            {
                _result.Warnings.Add($"Ciclo ou cluster compartilhado detectado na pasta {path} (cluster {cluster}); leitura interrompida.");
                break;
            }
            _dirOwner.TryAdd(cluster, path);

            byte[] data = ReadCluster(cluster);
            ms.Write(data, 0, data.Length);

            if (ContainsEndOfDirectory(data)) break;
            if (ms.Length >= MaxDirectoryBytes)
            {
                _result.Warnings.Add($"A pasta {path} excede o tamanho máximo de uma pasta FAT32; leitura interrompida.");
                break;
            }

            uint next = Fat.GetEntry(cluster);
            if (Fat32FatTable.IsEndOfChain(next)) break;
            if (Fat32FatTable.IsFree(next) || Fat32FatTable.IsBad(next) || !_bpb.IsValidDataCluster(next))
            {
                _result.Warnings.Add($"Cadeia da FAT interrompida na pasta {path} (cluster {cluster} → {next:X8}).");
                break;
            }
            cluster = next;
        }

        return ms.ToArray();
    }

    private byte[] ReadCluster(uint cluster)
    {
        long offset = _bpb.ClusterToByteOffset(cluster);
        int size = (int)_bpb.ClusterSizeBytes;
        byte[] data = _reader.ReadBytes(offset, size);
        if (data.Length < size)
            throw new IOException($"Leitura incompleta do cluster {cluster}.");
        return data;
    }

    internal static bool ContainsEndOfDirectory(ReadOnlySpan<byte> data)
    {
        for (int off = 0; off + FatConstants.DirEntrySize <= data.Length; off += FatConstants.DirEntrySize)
            if (data[off] == FatConstants.EndOfDirectory) return true;
        return false;
    }

    // ------------------------------------------------------------------
    // Interpretação das entradas de diretório
    // ------------------------------------------------------------------

    private void ParseDirectory(
        byte[] data,
        uint dirCluster,
        string path,
        int depth,
        bool insideDeletedFolder,
        List<(uint Cluster, string Path)> activeSubdirs,
        List<PendingDeletedDir> deletedSubdirs)
    {
        var deletedLfn = new List<byte[]>();
        var activeLfn = new List<byte[]>();

        for (int off = 0; off + FatConstants.DirEntrySize <= data.Length; off += FatConstants.DirEntrySize)
        {
            byte[] e = data.AsSpan(off, FatConstants.DirEntrySize).ToArray();
            byte b0 = e[0];
            byte attr = e[11];

            // 0x00 = fim da pasta. (0xE5 NÃO encerra a pasta: é uma entrada apagada.)
            if (b0 == FatConstants.EndOfDirectory) break;

            if (IsLfnEntry(e))
            {
                if (b0 == FatConstants.DeletedMarker)
                {
                    activeLfn.Clear();
                    if (IsDeletedLfnCandidate(e)) deletedLfn.Add(e);
                    else deletedLfn.Clear();
                }
                else
                {
                    deletedLfn.Clear();
                    if ((b0 & 0x40) != 0) activeLfn.Clear(); // início de uma nova sequência LFN
                    activeLfn.Add(e);
                }
                continue;
            }

            if ((attr & FatConstants.AttrVolumeId) != 0)
            {
                deletedLfn.Clear();
                activeLfn.Clear();
                continue;
            }

            if (b0 == FatConstants.DeletedMarker)
                HandleDeletedShortEntry(e, deletedLfn, dirCluster, path, depth, insideDeletedFolder, deletedSubdirs);
            else if (!insideDeletedFolder)
                HandleActiveShortEntry(e, activeLfn, path, depth, activeSubdirs);

            // Nunca deixar um nome longo "vazar" para a próxima entrada.
            deletedLfn.Clear();
            activeLfn.Clear();
        }
    }

    private void HandleActiveShortEntry(byte[] e, List<byte[]> activeLfn, string path, int depth,
        List<(uint Cluster, string Path)> activeSubdirs)
    {
        if (e[0] == (byte)'.') return; // "." e ".."

        string shortName = DecodeShortName(e, deleted: false);
        string name = TryAssembleActiveLfn(activeLfn, e) ?? shortName;
        uint cluster = GetFirstCluster(e);

        if ((e[11] & FatConstants.AttrDirectory) != 0)
        {
            _result.ActiveDirectories++;
            string childPath = CombinePath(path, name);
            if (!_bpb.IsValidDataCluster(cluster))
            {
                _result.Warnings.Add($"A pasta {childPath} aponta para um cluster inválido ({cluster}); ignorada.");
                return;
            }
            if (depth + 1 > MaxDepth)
            {
                _result.Warnings.Add($"Profundidade máxima ({MaxDepth}) atingida em {childPath}; ignorada.");
                return;
            }
            activeSubdirs.Add((cluster, childPath));
        }
        else
        {
            _result.ActiveFiles++;
        }
    }

    private void HandleDeletedShortEntry(byte[] e, List<byte[]> deletedLfn, uint dirCluster, string path, int depth,
        bool insideDeletedFolder, List<PendingDeletedDir> deletedSubdirs)
    {
        byte attr = e[11];
        if ((attr & 0xC0) != 0) return;            // bits reservados: provavelmente lixo
        if (IsDeletedDotEntry(e)) return;          // "." ou ".." apagados
        if (!IsPlausibleShortName(e)) return;      // bytes inválidos para nome 8.3

        string shortName = DecodeShortName(e, deleted: true);
        string? longName = TryAssembleDeletedLfn(deletedLfn, e, out bool confirmed);
        string name = longName ?? shortName;
        uint cluster = GetFirstCluster(e);
        DateTime? modified = DecodeModified(e);

        if ((attr & FatConstants.AttrDirectory) != 0)
        {
            string childPath = CombinePath(path, name);
            var diag = new DeletedFolderDiagnostic
            {
                Name = name,
                FullPath = childPath,
                ClusterHigh = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(20, 2)),
                ClusterLow = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(26, 2)),
                FirstCluster = cluster,
                Modified = modified
            };
            _result.DeletedFolders.Add(diag);

            if (cluster == 0)
                diag.Outcome = DeletedFolderOutcome.ZeroCluster;
            else if (!_bpb.IsValidDataCluster(cluster))
                diag.Outcome = DeletedFolderOutcome.OutOfBounds;
            else if (depth + 1 > MaxDepth)
                diag.Outcome = DeletedFolderOutcome.MaxDepth;
            else
                deletedSubdirs.Add(new PendingDeletedDir(cluster, childPath, diag, dirCluster, e));
            return;
        }

        // A classificação fica para depois da reconstrução do FstClusHI (ver ReconstructFileClusters).
        _result.DeletedFiles.Add(new DeletedFileEntry
        {
            DisplayName = name,
            ShortName = shortName,
            NameFromLfn = longName is not null,
            LfnChecksumConfirmed = confirmed,
            FolderPath = path,
            InsideDeletedFolder = insideDeletedFolder,
            RawFirstCluster = cluster,
            FirstCluster = cluster,
            ParentCluster = dirCluster,
            FileSize = BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(28, 4)),
            Modified = modified,
            Attributes = attr
        });
    }

    /// <summary>
    /// Confere o cluster inicial de cada arquivo apagado e reconstrói a parte alta (FstClusHI) quando
    /// ela foi zerada. Primeiro trata os casos sem ambiguidade (HI gravado, ou pasta abaixo de 256 MB),
    /// para que os clusters deles fiquem reservados antes dos casos que precisam de reconstrução.
    /// </summary>
    public static void ReconstructFileClusters(IList<DeletedFileEntry> files, Fat32ClusterReconstructor reconstructor,
        Fat32BootSector bpb, Fat32FatTable fat, Action<int, int>? progress = null, CancellationToken cancellation = default)
    {
        var ordered = files
            .OrderBy(f => f.RawClusterHigh == 0 && (f.ParentCluster >> 16) != 0 ? 1 : 0)
            .ToList();
        int done = 0;
        foreach (DeletedFileEntry f in ordered)
        {
            if (!cancellation.IsCancellationRequested)
                reconstructor.Process(f);
            try { Classify(f, bpb, fat); }
            catch (IOException) { f.Status = RecoveryStatus.PossibleOverwrite; }
            progress?.Invoke(++done, ordered.Count);
        }
    }

    /// <summary>Classifica a chance de recuperação consultando a FAT (sem seguir a cadeia, que foi zerada).</summary>
    public static void Classify(DeletedFileEntry f, Fat32BootSector bpb, Fat32FatTable fat)
    {
        long clusterSize = bpb.ClusterSizeBytes;

        if (f.FileSize == 0)
        {
            f.Status = RecoveryStatus.EmptyFile;
            return;
        }
        if (f.FirstCluster < 2)
        {
            f.Status = RecoveryStatus.ZeroCluster;
            return;
        }
        if (f.FirstCluster > bpb.MaxValidCluster)
        {
            f.Status = RecoveryStatus.OutOfBounds;
            return;
        }

        long needed = ((long)f.FileSize + clusterSize - 1) / clusterSize;
        f.NeededClusters = needed;
        long last = (long)f.FirstCluster + needed - 1;
        if (last > bpb.MaxValidCluster)
        {
            f.Status = RecoveryStatus.OutOfBounds;
            return;
        }

        long busy = 0;
        for (long c = f.FirstCluster; c <= last; c++)
            if (!Fat32FatTable.IsFree(fat.GetEntry((uint)c))) busy++;
        f.BusyClusters = busy;

        f.Status = busy > 0
            ? RecoveryStatus.PossibleOverwrite
            : needed == 1 ? RecoveryStatus.SingleClusterOk : RecoveryStatus.MultiClusterContiguous;
    }

    // ------------------------------------------------------------------
    // Nomes 8.3 e LFN (compartilhados com o Fat32OrphanDirScanner)
    // ------------------------------------------------------------------

    internal static bool IsLfnEntry(ReadOnlySpan<byte> e) =>
        (e[11] & FatConstants.AttrLongNameMask) == FatConstants.AttrLongName;

    internal static bool IsDeletedLfnCandidate(ReadOnlySpan<byte> e) =>
        e[12] == 0 && e[26] == 0 && e[27] == 0;

    internal static DateTime? DecodeModified(ReadOnlySpan<byte> e) =>
        DosDateTime.Decode(
            BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(24, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(22, 2)));

    internal static uint GetFirstCluster(ReadOnlySpan<byte> e) =>
        ((uint)BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(20, 2)) << 16) |
        BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(26, 2));

    internal static string CombinePath(string parent, string name) =>
        parent == "\\" ? "\\" + name : parent + "\\" + name;

    internal static string DecodeShortName(byte[] e, bool deleted)
    {
        byte[] baseBytes = e.AsSpan(0, 8).ToArray();
        if (!deleted && baseBytes[0] == FatConstants.KanjiE5Marker) baseBytes[0] = 0xE5;

        string baseName = deleted
            ? Oem.GetString(baseBytes, 1, 7).TrimEnd(' ')
            : Oem.GetString(baseBytes).TrimEnd(' ');
        string ext = Oem.GetString(e, 8, 3).TrimEnd(' ');

        byte ntRes = e[12];
        if ((ntRes & FatConstants.NtResLowerBase) != 0) baseName = baseName.ToLowerInvariant();
        if ((ntRes & FatConstants.NtResLowerExt) != 0) ext = ext.ToLowerInvariant();

        if (deleted) baseName = "_" + baseName;
        return ext.Length > 0 ? baseName + "." + ext : baseName;
    }

    /// <summary>Bytes 1..10 do nome 8.3 são válidos (o byte 0 é tratado à parte).</summary>
    internal static bool IsPlausibleShortName(ReadOnlySpan<byte> e)
    {
        for (int i = 1; i < 11; i++)
        {
            byte b = e[i];
            if (b < 0x20 || b == 0x7F || InvalidShortNameBytes.Contains(b)) return false;
        }
        // O nome base não pode ser só espaços.
        bool anyBase = false;
        for (int i = 1; i < 8; i++) if (e[i] != (byte)' ') anyBase = true;
        return anyBase || e[8] != (byte)' ';
    }

    /// <summary>Primeiro byte válido para uma entrada 8.3 ainda não marcada como apagada.</summary>
    internal static bool IsPlausibleFirstShortByte(byte b) =>
        b == FatConstants.KanjiE5Marker || (b > 0x20 && b != 0x7F && !InvalidShortNameBytes.Contains(b) && b != (byte)'.');

    internal static bool IsDeletedDotEntry(ReadOnlySpan<byte> e)
    {
        bool restSpaces = true;
        for (int i = 2; i < 11; i++) if (e[i] != (byte)' ') restSpaces = false;
        return restSpaces && (e[1] == (byte)' ' || e[1] == (byte)'.');
    }

    private static bool LooksLikeDirectoryCluster(byte[] data, uint cluster)
    {
        if (data.Length < 64) return false;
        return IsDotEntry(data, 0, 1, cluster, exactCluster: false) && IsDotEntry(data, 32, 2, null, exactCluster: false);
    }

    /// <summary>Validação rígida usada ao reconstruir a parte alta: "." com o cluster exato e ".." apontando para a pasta-mãe.</summary>
    private static bool IsStrictDirectoryCluster(byte[] data, uint cluster, uint expectedParent)
    {
        if (data.Length < 64) return false;
        if (!IsDotEntry(data, 0, 1, cluster, exactCluster: true)) return false;
        if (!IsDotEntry(data, 32, 2, null, exactCluster: false)) return false;
        uint parent = GetFirstCluster(data.AsSpan(32, 32));
        return parent == expectedParent || (parent & 0xFFFF) == (expectedParent & 0xFFFF);
    }

    private static bool IsDotEntry(byte[] d, int off, int dots, uint? expectedCluster, bool exactCluster)
    {
        byte b0 = d[off];
        if (b0 != (byte)'.' && b0 != FatConstants.DeletedMarker) return false;
        for (int i = 1; i < 11; i++)
        {
            byte expected = i < dots ? (byte)'.' : (byte)' ';
            if (d[off + i] != expected) return false;
        }
        if ((d[off + 11] & FatConstants.AttrDirectory) == 0) return false;
        if (expectedCluster is uint exp)
        {
            uint c = GetFirstCluster(d.AsSpan(off, 32));
            if (exactCluster) return c == exp;
            if (c != exp && (c & 0xFFFF) != (exp & 0xFFFF)) return false;
        }
        return true;
    }

    internal static byte LfnChecksum(ReadOnlySpan<byte> name11)
    {
        byte sum = 0;
        for (int i = 0; i < 11; i++)
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + name11[i]);
        return sum;
    }

    /// <summary>Caracteres UTF-16LE de uma entrada LFN (bytes 1..10, 14..25, 28..31).</summary>
    private static IEnumerable<ushort> LfnChars(byte[] e)
    {
        for (int i = 1; i < 11; i += 2) yield return BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(i, 2));
        for (int i = 14; i < 26; i += 2) yield return BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(i, 2));
        for (int i = 28; i < 32; i += 2) yield return BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(i, 2));
    }

    /// <summary>Monta o nome a partir das partes já em ordem de nome (parte 1 primeiro).</summary>
    private static string AssembleLfn(IEnumerable<byte[]> partsInNameOrder)
    {
        var sb = new StringBuilder();
        foreach (byte[] part in partsInNameOrder)
        {
            foreach (ushort ch in LfnChars(part))
            {
                if (ch == 0x0000) return sb.ToString(); // terminador
                if (ch == 0xFFFF) continue;              // preenchimento
                sb.Append((char)ch);
            }
        }
        return sb.ToString();
    }

    internal static bool IsSaneLongName(string name)
    {
        if (name.Length == 0 || name.Length > 255) return false;
        if (name.Trim(' ', '.').Length == 0) return false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c < 0x20 || c == 0x7F || InvalidLongNameChars.Contains(c)) return false;
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= name.Length || !char.IsLowSurrogate(name[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }
        return true;
    }

    internal static string? TryAssembleActiveLfn(List<byte[]> parts, byte[] sfn)
    {
        if (parts.Count == 0) return null;
        byte checksum = LfnChecksum(sfn.AsSpan(0, 11));
        foreach (byte[] p in parts)
            if (p[13] != checksum) return null;
        if ((parts[0][0] & 0x40) == 0 || (parts[0][0] & 0x1F) != parts.Count) return null;

        // No disco as partes ficam do fim do nome para o começo, logo acima da entrada 8.3.
        var ordered = new List<byte[]>(parts);
        ordered.Reverse();
        string name = AssembleLfn(ordered);
        return IsSaneLongName(name) ? name : null;
    }

    /// <summary>
    /// Reconstrói o nome longo de um arquivo apagado. O checksum normalmente NÃO confere,
    /// porque o primeiro byte do 8.3 virou 0xE5; por isso a validação é feita pela
    /// contiguidade, pela consistência do checksum entre as partes e pela sanidade dos caracteres.
    /// </summary>
    internal static string? TryAssembleDeletedLfn(List<byte[]> buffer, byte[] sfn, out bool checksumConfirmed)
    {
        checksumConfirmed = false;
        if (buffer.Count == 0) return null;

        // Mantém só a sequência contígua logo acima da entrada 8.3 com o mesmo checksum.
        byte checksum = buffer[^1][13];
        int start = buffer.Count - 1;
        while (start > 0 && buffer[start - 1][13] == checksum && buffer.Count - start < MaxLfnParts)
            start--;

        var ordered = new List<byte[]>();
        for (int i = buffer.Count - 1; i >= start; i--) ordered.Add(buffer[i]);

        string name = AssembleLfn(ordered);
        if (!IsSaneLongName(name)) return null;

        // O checksum é uma bijeção sobre o primeiro byte: existe exatamente um valor original que o satisfaz.
        // Se esse valor coincidir com a primeira letra do nome longo, a ligação está confirmada.
        byte[] probe = sfn.AsSpan(0, 11).ToArray();
        for (int b = 0; b < 256; b++)
        {
            probe[0] = (byte)b;
            if (LfnChecksum(probe) != checksum) continue;
            char first = char.ToUpperInvariant(name[0]);
            checksumConfirmed = first < 0x80 && first == (char)b;
            break;
        }
        return name;
    }
}

