using System.Globalization;

namespace RecuperadorDisco;

/// <summary>Telas da varredura profunda (pastas órfãs + carving) e suas opções de recuperação.</summary>
internal static partial class Program
{
    private const int PageSize = 30;

    private static readonly string[] TypeOrder =
        { "JPG", "PNG", "HEIC", "HEIF", "GIF", "BMP", "WEBP", "PDF", "MP4", "MOV", "ZIP", "DOCX", "XLSX", "PPTX" };

    private static readonly CarvedCategory[] CategoryOrder =
        { CarvedCategory.Fotos, CarvedCategory.PDFs, CarvedCategory.Videos, CarvedCategory.DocsZip };

    /// <summary>Um item da lista detalhada: arquivo de pasta órfã ou arquivo achado por assinatura.</summary>
    private sealed record DeepItem(DeletedFileEntry? Entry, CarvedFile? Carved);

    private static DeepScanResult RunDeepScan(Win32VolumeReader reader, Fat32BootSector bpb, ScanResult scan, bool fullArea)
    {
        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine(fullArea
                ? "Varredura profunda em TODA a área de dados (ignora o mapa da FAT)."
                : "Varredura profunda no espaço livre (clusters marcados como livres na FAT).",
            ConsoleColor.Cyan);
        ConsoleUi.WriteLine("Procurando pastas órfãs e fotos, PDFs, vídeos e documentos pela assinatura.");
        ConsoleUi.WriteLine("Pressione Ctrl+C a qualquer momento para parar: tudo o que já foi encontrado continua disponível.", ConsoleColor.DarkGray);
        ConsoleUi.WriteLine();

        return ExecuteDeepScan(new DeepScanEngine(reader, bpb, scan), fullArea);
    }

    /// <summary>Roda a varredura com progresso e Ctrl+C (FAT32 ou NTFS) e mostra o resumo.</summary>
    private static DeepScanResult ExecuteDeepScan(DeepScanEngine engine, bool fullArea)
    {
        var cts = new CancellationTokenSource();
        _activeScan = cts;
        DeepScanResult result;
        bool showOrphans = !engine.IsNtfs;
        try
        {
            result = engine.Run(fullArea, cts.Token,
                p => ConsoleUi.ProgressLine(FormatProgress(p, showOrphans)));
        }
        finally
        {
            _activeScan = null;
            cts.Dispose();
            ConsoleUi.ClearProgressLine();
        }

        PrintDeepSummary(result);
        return result;
    }

    private static string FormatProgress(DeepScanProgress p, bool showOrphans)
    {
        double percent = p.TotalBytes == 0 ? 100 : p.BytesProcessed * 100.0 / p.TotalBytes;
        string types = string.Join(" ", OrderedCounts(p.CountsByType).Select(kv => $"{kv.Key} {kv.Value}"));
        string line =
            $"  {percent.ToString("0.0", ConsoleUi.PtBr)}% | " +
            $"{p.BytesProcessed / 1048576.0:N0} / {p.TotalBytes / 1048576.0:N0} MB | " +
            $"{p.MegabytesPerSecond.ToString("0.0", ConsoleUi.PtBr)} MB/s" +
            (showOrphans ? $" | órfãs: {p.OrphanDirectories} ({p.OrphanFiles} arq.)" : "");
        return types.Length > 0 ? line + " | " + types : line;
    }

    private static IEnumerable<KeyValuePair<string, int>> OrderedCounts(IReadOnlyDictionary<string, int> counts) =>
        counts.Where(kv => kv.Value > 0)
              .OrderBy(kv => Array.IndexOf(TypeOrder, kv.Key) is int i && i >= 0 ? i : int.MaxValue)
              .ThenBy(kv => kv.Key, StringComparer.Ordinal);

    private static void PrintDeepSummary(DeepScanResult r)
    {
        ConsoleUi.WriteLine();
        string elapsed = r.Elapsed.ToString(r.Elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture);
        if (r.Cancelled)
            ConsoleUi.WriteLine($"Varredura interrompida pelo usuário após {elapsed}. Os resultados abaixo são parciais.", ConsoleColor.Yellow);
        else if (r.StopReason is not null)
            ConsoleUi.WriteLine($"Varredura interrompida após {elapsed}: {r.StopReason} Os resultados abaixo são parciais.", ConsoleColor.Red);
        else
            ConsoleUi.WriteLine($"Varredura profunda concluída em {elapsed}.", ConsoleColor.Green);

        ConsoleUi.WriteLine(
            $"Área percorrida: {r.BytesProcessed / 1048576.0:N0} de {r.TotalBytes / 1048576.0:N0} MB " +
            $"({(r.FullArea ? (r.IsNtfs ? "volume inteiro" : "área de dados inteira") : "somente espaço livre")}).");
        if (r.UnreadableClusters > 0)
            ConsoleUi.WriteLine($"Clusters ilegíveis ignorados: {r.UnreadableClusters:N0}.", ConsoleColor.Yellow);

        int orphanFiles = r.OrphanFiles.Count();
        int orphanDuplicates = r.Orphans.Sum(o => o.DuplicatesSkipped);
        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine("Achados por categoria", ConsoleColor.Cyan);
        if (!r.IsNtfs)
        {
        ConsoleUi.WriteLine(
            $"  Pastas órfãs:  {r.Orphans.Count} pasta(s) com {orphanFiles} arquivo(s)" +
            (orphanDuplicates > 0 ? $" ({orphanDuplicates} repetido(s) do índice ignorado(s))" : ""));
        foreach (OrphanDirectory o in r.Orphans.Take(15))
            ConsoleUi.WriteLine($"     • {o.Label}: {o.Files.Count} arquivo(s), {o.Subdirectories} subpasta(s)", ConsoleColor.DarkGray);
        if (r.Orphans.Count > 15)
            ConsoleUi.WriteLine($"     … e mais {r.Orphans.Count - 15} pasta(s).", ConsoleColor.DarkGray);
        }

        foreach (CarvedCategory category in CategoryOrder)
        {
            var items = r.Carved.Where(c => c.Category == category).ToList();
            int fresh = items.Count(c => !c.AlreadyInIndex);
            string breakdown = string.Join(", ",
                OrderedCounts(items.GroupBy(c => c.TypeLabel).ToDictionary(g => g.Key, g => g.Count()))
                    .Select(kv => $"{kv.Key} {kv.Value}"));
            string label = $"{CarvedFile.CategoryText(category)}:";
            ConsoleUi.WriteLine(
                $"  {label,-14} {items.Count} achado(s), {fresh} novo(s)" + (breakdown.Length > 0 ? $"  [{breakdown}]" : ""),
                items.Count > 0 ? null : ConsoleColor.DarkGray);
        }

        int newFinds = r.Carved.Count(c => !c.AlreadyInIndex) + r.OrphanFiles.Count(f => f.Status.IsSelectable());
        ConsoleUi.WriteLine();
        if (newFinds > 0)
            ConsoleUi.WriteLine($"Novos achados fora do índice: {newFinds}!", ConsoleColor.Green);
        else
            ConsoleUi.WriteLine("Nenhum achado novo fora do índice.", ConsoleColor.Yellow);

        JpegDiagnostics j = r.Jpeg;
        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine("Diagnóstico JPEG (cabeçalhos FF D8 FF no início de clusters)", ConsoleColor.Cyan);
        ConsoleUi.WriteLine($"  Cabeçalhos encontrados:                      {j.RawHits:N0}");
        ConsoleUi.WriteLine($"  Aceitos (fim EOI confirmado):                {j.Accepted:N0}", j.Accepted > 0 ? ConsoleColor.Green : null);
        ConsoleUi.WriteLine($"  Sem fim (EOI) ou cortados – mantidos:        {j.TruncatedNoEoi:N0}", j.TruncatedNoEoi > 0 ? ConsoleColor.Yellow : null);
        ConsoleUi.WriteLine($"  Rejeitados – marcador/estrutura inválidos:   {j.RejectedInvalidMarker:N0}");
        ConsoleUi.WriteLine($"  Rejeitados – sem início de imagem (SOS):     {j.RejectedMissingSos:N0}");
        ConsoleUi.WriteLine($"  Rejeitados – menores que 4 KB:               {j.RejectedTooSmall:N0}");
        if (j.ReadErrors > 0)
            ConsoleUi.WriteLine($"  Erros de leitura:                            {j.ReadErrors:N0}", ConsoleColor.Yellow);

        if (r.RejectedByType.Count > 0)
        {
            string others = string.Join(", ", r.RejectedByType.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} {kv.Value}"));
            ConsoleUi.WriteLine($"  Outros cabeçalhos descartados por estrutura inválida: {others}", ConsoleColor.DarkGray);
        }
    }

    /// <summary>Opções de recuperação depois da varredura profunda. Retorna true se gravou na própria origem.</summary>
    private static bool DeepResultsMenu(DeepScanResult deep, IFileRecoverer recoverer, char letter)
    {
        while (true)
        {
            ConsoleUi.WriteLine();
            ConsoleUi.WriteLine("Recuperar achados da varredura profunda:", ConsoleColor.White);
            ConsoleUi.WriteLine(deep.IsNtfs ? "  T = todos os novos achados (fora da lista da MFT)" : "  T = todos os novos achados (carving + pastas órfãs)");
            ConsoleUi.WriteLine("  F = apenas fotos (.jpg, .png, .gif, .bmp, .webp, .heic, .heif)");
            ConsoleUi.WriteLine("  P = apenas PDFs");
            ConsoleUi.WriteLine("  V = apenas vídeos (.mp4, .mov)");
            ConsoleUi.WriteLine("  D = apenas docs/ZIP");
            if (!deep.IsNtfs) ConsoleUi.WriteLine("  O = apenas arquivos de pastas órfãs (com o nome original)");
            ConsoleUi.WriteLine("  L = lista detalhada para escolher números ou intervalos");
            ConsoleUi.WriteLine("  M = voltar ao menu");
            ConsoleUi.WriteLine(deep.IsNtfs
                ? "  (F, P, V e D trazem só os achados que não estão na lista da MFT; pela lista L dá para escolher qualquer um.)"
                : "  (F, P, V e D trazem só os achados que não estão no índice; pela lista L dá para escolher qualquer um.)", ConsoleColor.DarkGray);

            string? input = ConsoleUi.Prompt("Opção: ");
            if (input is null) return false;

            List<DeletedFileEntry> orphanSel = new();
            List<CarvedFile> carvedSel = new();
            IEnumerable<CarvedFile> fresh = deep.Carved.Where(c => !c.AlreadyInIndex);
            IEnumerable<DeletedFileEntry> orphanOk = deep.OrphanFiles.Where(f => f.Status.IsSelectable());

            switch (input.Trim().ToUpperInvariant())
            {
                case "T":
                    orphanSel.AddRange(orphanOk);
                    carvedSel.AddRange(fresh);
                    break;
                case "F":
                    carvedSel.AddRange(fresh.Where(c => c.Category == CarvedCategory.Fotos));
                    break;
                case "P":
                    carvedSel.AddRange(fresh.Where(c => c.Category == CarvedCategory.PDFs));
                    break;
                case "V":
                    carvedSel.AddRange(fresh.Where(c => c.Category == CarvedCategory.Videos));
                    break;
                case "D":
                    carvedSel.AddRange(fresh.Where(c => c.Category == CarvedCategory.DocsZip));
                    break;
                case "O":
                    orphanSel.AddRange(orphanOk);
                    break;
                case "L":
                    if (!PickFromDetailedList(deep, orphanSel, carvedSel)) continue;
                    break;
                case "M":
                    return false;
                default:
                    ConsoleUi.WriteLine("Opção inválida.", ConsoleColor.Yellow);
                    continue;
            }

            int count = orphanSel.Count + carvedSel.Count;
            if (count == 0)
            {
                ConsoleUi.WriteLine("Nada para recuperar nessa opção.", ConsoleColor.Yellow);
                continue;
            }

            long total = orphanSel.Sum(f => (long)f.FileSize) + carvedSel.Sum(c => c.EstimatedSizeBytes);
            ConsoleUi.WriteLine($"Selecionados: {count} item(ns), {ConsoleUi.FormatSize(total)}.", ConsoleColor.Cyan);

            bool wrote = RunRecovery(recoverer, letter, dest => BuildDeepJobs(dest, orphanSel, carvedSel));
            if (wrote) return true;
        }
    }

    private static List<RecoveryJob> BuildDeepJobs(string destination, List<DeletedFileEntry> orphans, List<CarvedFile> carved)
    {
        var jobs = new List<RecoveryJob>();
        string orphanRoot = Path.Combine(destination, "Pastas_Orfas");
        foreach (DeletedFileEntry f in orphans)
        {
            string folder = Fat32Recoverer.SanitizeFileName(f.FolderPath.TrimStart('\\'));
            jobs.Add(RecoveryJob.ForEntry(f, Path.Combine(orphanRoot, folder)));
        }
        foreach (CarvedFile c in carved)
            jobs.Add(RecoveryJob.ForCarved(c, destination));
        return jobs;
    }

    /// <summary>Tabela paginada (30 por vez). Retorna false se o usuário voltou sem escolher.</summary>
    private static bool PickFromDetailedList(DeepScanResult deep, List<DeletedFileEntry> orphanSel, List<CarvedFile> carvedSel)
    {
        var items = deep.OrphanFiles.Select(f => new DeepItem(f, null))
            .Concat(deep.Carved.Select(c => new DeepItem(null, c)))
            .ToList();
        if (items.Count == 0)
        {
            ConsoleUi.WriteLine("A varredura profunda não encontrou nada.", ConsoleColor.Yellow);
            return false;
        }

        int page = 0;
        int pages = (items.Count + PageSize - 1) / PageSize;
        while (true)
        {
            PrintDeepPage(items, page);
            string hint = page + 1 < pages ? "ENTER = próxima página, " : "ENTER = primeira página, ";
            string? input = ConsoleUi.Prompt($"Página {page + 1}/{pages}. {hint}números/intervalos para escolher, M = voltar: ");
            if (input is null) return false;
            input = input.Trim();

            if (input.Length == 0)
            {
                page = (page + 1) % pages;
                continue;
            }
            if (input.Equals("M", StringComparison.OrdinalIgnoreCase)) return false;

            if (!TryParseSelection(input, items.Count, out SortedSet<int> indices, out string error))
            {
                ConsoleUi.WriteLine(error, ConsoleColor.Yellow);
                continue;
            }

            foreach (int idx in indices)
            {
                DeepItem item = items[idx - 1];
                if (item.Entry is { } f)
                {
                    if (f.Status.IsSelectable()) orphanSel.Add(f);
                    else ConsoleUi.WriteLine($"  Nº {idx} ({f.DisplayName}) será ignorado: {f.Status.ToDisplayText()}.", ConsoleColor.Yellow);
                }
                else if (item.Carved is { } c)
                {
                    carvedSel.Add(c);
                }
            }
            if (orphanSel.Count + carvedSel.Count > 0) return true;
            ConsoleUi.WriteLine("Nenhum dos itens escolhidos pode ser recuperado.", ConsoleColor.Yellow);
        }
    }

    private static void PrintDeepPage(List<DeepItem> items, int page)
    {
        int width = ConsoleUi.WindowWidth();
        int idxW = Math.Max(3, items.Count.ToString(CultureInfo.InvariantCulture).Length);
        const int typeW = 6, sizeW = 9, clusterW = 9, statusW = 40;
        int nameW = Math.Clamp(width - 1 - (idxW + typeW + sizeW + clusterW + statusW + 5), 20, 60);

        ConsoleUi.WriteLine();
        ConsoleUi.WriteLine(
            $"{"Nº".PadLeft(idxW)} {"Tipo".PadRight(typeW)} {"Nome / origem".PadRight(nameW)} {"Tamanho".PadLeft(sizeW)} {"Cluster".PadLeft(clusterW)} Situação",
            ConsoleColor.White);
        ConsoleUi.WriteLine(new string('─', Math.Min(width - 1, idxW + typeW + nameW + sizeW + clusterW + statusW + 5)), ConsoleColor.DarkGray);

        int start = page * PageSize;
        int end = Math.Min(items.Count, start + PageSize);
        for (int i = start; i < end; i++)
        {
            DeepItem item = items[i];
            string type, name, status;
            long size;
            uint cluster;
            ConsoleColor color;

            if (item.Entry is { } f)
            {
                type = "Órfã";
                name = $"{f.FolderPath.TrimStart('\\')}\\{f.DisplayName}";
                size = f.FileSize;
                cluster = f.FirstCluster;
                status = f.ClusterReconstruction == ClusterReconstructionStatus.NaoAplicavel
                    ? f.Status.ToDisplayText()
                    : $"{f.Status.ToDisplayText()} · {f.VerificationText}";
                color = f.Status.IsSelectable() ? StatusColor(f.Status) : ConsoleColor.DarkGray;
            }
            else
            {
                CarvedFile c = item.Carved!;
                type = c.TypeLabel;
                name = c.FileName;
                size = c.EstimatedSizeBytes;
                cluster = c.StartCluster;
                string origin = !c.AlreadyInIndex ? "Novo"
                    : c.IndexName is { } known ? $"Já no índice (nome original conhecido: {known})"
                    : "Já no índice";
                string end2 = c.CleanEndFound ? "fim confirmado" : "fim não confirmado";
                status = $"{origin} · {end2}";
                color = c.AlreadyInIndex ? ConsoleColor.DarkGray : c.CleanEndFound ? ConsoleColor.Green : ConsoleColor.Yellow;
            }

            ConsoleUi.Write(
                $"{(i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(idxW)} {ConsoleUi.Truncate(type, typeW).PadRight(typeW)} " +
                $"{ConsoleUi.Truncate(name, nameW).PadRight(nameW)} {ConsoleUi.FormatSize(size).PadLeft(sizeW)} " +
                $"{cluster.ToString(CultureInfo.InvariantCulture).PadLeft(clusterW)} ");
            ConsoleUi.WriteLine(status, color);
        }
    }
}


