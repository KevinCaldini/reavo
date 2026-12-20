using System.Globalization;
using System.Security.Principal;
using System.Text;

namespace RecuperadorDisco;

internal static partial class Program
{
    private const string ConfirmationPhrase = "SIM, ASSUMO O RISCO";

    /// <summary>Varredura em andamento que o Ctrl+C deve interromper (null quando não há nenhuma).</summary>
    private static volatile CancellationTokenSource? _activeScan;

    private enum DriveAction
    {
        ChangeDrive,
        Exit
    }

    /// <summary>Modo console (RecuperadorDisco.exe --cli). A interface gráfica é o padrão.</summary>
    internal static int RunConsole()
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { }
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        CultureInfo.CurrentCulture = ConsoleUi.PtBr;
        CultureInfo.CurrentUICulture = ConsoleUi.PtBr;
        try { Console.Title = "Reavo"; } catch (Exception) { }
        Console.CancelKeyPress += OnCancelKeyPress;

        try
        {
            return Run();
        }
        catch (Exception ex)
        {
            ConsoleUi.WriteLine();
            ConsoleUi.WriteLine($"Ocorreu um erro inesperado: {ex.Message}", ConsoleColor.Red);
            PauseBeforeExit();
            return 1;
        }
    }

    /// <summary>Durante a varredura profunda, Ctrl+C só interrompe a varredura (os achados são mantidos).</summary>
    private static void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        CancellationTokenSource? scan = _activeScan;
        if (scan is null) return;
        e.Cancel = true;
        try { scan.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static int Run()
    {
        PrintBanner();

        if (!IsAdministrator())
        {
            ConsoleUi.WriteLine("É preciso executar o Reavo como Administrador.", ConsoleColor.Red);
            ConsoleUi.WriteLine("O Windows só permite a leitura direta do pendrive/cartão (mesmo somente leitura) com privilégios elevados.");
            ConsoleUi.WriteLine();
            ConsoleUi.WriteLine("Como fazer:");
            ConsoleUi.WriteLine("  • Clique com o botão direito no Reavo.exe e escolha \"Executar como administrador\"; ou");
            ConsoleUi.WriteLine("  • Abra o Terminal como Administrador e execute o programa a partir dele.");
            PauseBeforeExit();
            return 1;
        }

        while (true)
        {
            ListDrives();
            char? letter = AskSourceDrive();
            if (letter is null) break;

            if (ProcessDrive(letter.Value) == DriveAction.Exit) break;
            ConsoleUi.WriteLine();
        }

        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine("Até logo!", ConsoleColor.Cyan);
        return 0;
    }

    // ------------------------------------------------------------------
    // Etapas do fluxo
    // ------------------------------------------------------------------

    private static void PrintBanner()
    {
        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine("  Reavo – recuperação de arquivos apagados em FAT32 e NTFS", ConsoleColor.Cyan);
        ConsoleUi.WriteLine("  A unidade de origem é aberta somente para leitura: nenhum byte dela é alterado.", ConsoleColor.DarkGray);
        ConsoleUi.WriteLine();
    }

    private static bool IsAdministrator()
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

    private static void ListDrives()
    {
        ConsoleUi.WriteLine("Unidades disponíveis:", ConsoleColor.White);
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConsoleUi.WriteLine($"  Não foi possível listar as unidades: {ex.Message}", ConsoleColor.Yellow);
            return;
        }

        foreach (DriveInfo d in drives)
        {
            string letter = d.Name.Length >= 2 ? d.Name[..2] : d.Name;
            string type = d.DriveType switch
            {
                DriveType.Removable => "Removível",
                DriveType.Fixed => "Fixo",
                DriveType.Network => "Rede",
                DriveType.CDRom => "CD/DVD",
                DriveType.Ram => "RAM",
                _ => "Outro"
            };

            try
            {
                if (!d.IsReady)
                {
                    ConsoleUi.WriteLine($"  {letter}  {type,-10} (não está pronta)", ConsoleColor.DarkGray);
                    continue;
                }
                string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "(sem rótulo)" : d.VolumeLabel;
                string fs = d.DriveFormat;
                double gb = d.TotalSize / 1024d / 1024d / 1024d;
                bool isFat32 = fs.Equals("FAT32", StringComparison.OrdinalIgnoreCase) || fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
                ConsoleUi.WriteLine(
                    $"  {letter}  {type,-10} {ConsoleUi.Truncate(label, 22),-22} {fs,-6} {gb,8:N2} GB",
                    isFat32 ? ConsoleColor.Green : null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConsoleUi.WriteLine($"  {letter}  {type,-10} (indisponível: {ex.Message})", ConsoleColor.DarkGray);
            }
        }
        ConsoleUi.WriteLine("  (unidades FAT32 e NTFS, que podem ser analisadas, aparecem em verde)", ConsoleColor.DarkGray);
        ConsoleUi.WriteLine();
    }

    private static char? AskSourceDrive()
    {
        while (true)
        {
            string? input = ConsoleUi.Prompt("Letra da unidade de origem (ex.: E) ou SAIR para encerrar: ");
            if (input is null) return null;
            input = input.Trim();
            if (input.Length == 0) continue;
            if (input.Equals("SAIR", StringComparison.OrdinalIgnoreCase)) return null;

            char? letter = Win32VolumeReader.NormalizeDriveLetter(input);
            if (letter is null)
            {
                ConsoleUi.WriteLine("Letra de unidade inválida. Digite apenas a letra, como E, E: ou E:\\.", ConsoleColor.Yellow);
                continue;
            }
            return letter;
        }
    }

    private static DriveAction ProcessDrive(char letter)
    {
        Win32VolumeReader reader;
        try
        {
            reader = Win32VolumeReader.Open(letter);
        }
        catch (VolumeAccessException ex)
        {
            ConsoleUi.WriteLine(ex.Message, ConsoleColor.Red);
            return DriveAction.ChangeDrive;
        }

        using (reader)
        {
            Fat32BootSector bpb;
            try
            {
                byte[] boot = reader.ReadBootRegion();
                if (NtfsBootSector.LooksLikeNtfs(boot))
                    return ProcessNtfsDrive(letter, reader, boot);
                if (!Fat32BootSector.TryParse(boot, out Fat32BootSector? parsed, out string error) || parsed is null)
                {
                    ConsoleUi.WriteLine($"A unidade {letter}: não pode ser analisada: {error}", ConsoleColor.Red);
                    return DriveAction.ChangeDrive;
                }
                bpb = parsed;
                reader.SetSectorSize(bpb.BytesPerSector);
            }
            catch (IOException ex)
            {
                ConsoleUi.WriteLine(ex.Message, ConsoleColor.Red);
                return DriveAction.ChangeDrive;
            }

            PrintBpbSummary(letter, bpb);

            ScanResult? scan = RunScan(reader, bpb);
            if (scan is null) return DriveAction.ChangeDrive;

            var recoverer = new Fat32Recoverer(reader, bpb);
            DeepScanResult? deep = null;

            while (true)
            {
                PrintMainMenu(letter, deep is not null);
                string? choice = ConsoleUi.Prompt("Opção: ");
                if (choice is null) return DriveAction.Exit;

                bool wroteToSource = false;
                switch (choice.Trim())
                {
                    case "1":
                        wroteToSource = IndexRecoveryFlow(scan, recoverer, letter);
                        break;
                    case "2":
                    case "3":
                        deep = RunDeepScan(reader, bpb, scan, fullArea: choice.Trim() == "3");
                        wroteToSource = DeepResultsMenu(deep, recoverer, letter);
                        break;
                    case "4":
                        return DriveAction.ChangeDrive;
                    case "5":
                        return DriveAction.Exit;
                    case "6" when deep is not null:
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
                    ConsoleUi.WriteLine("Como houve gravação na própria unidade de origem, a análise rápida será refeita para atualizar os status.", ConsoleColor.Yellow);
                    if (deep is not null)
                        ConsoleUi.WriteLine("Os resultados da varredura profunda foram descartados, porque a unidade foi alterada.", ConsoleColor.Yellow);
                    deep = null;
                    scan = RunScan(reader, bpb);
                    if (scan is null) return DriveAction.ChangeDrive;
                    recoverer = new Fat32Recoverer(reader, bpb);
                }
            }
        }
    }

    private static void PrintMainMenu(char letter, bool hasDeepResults)
    {
        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine($"O que deseja fazer com a unidade {letter}:?", ConsoleColor.White);
        ConsoleUi.WriteLine("  [1] Ver e recuperar arquivos do índice (varredura rápida)");
        ConsoleUi.WriteLine("  [2] Varredura profunda no espaço livre (pastas órfãs + fotos, PDFs, vídeos e docs por assinatura)");
        ConsoleUi.WriteLine("  [3] Varredura profunda em TODA a área de dados (ignora o mapa da FAT; mais completa e mais demorada)");
        ConsoleUi.WriteLine("  [4] Trocar unidade");
        ConsoleUi.WriteLine("  [5] Sair");
        if (hasDeepResults)
            ConsoleUi.WriteLine("  [6] Ver de novo os resultados da última varredura profunda");
    }

    private static bool IndexRecoveryFlow(ScanResult scan, Fat32Recoverer recoverer, char letter)
    {
        if (scan.DeletedFiles.Count == 0)
        {
            ConsoleUi.WriteLine("Nenhum arquivo apagado foi encontrado no índice. Experimente a varredura profunda (opção 2).", ConsoleColor.Yellow);
            return false;
        }

        while (true)
        {
            PrintReconstructionSummary(scan.DeletedFiles);
            PrintTable(scan.DeletedFiles);

            List<DeletedFileEntry>? selection = AskSelection(scan.DeletedFiles);
            if (selection is null) return false;

            bool wrote = RunRecovery(recoverer, letter,
                dest => selection.Select(f => RecoveryJob.ForEntry(f, dest)).ToList());
            if (wrote) return true;

            ConsoleUi.WriteLine();
            if (!ConsoleUi.AskYesNo("Deseja recuperar mais arquivos do índice? (S/N): ")) return false;
        }
    }

    private static void PrintBpbSummary(char letter, Fat32BootSector b)
    {
        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine($"Volume FAT32 válido em {letter}:", ConsoleColor.Green);
        void Row(string label, string value) => ConsoleUi.WriteLine($"  {label,-32} {value}");

        Row("Sistema de arquivos (BPB):", string.IsNullOrEmpty(b.FileSystemType) ? "—" : b.FileSystemType);
        Row("Rótulo no setor de boot:", string.IsNullOrEmpty(b.VolumeLabel) ? "—" : b.VolumeLabel);
        Row("Número de série:", $"{b.VolumeSerial >> 16:X4}-{b.VolumeSerial & 0xFFFF:X4}");
        Row("Bytes por setor:", $"{b.BytesPerSector:N0}");
        Row("Setores por cluster:", $"{b.SectorsPerCluster:N0}");
        Row("Tamanho do cluster:", $"{ConsoleUi.FormatSize(b.ClusterSizeBytes)} ({b.ClusterSizeBytes:N0} bytes)");
        Row("Setores reservados:", $"{b.ReservedSectors:N0}");
        Row("Número de FATs:", $"{b.NumberOfFats}");
        Row("Setores por FAT:", $"{b.SectorsPerFat32:N0} ({ConsoleUi.FormatSize(b.FatSizeBytes)})");
        Row("Total de setores:", $"{b.TotalSectors32:N0} ({ConsoleUi.FormatSize(b.VolumeSizeBytes)})");
        Row("Cluster da pasta raiz:", $"{b.RootCluster:N0}");
        Row("Início da FAT (byte):", $"{b.FatStartByte:N0}");
        Row("Início da área de dados (byte):", $"{b.DataStartByte:N0} (setor {b.DataStartSector:N0})");
        Row("Total de clusters de dados:", $"{b.TotalClusters:N0}");
        ConsoleUi.WriteLine();
    }

    private static ScanResult? RunScan(Win32VolumeReader reader, Fat32BootSector bpb)
    {
        ConsoleUi.WriteLine("Analisando pastas e procurando arquivos apagados...", ConsoleColor.Cyan);
        var scanner = new Fat32Scanner(reader, bpb);
        int dirs = 0;
        scanner.OnDirectory = path =>
        {
            dirs++;
            if (dirs % 5 == 1) ConsoleUi.ProgressLine($"  Pasta: {path}");
        };
        scanner.OnReconstructProgress = (done, total) =>
        {
            if (done % 10 == 1 || done == total)
                ConsoleUi.ProgressLine($"  Conferindo o cluster inicial dos arquivos apagados: {done:N0} de {total:N0}");
        };

        ScanResult result;
        try
        {
            result = scanner.Scan();
        }
        catch (IOException ex)
        {
            ConsoleUi.ClearProgressLine();
            ConsoleUi.WriteLine($"A análise foi interrompida: {ex.Message}", ConsoleColor.Red);
            return null;
        }
        ConsoleUi.ClearProgressLine();

        int recoverable = result.DeletedFiles.Count(f => f.Status.IsRecoverable());
        ConsoleUi.WriteLine($"Análise concluída: {result.ActiveDirectories:N0} pasta(s) e {result.ActiveFiles:N0} arquivo(s) ativos percorridos.");
        ConsoleUi.WriteLine($"Arquivos apagados encontrados: {result.DeletedFiles.Count:N0} ({recoverable:N0} com dados recuperáveis).",
            result.DeletedFiles.Count > 0 ? ConsoleColor.Green : ConsoleColor.Yellow);
        if (result.DeletedFoldersFound > 0)
            ConsoleUi.WriteLine($"Pastas apagadas encontradas: {result.DeletedFoldersFound:N0} ({result.DeletedFoldersScanned:N0} ainda legíveis e analisadas).");

        if (result.Warnings.Count > 0)
        {
            ConsoleUi.WriteLine($"{result.Warnings.Count} aviso(s) durante a análise:", ConsoleColor.Yellow);
            foreach (string w in result.Warnings.Take(10))
                ConsoleUi.WriteLine($"  • {w}", ConsoleColor.Yellow);
            if (result.Warnings.Count > 10)
                ConsoleUi.WriteLine($"  … e mais {result.Warnings.Count - 10}.", ConsoleColor.Yellow);
        }

        PrintDeletedFolderDiagnostics(result);
        return result;
    }

    private static void PrintDeletedFolderDiagnostics(ScanResult result)
    {
        if (result.DeletedFolders.Count == 0) return;

        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine("Diagnóstico das pastas apagadas:", ConsoleColor.White);
        int i = 0;
        foreach (DeletedFolderDiagnostic d in result.DeletedFolders)
        {
            i++;
            string date = d.Modified?.ToString("dd/MM/yyyy HH:mm", ConsoleUi.PtBr) ?? "—";
            ConsoleUi.WriteLine($"  {i}. {d.FullPath}");
            ConsoleUi.WriteLine(
                $"     Cluster {d.FirstCluster:N0}  (HI 0x{d.ClusterHigh:X4}, LO 0x{d.ClusterLow:X4})  Modificada: {date}",
                ConsoleColor.DarkGray);
            ConsoleUi.WriteLine($"     {d.OutcomeText}", d.WasScanned ? ConsoleColor.Green : ConsoleColor.Yellow);
            if (d.Note is not null)
                ConsoleUi.WriteLine($"     {d.Note}", ConsoleColor.DarkGray);
        }
        if (result.DeletedFolders.Any(d => !d.WasScanned))
            ConsoleUi.WriteLine("  Para procurar o conteúdo das pastas ilegíveis, use a varredura profunda (opção 2 ou 3).", ConsoleColor.Cyan);
    }

    private static void PrintReconstructionSummary(List<DeletedFileEntry> files)
    {
        int fixedCount = files.Count(f => f.ReconstructedFirstCluster is not null &&
            f.ClusterReconstruction is ClusterReconstructionStatus.ReconstruidoConfirmado or ClusterReconstructionStatus.ReconstruidoProximoDaPasta);
        int bad = files.Count(f => f.HasVerificationProblem);
        int estimated = files.Count(f => f.ClusterReconstruction == ClusterReconstructionStatus.EstimadoPelaPasta);

        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine(
            $"Reconstrução de clusters (FstClusHI): {fixedCount:N0} arquivo(s) corrigido(s) automaticamente, " +
            $"{bad:N0} com assinatura inválida/não localizada.",
            bad > 0 ? ConsoleColor.Yellow : ConsoleColor.Green);
        if (estimated > 0)
            ConsoleUi.WriteLine($"  {estimated:N0} arquivo(s) sem assinatura conhecida tiveram o cluster estimado pela pasta (não verificável).", ConsoleColor.DarkGray);
        if (fixedCount + bad + estimated > 0)
            ConsoleUi.WriteLine("  Digite R na seleção para ver o mapeamento HI/LO → cluster reconstruído.", ConsoleColor.DarkGray);
    }

    private static void PrintTable(List<DeletedFileEntry> files)
    {
        int width = ConsoleUi.WindowWidth();
        int idxW = Math.Max(3, files.Count.ToString(CultureInfo.InvariantCulture).Length);
        const int sizeW = 9, clusterW = 10, dateW = 16;
        int statusW = files.Max(f => f.Status.ToDisplayText().Length);
        int verifyW = files.Max(f => f.VerificationText.Length);
        int folderW = Math.Clamp(files.Max(f => f.FolderPath.Length), 6, 22);
        int fixedW = idxW + sizeW + clusterW + dateW + statusW + verifyW + folderW + 8;
        int nameW = Math.Clamp(width - 1 - fixedW, 14, 48);

        ConsoleUi.WriteLine();
        string header =
            $"{"Nº".PadLeft(idxW)} {"Nome".PadRight(nameW)} {"Pasta".PadRight(folderW)} {"Tamanho".PadLeft(sizeW)} " +
            $"{"Cluster".PadLeft(clusterW)} {"Modificado".PadRight(dateW)} {"Status".PadRight(statusW)}  Verificação";
        ConsoleUi.WriteLine(header, ConsoleColor.White);
        ConsoleUi.WriteLine(new string('─', Math.Min(width - 1, header.Length + verifyW - 11)), ConsoleColor.DarkGray);

        for (int i = 0; i < files.Count; i++)
        {
            DeletedFileEntry f = files[i];
            string date = f.Modified?.ToString("dd/MM/yyyy HH:mm", ConsoleUi.PtBr) ?? "—";
            string cluster = f.FirstCluster.ToString(CultureInfo.InvariantCulture) + (f.ReconstructedFirstCluster is not null ? "*" : "");
            string line =
                $"{(i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(idxW)} " +
                $"{ConsoleUi.Truncate(f.DisplayName, nameW).PadRight(nameW)} " +
                $"{ConsoleUi.Truncate(f.FolderPath, folderW).PadRight(folderW)} " +
                $"{ConsoleUi.FormatSize(f.FileSize).PadLeft(sizeW)} " +
                $"{cluster.PadLeft(clusterW)} " +
                $"{date.PadRight(dateW)} ";
            ConsoleUi.Write(line);
            ConsoleUi.Write(f.Status.ToDisplayText().PadRight(statusW) + "  ", StatusColor(f.Status));
            ConsoleUi.WriteLine(f.VerificationText, VerificationColor(f.ClusterReconstruction));
        }
        if (files.Any(f => f.ReconstructedFirstCluster is not null))
            ConsoleUi.WriteLine("  * cluster com a parte alta (FstClusHI) reconstruída.", ConsoleColor.DarkGray);
        ConsoleUi.WriteLine();
    }

    private static ConsoleColor VerificationColor(ClusterReconstructionStatus s) => s switch
    {
        ClusterReconstructionStatus.OriginalOK or ClusterReconstructionStatus.ReconstruidoConfirmado => ConsoleColor.Green,
        ClusterReconstructionStatus.ReconstruidoProximoDaPasta => ConsoleColor.DarkGreen,
        ClusterReconstructionStatus.Ambiguo or ClusterReconstructionStatus.NaoEncontrado => ConsoleColor.Yellow,
        _ => ConsoleColor.DarkGray
    };

    /// <summary>Lista o mapeamento HI/LO gravado → cluster usado, para quem quiser conferir a reconstrução.</summary>
    private static void PrintReconstructionDetails(List<DeletedFileEntry> files)
    {
        var rows = files
            .Select((f, i) => (f, i))
            .Where(x => x.f.ClusterReconstruction is not ClusterReconstructionStatus.NaoAplicavel and not ClusterReconstructionStatus.OriginalOK
                        || x.f.ReconstructedFirstCluster is not null)
            .ToList();

        ConsoleUi.WriteLine();
        if (rows.Count == 0)
        {
            ConsoleUi.WriteLine("Todos os arquivos verificáveis já estavam no cluster gravado na entrada; nada foi reconstruído.", ConsoleColor.Green);
            return;
        }

        ConsoleUi.WriteLine("Mapeamento dos clusters (gravado na entrada → usado na recuperação):", ConsoleColor.White);
        foreach (var (f, i) in rows)
        {
            string target = f.ReconstructedFirstCluster is uint r ? $"{r:N0} (HI {r >> 16})" : "mantido";
            ConsoleUi.WriteLine($"  {i + 1}. {f.FullPath}");
            ConsoleUi.WriteLine(
                $"     HI 0x{f.RawClusterHigh:X4}  LO 0x{f.RawClusterLow:X4}  = {f.RawFirstCluster:N0}  →  {target}",
                ConsoleColor.DarkGray);
            ConsoleUi.WriteLine($"     {f.VerificationLongText}", VerificationColor(f.ClusterReconstruction));
            if (f.ReconstructionNote is not null)
                ConsoleUi.WriteLine($"     {f.ReconstructionNote}", ConsoleColor.DarkGray);
        }
        ConsoleUi.WriteLine();
    }

    private static ConsoleColor StatusColor(RecoveryStatus s) => s switch
    {
        RecoveryStatus.SingleClusterOk => ConsoleColor.Green,
        RecoveryStatus.MultiClusterContiguous => ConsoleColor.Green,
        RecoveryStatus.PossibleOverwrite => ConsoleColor.Red,
        _ => ConsoleColor.DarkGray
    };

    private static List<DeletedFileEntry>? AskSelection(List<DeletedFileEntry> files)
    {
        ConsoleUi.WriteLine("Escolha o que recuperar: um número (3), uma lista ou intervalo (1,3,5-8), T = todos os recuperáveis, R = detalhes dos clusters, S = voltar ao menu.");
        while (true)
        {
            string? input = ConsoleUi.Prompt("Seleção: ");
            if (input is null) return null;
            input = input.Trim();
            if (input.Length == 0) continue;

            if (input.Equals("R", StringComparison.OrdinalIgnoreCase) || input.Equals("D", StringComparison.OrdinalIgnoreCase))
            {
                PrintReconstructionDetails(files);
                continue;
            }

            if (input.Equals("S", StringComparison.OrdinalIgnoreCase) || input.Equals("SAIR", StringComparison.OrdinalIgnoreCase))
                return null;

            if (input.Equals("T", StringComparison.OrdinalIgnoreCase))
            {
                var all = files.Where(f => f.Status.IsRecoverable()).ToList();
                if (all.Count == 0)
                {
                    ConsoleUi.WriteLine("Nenhum arquivo da lista tem dados recuperáveis.", ConsoleColor.Yellow);
                    continue;
                }
                return all;
            }

            if (!TryParseSelection(input, files.Count, out SortedSet<int> indices, out string error))
            {
                ConsoleUi.WriteLine(error, ConsoleColor.Yellow);
                continue;
            }

            var chosen = new List<DeletedFileEntry>();
            foreach (int idx in indices)
            {
                DeletedFileEntry f = files[idx - 1];
                if (!f.Status.IsSelectable())
                {
                    ConsoleUi.WriteLine($"  Nº {idx} ({f.DisplayName}) será ignorado: {f.Status.ToDisplayText()}.", ConsoleColor.Yellow);
                    continue;
                }
                chosen.Add(f);
            }

            if (chosen.Count == 0)
            {
                ConsoleUi.WriteLine("Nenhum dos itens escolhidos pode ser recuperado. Escolha outros números.", ConsoleColor.Yellow);
                continue;
            }
            return chosen;
        }
    }

    private static bool TryParseSelection(string input, int max, out SortedSet<int> indices, out string error)
    {
        indices = new SortedSet<int>();
        error = "";
        string[] tokens = input.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in tokens)
        {
            string t = raw.Trim();
            int dash = t.IndexOf('-');
            if (dash > 0)
            {
                if (!int.TryParse(t[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out int a) ||
                    !int.TryParse(t[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int b))
                {
                    error = $"Intervalo inválido: \"{t}\". Use o formato 5-8.";
                    return false;
                }
                if (a > b) (a, b) = (b, a);
                if (a < 1 || b > max)
                {
                    error = $"O intervalo \"{t}\" está fora da lista (1 a {max}).";
                    return false;
                }
                for (int i = a; i <= b; i++) indices.Add(i);
            }
            else
            {
                if (!int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                {
                    error = $"Entrada inválida: \"{t}\". Use números ou intervalos (5-8).";
                    return false;
                }
                if (n < 1 || n > max)
                {
                    error = $"O número {n} está fora da lista (1 a {max}).";
                    return false;
                }
                indices.Add(n);
            }
        }
        if (indices.Count == 0)
        {
            error = "Nenhum número informado.";
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------
    // Destino e gravação (compartilhado entre índice, pastas órfãs e carving)
    // ------------------------------------------------------------------

    /// <summary>
    /// Pergunta o destino, faz todas as verificações de segurança e recupera os itens.
    /// Retorna true se algo foi gravado na própria partição de origem.
    /// </summary>
    private static bool RunRecovery(IFileRecoverer recoverer, char letter, Func<string, List<RecoveryJob>> buildJobs)
    {
        string? destination = AskDestination();
        if (destination is null)
        {
            ConsoleUi.WriteLine("Recuperação cancelada.", ConsoleColor.DarkGray);
            return false;
        }

        DestinationSafetyReport safety;
        try
        {
            safety = DiskSafetyInspector.Evaluate(letter, destination);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            ConsoleUi.WriteLine($"Não foi possível verificar o destino: {ex.Message}", ConsoleColor.Red);
            return false;
        }

        if (!ConfirmDestination(destination, safety))
        {
            ConsoleUi.WriteLine("Recuperação cancelada. Nenhum arquivo foi gravado.", ConsoleColor.DarkGray);
            return false;
        }

        if (!EnsureDirectory(destination)) return false;

        List<RecoveryJob> jobs = buildJobs(destination);
        if (jobs.Count == 0) return false;
        if (!CheckFreeSpace(destination, jobs)) return false;

        bool samePartition = safety.Risk == DestinationRisk.SamePartition;
        int written = RecoverJobs(recoverer, jobs, destination, samePartition);
        return samePartition && written > 0;
    }

    private static string? AskDestination()
    {
        while (true)
        {
            string? input = ConsoleUi.Prompt("Pasta de destino (ex.: C:\\TestesRecuperados) ou ENTER para cancelar: ");
            if (input is null) return null;
            input = input.Trim().Trim('"').Trim();
            if (input.Length == 0) return null;

            if (input.StartsWith(@"\\.\", StringComparison.Ordinal) || input.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                ConsoleUi.WriteLine("Informe uma pasta comum, não um caminho de dispositivo.", ConsoleColor.Yellow);
                continue;
            }
            if (!Path.IsPathFullyQualified(input))
            {
                ConsoleUi.WriteLine("Informe o caminho completo, começando pela letra da unidade (ex.: D:\\Recuperados).", ConsoleColor.Yellow);
                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(input);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                ConsoleUi.WriteLine($"Caminho inválido: {ex.Message}", ConsoleColor.Yellow);
                continue;
            }

            if (full.Contains("\\OneDrive", StringComparison.OrdinalIgnoreCase))
            {
                ConsoleUi.WriteLine("Observação: esta pasta fica dentro do OneDrive. Os arquivos recuperados podem ser enviados para a nuvem,", ConsoleColor.Yellow);
                ConsoleUi.WriteLine("o que ocupa espaço e internet. Se preferir, use uma pasta fora dele, como C:\\TestesRecuperados.", ConsoleColor.Yellow);
            }
            return full;
        }
    }

    private static string DiskList(IReadOnlyList<uint> disks) =>
        disks.Count == 0 ? "desconhecido" : string.Join(", ", disks.Select(d => $"Disco {d}"));

    private static bool ConfirmDestination(string destination, DestinationSafetyReport s)
    {
        ConsoleUi.WriteLine();
        string destDrive = s.DestinationRoot ?? Path.GetPathRoot(destination) ?? destination;

        switch (s.Risk)
        {
            case DestinationRisk.SamePartition:
                ConsoleUi.WriteLine("════════════════════════════  ALERTA  ════════════════════════════", ConsoleColor.Red);
                ConsoleUi.WriteLine($" O destino fica NA MESMA PARTIÇÃO ({s.SourceLetter}:) de onde os arquivos foram apagados.", ConsoleColor.Red);
                ConsoleUi.WriteLine(" Gravar ali pode sobrescrever os próprios dados apagados que você quer recuperar", ConsoleColor.Red);
                ConsoleUi.WriteLine(" e corromper os demais arquivos deste lote, de forma permanente.", ConsoleColor.Red);
                ConsoleUi.WriteLine(" Recomendado: cancele e escolha uma pasta em outro disco ou pendrive.", ConsoleColor.Red);
                ConsoleUi.WriteLine("══════════════════════════════════════════════════════════════════", ConsoleColor.Red);
                ConsoleUi.WriteLine($"Para continuar mesmo assim, digite exatamente: {ConfirmationPhrase}");
                string? answer = ConsoleUi.Prompt("Confirmação (ENTER cancela): ");
                return answer is not null && answer.Trim() == ConfirmationPhrase;

            case DestinationRisk.SameDisk:
                ConsoleUi.WriteLine($"Atenção: {s.SourceLetter}: e {destDrive} ficam no mesmo disco físico ({DiskList(s.SourceDisks)}).", ConsoleColor.Yellow);
                ConsoleUi.WriteLine("São partições diferentes, então os dados apagados não serão sobrescritos diretamente,", ConsoleColor.Yellow);
                ConsoleUi.WriteLine("mas o ideal é salvar em outro disco ou pendrive sempre que possível.", ConsoleColor.Yellow);
                return ConsoleUi.AskYesNo("Continuar mesmo assim? (S/N): ");

            case DestinationRisk.DifferentDisk:
                ConsoleUi.WriteLine(
                    $"Destino seguro: disco físico diferente (origem: {DiskList(s.SourceDisks)}; destino: {DiskList(s.DestinationDisks)}).",
                    ConsoleColor.Green);
                return true;

            default:
                ConsoleUi.WriteLine($"Não foi possível confirmar em qual disco físico fica o destino ({s.Detail}).", ConsoleColor.Yellow);
                ConsoleUi.WriteLine("Confira se ele não está no mesmo pendrive/cartão de origem.", ConsoleColor.Yellow);
                return ConsoleUi.AskYesNo("Continuar? (S/N): ");
        }
    }

    private static bool EnsureDirectory(string destination)
    {
        try
        {
            Directory.CreateDirectory(destination);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ConsoleUi.WriteLine($"Não foi possível criar a pasta de destino: {ex.Message}", ConsoleColor.Red);
            return false;
        }
    }

    private static bool CheckFreeSpace(string destination, List<RecoveryJob> jobs)
    {
        try
        {
            string? root = Path.GetPathRoot(destination);
            if (root is null || root.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            long free = new DriveInfo(root).AvailableFreeSpace;
            long needed = jobs.Sum(j => j.Size);
            if (needed <= free) return true;
            ConsoleUi.WriteLine(
                $"Espaço livre insuficiente no destino: são necessários {ConsoleUi.FormatSize(needed)} e há {ConsoleUi.FormatSize(free)} livres.",
                ConsoleColor.Yellow);
            return ConsoleUi.AskYesNo("Tentar mesmo assim? (S/N): ");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Grava os itens e mostra o relatório. Retorna quantos foram gravados com sucesso.</summary>
    private static int RecoverJobs(IFileRecoverer recoverer, List<RecoveryJob> jobs, string destination, bool samePartition)
    {
        ConsoleUi.WriteLine();
        ConflictPolicy policy = ConflictPolicy.Renomear;
        int conflicts = BatchRecovery.CountConflicts(jobs);
        if (conflicts > 0)
        {
            ConsoleUi.WriteLine($"{conflicts} item(ns) têm o nome igual a um arquivo que já existe no destino ou a outro item deste lote.", ConsoleColor.Yellow);
            ConsoleUi.WriteLine("  [R] Renomear com sufixo (foto_1.jpg) – padrão");
            ConsoleUi.WriteLine("  [P] Pular esses itens (ficam registrados no relatório)");
            string? choice = ConsoleUi.Prompt("Escolha (ENTER = R): ");
            if (choice is not null && choice.Trim().Equals("P", StringComparison.OrdinalIgnoreCase)) policy = ConflictPolicy.Pular;
        }

        long totalBytes = jobs.Sum(j => j.Size);
        if (samePartition && totalBytes <= Fat32Recoverer.RamBufferLimitBytes)
            ConsoleUi.WriteLine($"Mesma partição: lendo {jobs.Count} arquivo(s) ({ConsoleUi.FormatSize(totalBytes)}) para a memória RAM antes de gravar qualquer coisa...", ConsoleColor.Yellow);

        int lastIndex = -1;
        int lastPercent = -1;
        BatchReport report = BatchRecovery.Run(recoverer, jobs, destination, samePartition, policy, CancellationToken.None,
            p =>
            {
                if (p.Preloading) return;
                if (p.Index != lastIndex)
                {
                    lastIndex = p.Index;
                    lastPercent = -1;
                    ConsoleUi.ClearProgressLine();
                    ConsoleUi.WriteLine($"[{p.Index}/{p.Count}] {p.Name} ({ConsoleUi.FormatSize(p.FileTotal)})", ConsoleColor.White);
                    if (samePartition && totalBytes > Fat32Recoverer.RamBufferLimitBytes && p.FileTotal > Fat32Recoverer.RamBufferLimitBytes)
                        ConsoleUi.WriteLine("  Arquivo grande demais para a RAM (mais de 50 MB): será gravado diretamente na mesma partição.", ConsoleColor.Yellow);
                }
                int percent = p.FileTotal == 0 ? 100 : (int)(p.FileDone * 100 / p.FileTotal);
                if (percent == lastPercent) return;
                lastPercent = percent;
                ConsoleUi.ProgressLine($"  {percent,3}%  ({ConsoleUi.FormatSize(p.FileDone)} de {ConsoleUi.FormatSize(p.FileTotal)})");
            },
            item =>
            {
                ConsoleUi.ClearProgressLine();
                PrintResult(item);
            });

        PrintFinalReport(report);
        return report.Written;
    }

    private static void PrintResult(BatchItemResult item)
    {
        switch (item.Outcome)
        {
            case BatchOutcome.Falha:
                ConsoleUi.WriteLine($"  [FALHA] {item.Message}", ConsoleColor.Red);
                return;
            case BatchOutcome.IgnoradoColisao:
                ConsoleUi.WriteLine($"  [IGNORADO] {item.Message}", ConsoleColor.Yellow);
                return;
            case BatchOutcome.NaoProcessado:
                ConsoleUi.WriteLine($"  [NÃO PROCESSADO] {item.Message}", ConsoleColor.DarkGray);
                return;
        }

        RecoveryResult r = item.Result!;
        string mode = r.BufferedInRam ? " – lido via RAM" : "";
        ConsoleUi.WriteLine($"  [OK] {r.OutputPath}", ConsoleColor.Green);
        ConsoleUi.WriteLine($"       {r.BytesWritten:N0} bytes gravados{mode}");

        switch (r.Signature)
        {
            case SignatureCheck.Match:
                ConsoleUi.WriteLine($"       Assinatura {r.SignatureName}: confere.", ConsoleColor.Green);
                break;
            case SignatureCheck.Mismatch:
                ConsoleUi.WriteLine($"       Assinatura {r.SignatureName}: não confere.", ConsoleColor.Yellow);
                break;
        }

        foreach (string w in r.Warnings)
            ConsoleUi.WriteLine($"       {w}", ConsoleColor.Yellow);
        foreach (string n in r.Notes)
            ConsoleUi.WriteLine($"       {n}", ConsoleColor.DarkGray);
    }

    private static void PrintFinalReport(BatchReport report)
    {
        var ok = report.Items.Where(i => i.Written).Select(i => i.Result!).ToList();

        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine("Resumo da recuperação", ConsoleColor.Cyan);
        ConsoleUi.WriteLine($"  Selecionados:                                        {report.Selected}");
        ConsoleUi.WriteLine($"  Gravados:                                            {report.Written} de {report.Selected}", report.Written > 0 ? ConsoleColor.Green : null);
        ConsoleUi.WriteLine($"  Validados por assinatura:                            {report.Validated}", report.Validated > 0 ? ConsoleColor.Green : null);
        ConsoleUi.WriteLine($"  Corrompidos/divergentes (assinatura não bate):       {report.Divergent}", report.Divergent > 0 ? ConsoleColor.Yellow : null);
        ConsoleUi.WriteLine($"  Sem assinatura conhecida / não verificável:          {report.Unverifiable}");
        ConsoleUi.WriteLine($"  Ignorados/colisões:                                  {report.Skipped} ignorado(s), {report.Renamed} renomeado(s)",
            report.Skipped + report.Renamed > 0 ? ConsoleColor.Yellow : null);
        ConsoleUi.WriteLine($"  Falhas de leitura/gravação:                          {report.Failed}", report.Failed > 0 ? ConsoleColor.Red : null);
        if (report.NotProcessed > 0)
            ConsoleUi.WriteLine($"  Não processados (cancelado):                         {report.NotProcessed}", ConsoleColor.Yellow);
        if (report.RealWarnings > 0)
            ConsoleUi.WriteLine($"  Com avisos reais:                                    {report.RealWarnings}", ConsoleColor.Yellow);

        int rebuilt = ok.Count(r => r.Job.Entry?.ReconstructedFirstCluster is not null);
        if (rebuilt > 0)
            ConsoleUi.WriteLine($"  Lidos do cluster reconstruído (FstClusHI):           {rebuilt}", ConsoleColor.DarkGray);

        var divergent = ok.Where(r => r.Signature == SignatureCheck.Mismatch).Select(r => r.OutputPath ?? r.Job.Name).ToList();
        if (divergent.Count > 0)
        {
            ConsoleUi.WriteLine("  Arquivos com assinatura divergente (provavelmente sobrescritos ou com HI perdido):", ConsoleColor.Yellow);
            foreach (string p in divergent.Take(15))
                ConsoleUi.WriteLine($"    • {p}", ConsoleColor.Yellow);
            if (divergent.Count > 15)
                ConsoleUi.WriteLine($"    … e mais {divergent.Count - 15}.", ConsoleColor.Yellow);
            ConsoleUi.WriteLine("  Dica: a varredura profunda (opção 2) costuma achar estas fotos intactas por assinatura.", ConsoleColor.DarkGray);
        }
        ConsoleUi.WriteLine($"  Total gravado:                                       {report.BytesWritten:N0} bytes ({ConsoleUi.FormatSize(report.BytesWritten)})");
        ConsoleUi.WriteLine($"  Pasta de destino:                                    {report.Destination}");
        if (report.LogPath is not null)
            ConsoleUi.WriteLine($"  Relatório completo:                                  {report.LogPath}");
        else if (report.LogError is not null)
            ConsoleUi.WriteLine($"  Não foi possível gravar o relatório .txt: {report.LogError}", ConsoleColor.Yellow);
        if (!report.Balanced)
            ConsoleUi.WriteLine("  Atenção: a contagem não fechou com o total selecionado (erro interno). Confira o relatório .txt.", ConsoleColor.Red);
    }

    private static void PauseBeforeExit()
    {
        ConsoleUi.WriteLine();
        ConsoleUi.Write("Pressione ENTER para sair.");
        try { Console.ReadLine(); } catch (IOException) { }
    }
}

/// <summary>Utilitários de saída no console.</summary>
internal static class ConsoleUi
{
    public static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private static int _progressLength;

    public static void Write(string text, ConsoleColor? color = null)
    {
        if (color is ConsoleColor c)
        {
            ConsoleColor previous = Console.ForegroundColor;
            Console.ForegroundColor = c;
            Console.Write(text);
            Console.ForegroundColor = previous;
        }
        else
        {
            Console.Write(text);
        }
    }

    public static void WriteLine(string text = "", ConsoleColor? color = null)
    {
        Write(text, color);
        Console.WriteLine();
    }

    public static string? Prompt(string text)
    {
        Write(text, ConsoleColor.Cyan);
        try
        {
            return Console.ReadLine();
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static bool AskYesNo(string question)
    {
        while (true)
        {
            string? answer = Prompt(question);
            if (answer is null) return false;
            string a = answer.Trim().ToUpperInvariant();
            if (a is "S" or "SIM") return true;
            if (a is "N" or "NAO" or "NÃO") return false;
            WriteLine("Responda S (sim) ou N (não).", ConsoleColor.Yellow);
        }
    }

    public static int WindowWidth()
    {
        try
        {
            int w = Console.WindowWidth;
            return w > 20 ? w : 120;
        }
        catch (IOException)
        {
            return 120;
        }
    }

    public static void ProgressLine(string text)
    {
        if (Console.IsOutputRedirected) return;
        int max = WindowWidth() - 1;
        if (text.Length > max) text = Truncate(text, max);
        string padded = text.PadRight(Math.Max(_progressLength, text.Length));
        Console.Write("\r" + padded);
        _progressLength = text.Length;
    }

    public static void ClearProgressLine()
    {
        if (_progressLength == 0 || Console.IsOutputRedirected) return;
        Console.Write("\r" + new string(' ', _progressLength) + "\r");
        _progressLength = 0;
    }

    public static string Truncate(string s, int width)
    {
        if (width <= 0) return "";
        if (s.Length <= width) return s;
        return width == 1 ? "…" : s[..(width - 1)] + "…";
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = { "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = -1;
        do
        {
            value /= 1024;
            unit++;
        } while (value >= 1024 && unit < units.Length - 1);
        return value.ToString(value < 10 ? "0.0" : "0", PtBr) + " " + units[unit];
    }
}


