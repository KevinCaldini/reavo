using System.Security.Principal;

namespace RecuperadorDisco.Gui;

public enum VolumeKind
{
    Fat32,
    Ntfs
}

/// <summary>Unidade listada na tela inicial.</summary>
public sealed class DriveEntry
{
    public char Letter { get; init; }
    public string Label { get; init; } = "";
    public string FileSystem { get; init; } = "";
    public string TypeText { get; init; } = "";
    public string Glyph { get; init; } = "\uEDA2";
    public long TotalBytes { get; init; }
    public bool Supported { get; init; }
    public bool IsSystemDrive { get; init; }

    public string Title => $"{Letter}:  {Label}";
    public string Details => Supported
        ? $"{FileSystem} · {TypeText} · {ConsoleUi.FormatSize(TotalBytes)}" + (IsSystemDrive ? " · unidade do Windows" : "")
        : $"{(FileSystem.Length > 0 ? FileSystem : "Sem sistema de arquivos")} · {TypeText} · não suportado";
}

public sealed record ScanProgressInfo(double? Percent, string Status, string Detail);

public sealed record RecoveryProgressInfo(int Index, int Count, string Name, double Percent);

/// <summary>Serviços sem tela: unidades, administrador e destino.</summary>
public static class SystemInfo
{
    public static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static List<DriveEntry> ListDrives()
    {
        var list = new List<DriveEntry>();
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return list; }

        foreach (DriveInfo d in drives)
        {
            if (d.Name.Length < 2) continue;
            char letter = char.ToUpperInvariant(d.Name[0]);
            string type = d.DriveType switch
            {
                DriveType.Removable => "Removível",
                DriveType.Fixed => "Disco fixo",
                DriveType.Network => "Rede",
                DriveType.CDRom => "CD/DVD",
                _ => "Outro"
            };
            string glyph = d.DriveType switch
            {
                DriveType.Removable => "\uE88E",
                DriveType.Network => "\uE8CE",
                DriveType.CDRom => "\uE958",
                _ => "\uEDA2"
            };
            try
            {
                if (!d.IsReady)
                {
                    list.Add(new DriveEntry { Letter = letter, Label = "(não está pronta)", TypeText = type, Glyph = glyph });
                    continue;
                }
                string fs = d.DriveFormat;
                bool supported = d.DriveType != DriveType.Network &&
                                 (fs.Equals("FAT32", StringComparison.OrdinalIgnoreCase) || fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase));
                list.Add(new DriveEntry
                {
                    Letter = letter,
                    Label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Sem rótulo" : d.VolumeLabel,
                    FileSystem = fs.ToUpperInvariant(),
                    TypeText = type,
                    Glyph = glyph,
                    TotalBytes = d.TotalSize,
                    Supported = supported,
                    IsSystemDrive = d.Name.Equals(systemRoot, StringComparison.OrdinalIgnoreCase)
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                list.Add(new DriveEntry { Letter = letter, Label = "(indisponível)", TypeText = type, Glyph = glyph });
            }
        }
        return list;
    }

    /// <summary>Pasta sincronizada com a nuvem (OneDrive, Dropbox, Google Drive, iCloud).</summary>
    public static string? CloudFolderName(string path)
    {
        foreach (string name in new[] { "OneDrive", "Dropbox", "Google Drive", "GoogleDrive", "iCloudDrive", "iCloud Drive" })
            if (path.Contains("\\" + name, StringComparison.OrdinalIgnoreCase)) return name;
        return null;
    }
}


/// <summary>
/// Uma unidade aberta (somente leitura) e tudo o que foi achado nela. Envolve os motores FAT32/NTFS
/// sem alterá-los: cada operação roda em segundo plano, com progresso e cancelamento.
/// </summary>
public sealed class VolumeSession : IDisposable
{
    private readonly Win32VolumeReader _reader;

    public char Letter { get; }
    public VolumeKind Kind { get; }
    public Fat32BootSector? Fat { get; }
    public NtfsBootSector? Ntfs { get; }
    public IFileRecoverer Recoverer { get; }

    public ScanResult? FatScan { get; private set; }
    public NtfsScanResult? NtfsScan { get; private set; }
    public DeepScanResult? Deep { get; private set; }

    /// <summary>A unidade foi alterada por uma recuperação na mesma partição: os resultados estão velhos.</summary>
    public bool Stale { get; set; }

    private VolumeSession(Win32VolumeReader reader, char letter, Fat32BootSector? fat, NtfsBootSector? ntfs)
    {
        _reader = reader;
        Letter = letter;
        Fat = fat;
        Ntfs = ntfs;
        Kind = ntfs is not null ? VolumeKind.Ntfs : VolumeKind.Fat32;
        Recoverer = ntfs is not null ? new NtfsRecoverer(reader, ntfs) : new Fat32Recoverer(reader, fat!);
    }

    public static Task<VolumeSession> OpenAsync(char letter) => Task.Run(() =>
    {
        Win32VolumeReader reader = Win32VolumeReader.Open(letter);
        try
        {
            byte[] boot = reader.ReadBootRegion();
            if (NtfsBootSector.LooksLikeNtfs(boot))
            {
                if (!NtfsBootSector.TryParse(boot, out NtfsBootSector? ntfs, out string nerr) || ntfs is null)
                    throw new IOException($"A unidade {letter}: parece NTFS, mas não pode ser analisada: {nerr}");
                reader.SetSectorSize(ntfs.BytesPerSector);
                return new VolumeSession(reader, letter, null, ntfs);
            }
            if (!Fat32BootSector.TryParse(boot, out Fat32BootSector? fat, out string ferr) || fat is null)
                throw new IOException($"A unidade {letter}: não pode ser analisada: {ferr}");
            reader.SetSectorSize(fat.BytesPerSector);
            return new VolumeSession(reader, letter, fat, null);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    });

    public string VolumeSummary => Kind == VolumeKind.Ntfs
        ? $"NTFS · cluster de {ConsoleUi.FormatSize(Ntfs!.ClusterSizeBytes)} · {ConsoleUi.FormatSize(Ntfs.VolumeSizeBytes)} · registro da MFT de {Ntfs.MftRecordSize:N0} bytes"
        : $"FAT32 · cluster de {ConsoleUi.FormatSize(Fat!.ClusterSizeBytes)} · {ConsoleUi.FormatSize(Fat.VolumeSizeBytes)} · {Fat.TotalClusters:N0} clusters";

    /// <summary>Análise principal: índice FAT32 (com reconstrução do FstClusHI) ou leitura da MFT.</summary>
    public Task RunIndexScanAsync(IProgress<ScanProgressInfo> progress, CancellationToken ct) => Task.Run(() =>
    {
        Deep = null;
        Stale = false;
        if (Kind == VolumeKind.Ntfs)
        {
            NtfsScan = new NtfsScanner(_reader, Ntfs!).Scan(ct, p =>
            {
                double pct = p.TotalRecords == 0 ? 0 : p.RecordsRead * 100.0 / p.TotalRecords;
                progress.Report(new ScanProgressInfo(pct, "Lendo a MFT",
                    $"{p.RecordsRead:N0} de {p.TotalRecords:N0} registros · {p.MegabytesPerSecond:0.0} MB/s · {p.DeletedFiles:N0} apagado(s)"));
            });
            return;
        }

        var scanner = new Fat32Scanner(_reader, Fat!);
        int dirs = 0;
        scanner.OnDirectory = path =>
        {
            if (++dirs % 3 == 1) progress.Report(new ScanProgressInfo(null, "Analisando pastas e arquivos apagados", path));
        };
        scanner.OnReconstructProgress = (done, total) =>
        {
            if (done % 5 == 1 || done == total)
                progress.Report(new ScanProgressInfo(done * 100.0 / Math.Max(1, total), "Conferindo o cluster inicial (FstClusHI)",
                    $"{done:N0} de {total:N0} arquivo(s)"));
        };
        FatScan = scanner.Scan(ct);
    }, CancellationToken.None);

    /// <summary>Varredura profunda (pastas órfãs no FAT32 + carving por assinatura).</summary>
    public Task RunDeepScanAsync(bool fullArea, IProgress<ScanProgressInfo> progress, CancellationToken ct) => Task.Run(() =>
    {
        DeepScanEngine engine;
        if (Kind == VolumeKind.Ntfs)
        {
            var known = new Dictionary<uint, string>();
            if (NtfsScan is not null)
                foreach (NtfsDeletedFile f in NtfsScan.DeletedFiles)
                    if (f.FirstLcn is long lcn && lcn <= uint.MaxValue) known.TryAdd((uint)lcn, f.FullPath);
            engine = DeepScanEngine.ForNtfs(_reader, Ntfs!, NtfsScan?.Bitmap, known);
            fullArea |= NtfsScan?.Bitmap is null;
        }
        else
        {
            FatScan ??= new Fat32Scanner(_reader, Fat!).Scan(ct);
            engine = new DeepScanEngine(_reader, Fat!, FatScan);
        }

        Deep = engine.Run(fullArea, ct, p =>
        {
            double pct = p.TotalBytes == 0 ? 0 : p.BytesProcessed * 100.0 / p.TotalBytes;
            string found = string.Join(" · ", p.CountsByType.Where(kv => kv.Value > 0).Select(kv => $"{kv.Key} {kv.Value}"));
            string orphans = Kind == VolumeKind.Fat32 ? $" · pastas órfãs: {p.OrphanDirectories}" : "";
            progress.Report(new ScanProgressInfo(pct, "Varredura profunda por assinatura",
                $"{p.BytesProcessed / 1048576.0:N0} de {p.TotalBytes / 1048576.0:N0} MB · {p.MegabytesPerSecond:0.0} MB/s{orphans}" +
                (found.Length > 0 ? " · " + found : "")));
        });
    }, CancellationToken.None);

    /// <summary>Lê um arquivo inteiro para a memória (pré-visualização). Nada é gravado em disco.</summary>
    public Task<byte[]> LoadForPreviewAsync(RecoveryJob job, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return Recoverer.Load(job).Data;
    }, ct);

    /// <summary>
    /// Grava os itens no destino pelo mesmo lote do modo console (BatchRecovery): cada item selecionado
    /// termina registrado, colisões seguem a política escolhida e um relatório .txt vai para o destino.
    /// Cancelar interrompe o arquivo atual (o parcial é apagado) e marca o resto como não processado.
    /// </summary>
    public Task<BatchReport> RecoverAsync(List<RecoveryJob> jobs, string destination, bool samePartition, ConflictPolicy policy,
        IProgress<RecoveryProgressInfo> progress, CancellationToken ct) => Task.Run(() =>
    {
        int lastPct = -1;
        int lastIndex = -1;
        BatchReport report = BatchRecovery.Run(Recoverer, jobs, destination, samePartition, policy, ct, p =>
        {
            double fraction = p.FileTotal == 0 ? 1 : (double)p.FileDone / p.FileTotal;
            int pct = (int)(((p.Index - 1) + fraction) * 1000 / Math.Max(1, p.Count));
            if (pct == lastPct && p.Index == lastIndex) return;
            lastPct = pct;
            lastIndex = p.Index;
            progress.Report(new RecoveryProgressInfo(p.Index, p.Count,
                p.Preloading ? $"Lendo para a memória: {p.Name}" : p.Name, pct / 10.0));
        });
        if (report.WroteToSource) Stale = true;
        return report;
    }, CancellationToken.None);

    public void Dispose() => _reader.Dispose();
}
