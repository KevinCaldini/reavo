using System.Text;

namespace RecuperadorDisco;

/// <summary>
/// Mensagens de erro em português para o relatório. As exceções do próprio motor já vêm em português;
/// as do .NET/Windows (disco cheio, acesso negado, caminho longo...) são traduzidas aqui.
/// </summary>
public static class ErrorText
{
    private const int CorEIo = unchecked((int)0x80131620);

    public static string Describe(Exception ex)
    {
        switch (ex)
        {
            case VolumeAccessException:
                return ex.Message;
            case UnauthorizedAccessException:
                return "acesso negado ao gravar no destino (pasta protegida ou somente leitura).";
            case PathTooLongException:
                return "o caminho de destino ficou longo demais para o Windows.";
            case DirectoryNotFoundException:
                return "a pasta de destino não existe ou ficou indisponível.";
            case FileNotFoundException:
                return "o arquivo de destino não foi encontrado.";
            case OutOfMemoryException:
                return "memória insuficiente para ler este arquivo.";
            case ObjectDisposedException:
                return "a unidade foi fechada durante a leitura.";
            case IOException io when io.HResult == CorEIo:
                return ex.Message; // IOException criada pelo motor, com texto próprio
            case IOException io when (io.HResult >> 16 & 0xFFFF) == 0x8007:
                int code = io.HResult & 0xFFFF;
                return code switch
                {
                    39 or 112 => "não há espaço livre suficiente no destino.",
                    32 or 33 => "o arquivo de destino está em uso por outro programa.",
                    80 or 183 => "já existe um arquivo ou pasta com esse nome no destino.",
                    21 => "a unidade de destino não está pronta.",
                    1167 => "a unidade de destino foi desconectada.",
                    _ => $"erro do Windows {code}: {new System.ComponentModel.Win32Exception(code).Message}"
                };
            case IOException or ArgumentException or NotSupportedException:
                return ex.Message;
            default:
                return $"erro inesperado ({ex.GetType().Name}): {ex.Message}";
        }
    }
}

/// <summary>O que fazer quando o nome de saída já existe no destino (ou já foi usado neste lote).</summary>
public enum ConflictPolicy
{
    /// <summary>Grava com sufixo: foto.jpg, foto_1.jpg, foto_2.jpg... e registra a troca de nome.</summary>
    Renomear,

    /// <summary>Não grava o item e registra o motivo.</summary>
    Pular
}

public enum BatchOutcome
{
    Gravado,
    GravadoRenomeado,
    IgnoradoColisao,
    Falha,
    NaoProcessado
}

/// <summary>Resultado de UM item do lote. Todo item selecionado gera exatamente um destes.</summary>
public sealed class BatchItemResult
{
    public required RecoveryJob Job { get; init; }
    public required BatchOutcome Outcome { get; init; }
    public RecoveryResult? Result { get; init; }
    public string? Message { get; init; }

    public bool Written => Outcome is BatchOutcome.Gravado or BatchOutcome.GravadoRenomeado;
    public string? OutputPath => Result?.OutputPath;

    public string OutcomeText => Outcome switch
    {
        BatchOutcome.Gravado => "GRAVADO",
        BatchOutcome.GravadoRenomeado => "GRAVADO (RENOMEADO)",
        BatchOutcome.IgnoradoColisao => "IGNORADO (NOME JÁ EXISTE)",
        BatchOutcome.Falha => "FALHA",
        _ => "NÃO PROCESSADO"
    };
}

public sealed record BatchProgress(int Index, int Count, string Name, long FileDone, long FileTotal, bool Preloading);

/// <summary>Relatório final do lote. As contagens sempre fecham com o total selecionado.</summary>
public sealed class BatchReport
{
    public List<BatchItemResult> Items { get; } = new();
    public string Destination { get; init; } = "";
    public ConflictPolicy Policy { get; init; }
    public bool SamePartition { get; init; }
    public bool Cancelled { get; set; }
    public string? LogPath { get; set; }
    public string? LogError { get; set; }

    public int Selected { get; init; }
    public int Written => Items.Count(i => i.Written);
    public int Renamed => Items.Count(i => i.Outcome == BatchOutcome.GravadoRenomeado);
    public int Skipped => Items.Count(i => i.Outcome == BatchOutcome.IgnoradoColisao);
    public int Failed => Items.Count(i => i.Outcome == BatchOutcome.Falha);
    public int NotProcessed => Items.Count(i => i.Outcome == BatchOutcome.NaoProcessado);
    public int Validated => Items.Count(i => i.Written && i.Result!.Signature == SignatureCheck.Match);
    public int Divergent => Items.Count(i => i.Written && i.Result!.Signature == SignatureCheck.Mismatch);
    public int Unverifiable => Items.Count(i => i.Written && i.Result!.Signature == SignatureCheck.NotApplicable);
    public int RealWarnings => Items.Count(i => i.Written && i.Result!.Warnings.Count > 0);
    public long BytesWritten => Items.Where(i => i.Written).Sum(i => i.Result!.BytesWritten);

    /// <summary>Gravados + ignorados + falhas + não processados = selecionados.</summary>
    public bool Balanced => Written + Skipped + Failed + NotProcessed == Selected && Items.Count == Selected;
    public bool WroteToSource => SamePartition && Written > 0;
}

/// <summary>
/// Execução de um lote de recuperação, comum ao modo console e à interface gráfica.
/// Cada item selecionado termina com um resultado registrado (nenhuma exceção interrompe o lote nem
/// some da contagem), colisões de nome são tratadas pela política escolhida e um relatório .txt é
/// gravado na pasta de destino.
/// </summary>
public static class BatchRecovery
{
    /// <summary>Quantos itens terão o nome já ocupado (no disco ou por outro item do mesmo lote).</summary>
    public static int CountConflicts(IEnumerable<RecoveryJob> jobs)
    {
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int conflicts = 0;
        foreach (RecoveryJob job in jobs)
        {
            string path;
            try { path = PlannedPath(job); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (!claimed.Add(path) || File.Exists(path) || Directory.Exists(path)) conflicts++;
        }
        return conflicts;
    }

    private static string PlannedPath(RecoveryJob job) =>
        Path.GetFullPath(Path.Combine(job.TargetFolder, Fat32Recoverer.SanitizeFileName(job.Name)));

    public static BatchReport Run(IFileRecoverer recoverer, IReadOnlyList<RecoveryJob> jobs, string destination,
        bool samePartition, ConflictPolicy policy, CancellationToken cancellation = default,
        Action<BatchProgress>? progress = null, Action<BatchItemResult>? itemDone = null)
    {
        var report = new BatchReport
        {
            Destination = destination,
            Policy = policy,
            SamePartition = samePartition,
            Selected = jobs.Count
        };
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preloaded = new Dictionary<RecoveryJob, LoadedFile>();
        var preloadFailures = new Dictionary<RecoveryJob, string>();

        void Add(BatchItemResult item)
        {
            report.Items.Add(item);
            itemDone?.Invoke(item);
        }

        try
        {
            // Mesma partição: lê tudo para a RAM antes de criar qualquer arquivo (até 50 MB no total).
            long totalBytes = jobs.Sum(j => j.Size);
            if (samePartition && totalBytes <= Fat32Recoverer.RamBufferLimitBytes)
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    RecoveryJob job = jobs[i];
                    if (job.Size == 0) continue;
                    if (job.Entry is { Status: RecoveryStatus.ZeroCluster or RecoveryStatus.OutOfBounds }) continue;
                    if (job.Ntfs is { Status: NtfsRecoveryStatus.NoRuns or NtfsRecoveryStatus.Encrypted }) continue;
                    progress?.Invoke(new BatchProgress(i + 1, jobs.Count, job.Name, 0, job.Size, true));
                    try
                    {
                        preloaded[job] = recoverer.Load(job, (done, total) => cancellation.ThrowIfCancellationRequested());
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        preloadFailures[job] = Describe(ex);
                    }
                }
            }

            for (int i = 0; i < jobs.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                RecoveryJob job = jobs[i];
                int index = i + 1;
                progress?.Invoke(new BatchProgress(index, jobs.Count, job.Name, 0, job.Size, false));

                if (preloadFailures.TryGetValue(job, out string? loadError))
                {
                    Add(new BatchItemResult
                    {
                        Job = job,
                        Outcome = BatchOutcome.Falha,
                        Result = RecoveryResult.Failed(job, loadError),
                        Message = loadError
                    });
                    continue;
                }

                string? planned = null;
                try { planned = PlannedPath(job); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }

                bool conflict = planned is not null &&
                                (claimed.Contains(planned) || File.Exists(planned) || Directory.Exists(planned));
                if (conflict && policy == ConflictPolicy.Pular)
                {
                    claimed.Add(planned!);
                    Add(new BatchItemResult
                    {
                        Job = job,
                        Outcome = BatchOutcome.IgnoradoColisao,
                        Message = $"Já existe \"{Path.GetFileName(planned)}\" em {Path.GetDirectoryName(planned)}; o item não foi gravado."
                    });
                    preloaded.Remove(job);
                    continue;
                }

                RecoveryResult r;
                try
                {
                    preloaded.TryGetValue(job, out LoadedFile? loaded);
                    bool bufferInRam = samePartition && loaded is null && job.Size <= Fat32Recoverer.RamBufferLimitBytes;
                    r = recoverer.Recover(job, loaded, bufferInRam, (done, total) =>
                    {
                        cancellation.ThrowIfCancellationRequested();
                        progress?.Invoke(new BatchProgress(index, jobs.Count, job.Name, done, total, false));
                    });
                }
                catch (OperationCanceledException)
                {
                    Add(new BatchItemResult
                    {
                        Job = job,
                        Outcome = BatchOutcome.NaoProcessado,
                        Message = "Cancelado durante a gravação; o arquivo parcial foi apagado."
                    });
                    throw;
                }
                catch (Exception ex)
                {
                    r = RecoveryResult.Failed(job, Describe(ex));
                }
                finally
                {
                    preloaded.Remove(job); // libera a RAM assim que o item termina
                }

                if (!r.Success)
                {
                    Add(new BatchItemResult { Job = job, Outcome = BatchOutcome.Falha, Result = r, Message = r.Error ?? "falha sem detalhe." });
                    continue;
                }

                if (r.OutputPath is not null) claimed.Add(Path.GetFullPath(r.OutputPath));
                bool renamed = planned is not null && r.OutputPath is not null &&
                               !string.Equals(Path.GetFullPath(r.OutputPath), planned, StringComparison.OrdinalIgnoreCase);
                if (renamed)
                {
                    r.Notes.Insert(0, $"O nome \"{Path.GetFileName(planned)}\" já existia no destino; salvo como \"{Path.GetFileName(r.OutputPath)}\".");
                    if (planned is not null) claimed.Add(planned);
                }
                Add(new BatchItemResult
                {
                    Job = job,
                    Outcome = renamed ? BatchOutcome.GravadoRenomeado : BatchOutcome.Gravado,
                    Result = r
                });
            }
        }
        catch (OperationCanceledException)
        {
            report.Cancelled = true;
        }
        finally
        {
            preloaded.Clear();
        }

        // Garantia: todo item selecionado aparece no relatório, mesmo os que não chegaram a ser processados.
        var done = new HashSet<RecoveryJob>(report.Items.Select(i => i.Job));
        foreach (RecoveryJob job in jobs)
            if (!done.Contains(job))
                report.Items.Add(new BatchItemResult
                {
                    Job = job,
                    Outcome = BatchOutcome.NaoProcessado,
                    Message = report.Cancelled ? "Não processado: a recuperação foi cancelada antes deste item." : "Não processado."
                });

        WriteLog(report);
        return report;
    }

    private static string Describe(Exception ex) => ErrorText.Describe(ex);

    /// <summary>Grava "Relatorio_Recuperacao_AAAAMMDD_HHMMSS.txt" no destino com o resultado de cada item.</summary>
    private static void WriteLog(BatchReport report)
    {
        try
        {
            if (!Directory.Exists(report.Destination)) Directory.CreateDirectory(report.Destination);
            var sb = new StringBuilder();
            sb.AppendLine("RecuperadorDisco – relatório da recuperação");
            sb.AppendLine($"Data: {DateTime.Now:dd/MM/yyyy HH:mm:ss}");
            sb.AppendLine($"Destino: {report.Destination}");
            sb.AppendLine($"Nomes repetidos: {(report.Policy == ConflictPolicy.Renomear ? "renomear com sufixo" : "pular")}");
            if (report.Cancelled) sb.AppendLine("A recuperação foi CANCELADA pelo usuário.");
            sb.AppendLine();
            sb.AppendLine($"Selecionados:                 {report.Selected}");
            sb.AppendLine($"Gravados:                     {report.Written} ({report.Renamed} com nome trocado)");
            sb.AppendLine($"Validados por assinatura:     {report.Validated}");
            sb.AppendLine($"Divergentes:                  {report.Divergent}");
            sb.AppendLine($"Sem assinatura conhecida:     {report.Unverifiable}");
            sb.AppendLine($"Ignorados (nome já existe):   {report.Skipped}");
            sb.AppendLine($"Falhas:                       {report.Failed}");
            sb.AppendLine($"Não processados:              {report.NotProcessed}");
            sb.AppendLine($"Com avisos reais:             {report.RealWarnings}");
            sb.AppendLine($"Total gravado:                {report.BytesWritten:N0} bytes");
            sb.AppendLine();

            int n = 0;
            foreach (BatchItemResult item in report.Items)
            {
                n++;
                string origin = item.Job.Entry?.FullPath ?? item.Job.Ntfs?.FullPath ??
                                (item.Job.Carved is { } c ? $"assinatura {c.TypeLabel} no cluster {c.StartCluster:N0}" : item.Job.Name);
                sb.AppendLine($"[{n}] {item.OutcomeText}  {origin}");
                if (item.OutputPath is not null) sb.AppendLine($"     -> {item.OutputPath} ({item.Result!.BytesWritten:N0} bytes)");
                if (item.Written && item.Result!.Signature != SignatureCheck.NotApplicable)
                    sb.AppendLine($"     Assinatura {item.Result.SignatureName}: {(item.Result.Signature == SignatureCheck.Match ? "confere" : "NÃO confere")}");
                if (item.Message is not null) sb.AppendLine($"     {item.Message}");
                if (item.Result is { } r)
                {
                    foreach (string w in r.Warnings)
                        sb.AppendLine(w.StartsWith("Aviso", StringComparison.OrdinalIgnoreCase) ? $"     {w}" : $"     Aviso: {w}");
                    foreach (string note in r.Notes) sb.AppendLine($"     {note}");
                }
            }

            string name = $"Relatorio_Recuperacao_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
            using FileStream fs = Fat32Recoverer.CreateUniqueFile(report.Destination, name, out string path);
            byte[] bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            fs.Write(bytes, 0, bytes.Length);
            report.LogPath = path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            report.LogError = ex.Message;
        }
    }
}
