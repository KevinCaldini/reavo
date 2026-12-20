using System.Globalization;

namespace RecuperadorDisco;

/// <summary>Fluxo de volumes NTFS: leitura da MFT, lista de apagados e carving de reserva.</summary>
internal static partial class Program
{
    private static DriveAction ProcessNtfsDrive(char letter, Win32VolumeReader reader, byte[] bootData)
    {
        if (!NtfsBootSector.TryParse(bootData, out NtfsBootSector? parsed, out string error) || parsed is null)
        {
            ConsoleUi.WriteLine($"A unidade {letter}: parece NTFS, mas não pode ser analisada: {error}", ConsoleColor.Red);
            return DriveAction.ChangeDrive;
        }
        NtfsBootSector boot = parsed;
        reader.SetSectorSize(boot.BytesPerSector);

        PrintNtfsSummary(letter, boot);

        NtfsScanResult? scan = RunNtfsScan(reader, boot);
        if (scan is null) return DriveAction.ChangeDrive;

        var recoverer = new NtfsRecoverer(reader, boot);
        DeepScanResult? deep = null;

        while (true)
        {
            ConsoleUi.WriteLine();
            ConsoleUi.WriteLine($"O que deseja fazer com a unidade {letter}: (NTFS)?", ConsoleColor.White);
            ConsoleUi.WriteLine("  [1] Ver e recuperar arquivos apagados da MFT");
            ConsoleUi.WriteLine("  [2] Varredura profunda por assinatura (File Carving – quando a MFT já foi reutilizada)");
            ConsoleUi.WriteLine("  [3] Trocar unidade");
            ConsoleUi.WriteLine("  [4] Sair");
            if (deep is not null)
                ConsoleUi.WriteLine("  [5] Ver de novo os resultados da última varredura profunda");

            string? choice = ConsoleUi.Prompt("Opção: ");
            if (choice is null) return DriveAction.Exit;

            bool wroteToSource = false;
            switch (choice.Trim())
            {
                case "1":
                    wroteToSource = NtfsRecoveryFlow(scan, recoverer, letter);
                    break;
                case "2":
                    deep = RunNtfsDeepScan(reader, boot, scan);
                    wroteToSource = DeepResultsMenu(deep, recoverer, letter);
                    break;
                case "3":
                    return DriveAction.ChangeDrive;
                case "4":
                    return DriveAction.Exit;
                case "5" when deep is not null:
                    PrintDeepSummary(deep);
                    wroteToSource = DeepResultsMenu(deep, recoverer, letter);
                    break;
                default:
                    ConsoleUi.WriteLine("Opção inválida.", ConsoleColor.Yellow);
                    break;
            }

            if (wroteToSource)
            {
                ConsoleUi.WriteLine();
                ConsoleUi.WriteLine("Como houve gravação na própria unidade de origem, a MFT será lida de novo para atualizar os status.", ConsoleColor.Yellow);
                if (deep is not null)
                    ConsoleUi.WriteLine("Os resultados da varredura profunda foram descartados, porque a unidade foi alterada.", ConsoleColor.Yellow);
                deep = null;
                scan = RunNtfsScan(reader, boot);
                if (scan is null) return DriveAction.ChangeDrive;
            }
        }
    }

    private static void PrintNtfsSummary(char letter, NtfsBootSector b)
    {
        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine($"Volume NTFS válido em {letter}:", ConsoleColor.Green);
        void Row(string label, string value) => ConsoleUi.WriteLine($"  {label,-32} {value}");

        Row("Número de série:", $"{b.VolumeSerialNumber >> 32:X8}-{b.VolumeSerialNumber & 0xFFFFFFFF:X8}");
        Row("Bytes por setor:", $"{b.BytesPerSector:N0}");
        Row("Setores por cluster:", $"{b.SectorsPerCluster:N0}");
        Row("Tamanho do cluster:", $"{ConsoleUi.FormatSize(b.ClusterSizeBytes)} ({b.ClusterSizeBytes:N0} bytes)");
        Row("Total de setores:", $"{b.TotalSectors:N0} ({ConsoleUi.FormatSize(b.VolumeSizeBytes)})");
        Row("Total de clusters:", $"{b.TotalClusters:N0}");
        Row("Cluster (LCN) da $MFT:", $"{b.MftClusterLcn:N0} (byte {b.MftStartByte:N0})");
        Row("Cluster (LCN) da $MFTMirr:", $"{b.MftMirrClusterLcn:N0}");
        Row("Tamanho do registro da MFT:", $"{b.MftRecordSize:N0} bytes");
        ConsoleUi.WriteLine();
    }

    private static NtfsScanResult? RunNtfsScan(Win32VolumeReader reader, NtfsBootSector boot)
    {
        ConsoleUi.WriteLine("Lendo a MFT e procurando arquivos apagados...", ConsoleColor.Cyan);
        ConsoleUi.WriteLine("Pressione Ctrl+C para parar: o que já foi lido continua disponível.", ConsoleColor.DarkGray);

        var cts = new CancellationTokenSource();
        _activeScan = cts;
        NtfsScanResult result;
        try
        {
            result = new NtfsScanner(reader, boot).Scan(cts.Token, p =>
            {
                double percent = p.TotalRecords == 0 ? 100 : p.RecordsRead * 100.0 / p.TotalRecords;
                ConsoleUi.ProgressLine(
                    $"  {percent.ToString("0.0", ConsoleUi.PtBr)}% | registros {p.RecordsRead:N0} de {p.TotalRecords:N0} | " +
                    $"{p.MegabytesPerSecond.ToString("0.0", ConsoleUi.PtBr)} MB/s | apagados: {p.DeletedFiles:N0}");
            });
        }
        catch (IOException ex)
        {
            ConsoleUi.ClearProgressLine();
            ConsoleUi.WriteLine($"A leitura da MFT foi interrompida: {ex.Message}", ConsoleColor.Red);
            return null;
        }
        finally
        {
            _activeScan = null;
            cts.Dispose();
            ConsoleUi.ClearProgressLine();
        }

        string elapsed = result.Elapsed.ToString(result.Elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture);
        if (result.Cancelled)
            ConsoleUi.WriteLine($"Leitura interrompida pelo usuário após {elapsed}. A lista abaixo é parcial.", ConsoleColor.Yellow);
        else if (result.StopReason is not null)
            ConsoleUi.WriteLine($"Leitura interrompida após {elapsed}: {result.StopReason} A lista abaixo é parcial.", ConsoleColor.Red);
        else
            ConsoleUi.WriteLine($"MFT lida em {elapsed}.", ConsoleColor.Green);

        ConsoleUi.WriteLine(
            $"  $MFT: {ConsoleUi.FormatSize(result.MftSizeBytes)} em {result.MftFragments} trecho(s), " +
            $"cerca de {result.TotalRecords:N0} registros ({result.RecordsRead:N0} lidos)" +
            (result.MftRunListFromRecord0 ? "." : " (estimado: registro 0 ilegível)."));
        ConsoleUi.WriteLine($"  Em uso: {result.InUseFiles:N0} arquivo(s) e {result.InUseDirectories:N0} pasta(s).");
        if (result.BadRecords > 0)
            ConsoleUi.WriteLine($"  Registros danificados ou ilegíveis ignorados: {result.BadRecords:N0}.", ConsoleColor.Yellow);

        var files = result.DeletedFiles;
        int recoverable = files.Count(f => f.Status.IsRecoverable());
        ConsoleUi.WriteLine(
            $"Arquivos apagados encontrados: {files.Count:N0} ({recoverable:N0} com dados recuperáveis).",
            files.Count > 0 ? ConsoleColor.Green : ConsoleColor.Yellow);
        if (files.Count > 0)
        {
            ConsoleUi.WriteLine(
                $"  Residentes: {Count(NtfsRecoveryStatus.Resident):N0} | contíguos: {Count(NtfsRecoveryStatus.Contiguous):N0} | " +
                $"fragmentados: {Count(NtfsRecoveryStatus.Fragmented):N0} | possível sobrescrita: {Count(NtfsRecoveryStatus.PossibleOverwrite):N0} | " +
                $"sem data runs: {Count(NtfsRecoveryStatus.NoRuns):N0}",
                ConsoleColor.DarkGray);
        }
        if (result.DeletedDirectories > 0)
            ConsoleUi.WriteLine($"Pastas apagadas encontradas: {result.DeletedDirectories:N0} (os arquivos delas aparecem na lista com o caminho original).");

        foreach (string w in result.Warnings)
            ConsoleUi.WriteLine($"  • {w}", ConsoleColor.Yellow);
        return result;

        int Count(NtfsRecoveryStatus s) => files.Count(f => f.Status == s);
    }

    private static DeepScanResult RunNtfsDeepScan(Win32VolumeReader reader, NtfsBootSector boot, NtfsScanResult scan)
    {
        bool freeOnly = scan.Bitmap is not null;
        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine(freeOnly
                ? "Varredura profunda no espaço livre (clusters marcados como livres no $Bitmap)."
                : "Varredura profunda no volume inteiro (o $Bitmap não pôde ser lido).",
            ConsoleColor.Cyan);
        ConsoleUi.WriteLine("Procurando fotos, PDFs, vídeos e documentos pela assinatura, mesmo sem registro na MFT.");
        if (boot.ExceedsCarvingRange)
            ConsoleUi.WriteLine("Observação: o volume tem mais clusters do que a varredura consegue numerar; só o início dele será percorrido.", ConsoleColor.Yellow);
        ConsoleUi.WriteLine("Pressione Ctrl+C a qualquer momento para parar: tudo o que já foi encontrado continua disponível.", ConsoleColor.DarkGray);
        ConsoleUi.WriteLine();

        // Início (LCN) de cada arquivo já listado pela MFT, para marcar o achado como "já no índice".
        var known = new Dictionary<uint, string>();
        foreach (NtfsDeletedFile f in scan.DeletedFiles)
            if (f.FirstLcn is long lcn && lcn <= uint.MaxValue) known.TryAdd((uint)lcn, f.FullPath);

        return ExecuteDeepScan(DeepScanEngine.ForNtfs(reader, boot, scan.Bitmap, known), fullArea: !freeOnly);
    }

    // ------------------------------------------------------------------
    // Lista de apagados da MFT
    // ------------------------------------------------------------------

    private static bool NtfsRecoveryFlow(NtfsScanResult scan, NtfsRecoverer recoverer, char letter)
    {
        if (scan.DeletedFiles.Count == 0)
        {
            ConsoleUi.WriteLine("Nenhum arquivo apagado foi encontrado na MFT. Experimente a varredura por assinatura (opção 2).", ConsoleColor.Yellow);
            return false;
        }

        List<NtfsDeletedFile> view = scan.DeletedFiles;
        string? filter = null;
        int page = 0;

        while (true)
        {
            int pages = Math.Max(1, (view.Count + PageSize - 1) / PageSize);
            page = Math.Clamp(page, 0, pages - 1);
            PrintNtfsPage(view, page, filter, scan.DeletedFiles.Count);

            ConsoleUi.WriteLine(
                "Números/intervalos (1,3,5-8) escolhem, T = todos os recuperáveis da lista, ENTER ou L = próxima página, " +
                "A = página anterior, B = buscar por nome/pasta/extensão, S = voltar ao menu.",
                ConsoleColor.DarkGray);
            string? input = ConsoleUi.Prompt($"Página {page + 1}/{pages}. Seleção: ");
            if (input is null) return false;
            input = input.Trim();
            string upper = input.ToUpperInvariant();

            if (input.Length == 0 || upper == "L") { page = (page + 1) % pages; continue; }
            if (upper == "A") { page = (page - 1 + pages) % pages; continue; }
            if (upper is "S" or "SAIR") return false;
            if (upper == "B")
            {
                string? term = ConsoleUi.Prompt("Buscar (ex.: .jpg, fotos, relatorio) ou ENTER para limpar o filtro: ")?.Trim();
                filter = string.IsNullOrEmpty(term) ? null : term;
                view = filter is null
                    ? scan.DeletedFiles
                    : scan.DeletedFiles.Where(f => f.FullPath.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
                page = 0;
                if (view.Count == 0)
                {
                    ConsoleUi.WriteLine("Nada encontrado com esse termo; o filtro foi limpo.", ConsoleColor.Yellow);
                    view = scan.DeletedFiles;
                    filter = null;
                }
                continue;
            }

            List<NtfsDeletedFile> chosen;
            if (upper == "T")
            {
                chosen = view.Where(f => f.Status.IsRecoverable()).ToList();
                if (chosen.Count == 0)
                {
                    ConsoleUi.WriteLine("Nenhum arquivo da lista tem dados recuperáveis.", ConsoleColor.Yellow);
                    continue;
                }
            }
            else
            {
                if (!TryParseSelection(input, view.Count, out SortedSet<int> indices, out string error))
                {
                    ConsoleUi.WriteLine(error, ConsoleColor.Yellow);
                    continue;
                }
                chosen = new List<NtfsDeletedFile>();
                foreach (int idx in indices)
                {
                    NtfsDeletedFile f = view[idx - 1];
                    if (!f.Status.IsSelectable())
                    {
                        ConsoleUi.WriteLine($"  Nº {idx} ({f.Name}) será ignorado: {f.Status.ToDisplayText()}.", ConsoleColor.Yellow);
                        continue;
                    }
                    chosen.Add(f);
                }
                if (chosen.Count == 0)
                {
                    ConsoleUi.WriteLine("Nenhum dos itens escolhidos pode ser recuperado. Escolha outros números.", ConsoleColor.Yellow);
                    continue;
                }
            }

            long total = chosen.Sum(f => f.FileSize);
            ConsoleUi.WriteLine($"Selecionados: {chosen.Count:N0} arquivo(s), {ConsoleUi.FormatSize(total)}.", ConsoleColor.Cyan);
            if (chosen.Any(f => f.Status == NtfsRecoveryStatus.Fragmented))
                ConsoleUi.WriteLine("Alguns arquivos são fragmentados: eles serão lidos trecho a trecho, na ordem registrada na MFT.", ConsoleColor.DarkGray);

            bool wrote = RunRecovery(recoverer, letter, dest => chosen.Select(f => RecoveryJob.ForNtfs(f, NtfsTargetFolder(dest, f))).ToList());
            if (wrote) return true;

            ConsoleUi.WriteLine();
            if (!ConsoleUi.AskYesNo("Deseja recuperar mais arquivos da MFT? (S/N): ")) return false;
        }
    }

    /// <summary>Recria a estrutura de pastas original dentro do destino (cada nome é limpo separadamente).</summary>
    private static string NtfsTargetFolder(string destination, NtfsDeletedFile f)
    {
        string folder = destination;
        foreach (string part in f.FolderPath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            folder = Path.Combine(folder, Fat32Recoverer.SanitizeFileName(part));
        return folder;
    }

    private static void PrintNtfsPage(List<NtfsDeletedFile> files, int page, string? filter, int totalCount)
    {
        int width = ConsoleUi.WindowWidth();
        int idxW = Math.Max(3, files.Count.ToString(CultureInfo.InvariantCulture).Length);
        const int sizeW = 9, dateW = 16, fragW = 6;
        int statusW = 29;
        int nameW = Math.Clamp(width - 1 - (idxW + sizeW + dateW + fragW + statusW + 5), 20, 80);

        ConsoleUi.WriteLine();
        if (filter is not null)
            ConsoleUi.WriteLine($"Filtro \"{filter}\": {files.Count:N0} de {totalCount:N0} arquivo(s).", ConsoleColor.Cyan);
        string header =
            $"{"Nº".PadLeft(idxW)} {"Caminho".PadRight(nameW)} {"Tamanho".PadLeft(sizeW)} {"Trechos".PadLeft(fragW)} " +
            $"{"Modificado".PadRight(dateW)} Status";
        ConsoleUi.WriteLine(header, ConsoleColor.White);
        ConsoleUi.WriteLine(new string('─', Math.Min(width - 1, header.Length + statusW - 6)), ConsoleColor.DarkGray);

        int start = page * PageSize;
        int end = Math.Min(files.Count, start + PageSize);
        for (int i = start; i < end; i++)
        {
            NtfsDeletedFile f = files[i];
            string date = f.Modified?.ToString("dd/MM/yyyy HH:mm", ConsoleUi.PtBr) ?? "—";
            string frags = f.ResidentData is not null ? "MFT" : f.FragmentCount.ToString(CultureInfo.InvariantCulture);
            ConsoleUi.Write(
                $"{(i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(idxW)} " +
                $"{ConsoleUi.Truncate(f.FullPath, nameW).PadRight(nameW)} " +
                $"{ConsoleUi.FormatSize(f.FileSize).PadLeft(sizeW)} {frags.PadLeft(fragW)} {date.PadRight(dateW)} ");
            ConsoleUi.WriteLine(f.Status.ToDisplayText(), NtfsStatusColor(f.Status));
        }
        ConsoleUi.WriteLine();
    }

    private static ConsoleColor NtfsStatusColor(NtfsRecoveryStatus s) => s switch
    {
        NtfsRecoveryStatus.Resident or NtfsRecoveryStatus.Contiguous => ConsoleColor.Green,
        NtfsRecoveryStatus.Fragmented => ConsoleColor.DarkGreen,
        NtfsRecoveryStatus.PossibleOverwrite or NtfsRecoveryStatus.Compressed => ConsoleColor.Yellow,
        NtfsRecoveryStatus.Encrypted => ConsoleColor.Red,
        _ => ConsoleColor.DarkGray
    };
}
