namespace RecuperadorDisco;

/// <summary>Resultado da verificação de assinatura (magic bytes).</summary>
public enum SignatureCheck
{
    /// <summary>Extensão sem assinatura conhecida (não verificável).</summary>
    NotApplicable,
    Match,
    Mismatch
}

/// <summary>Conteúdo de um arquivo lido por inteiro na memória RAM.</summary>
public sealed class LoadedFile
{
    public required byte[] Data { get; init; }
    public List<string> Warnings { get; } = new();
}

/// <summary>Um item a recuperar: entrada de diretório (índice ou pasta órfã) ou arquivo achado por assinatura.</summary>
public sealed class RecoveryJob
{
    /// <summary>Nome do arquivo de saída (antes da limpeza de caracteres).</summary>
    public required string Name { get; init; }

    /// <summary>Pasta onde o arquivo será gravado (criada se não existir).</summary>
    public required string TargetFolder { get; init; }

    public DeletedFileEntry? Entry { get; init; }
    public CarvedFile? Carved { get; init; }
    public NtfsDeletedFile? Ntfs { get; init; }

    public long Size => Entry?.FileSize ?? Ntfs?.FileSize ?? Carved?.EstimatedSizeBytes ?? 0;

    /// <summary>Data de modificação original, quando conhecida (restaurada no arquivo gravado).</summary>
    public DateTime? Modified => Entry?.Modified ?? Ntfs?.Modified;

    public static RecoveryJob ForEntry(DeletedFileEntry entry, string folder) =>
        new() { Name = entry.DisplayName, TargetFolder = folder, Entry = entry };

    public static RecoveryJob ForNtfs(NtfsDeletedFile file, string folder) =>
        new() { Name = file.Name, TargetFolder = folder, Ntfs = file };

    public static RecoveryJob ForCarved(CarvedFile carved, string destinationRoot) =>
        new() { Name = carved.FileName, TargetFolder = Path.Combine(destinationRoot, carved.FolderName), Carved = carved };
}

public sealed class RecoveryResult
{
    public required RecoveryJob Job { get; init; }
    public bool Success { get; set; }
    public string? OutputPath { get; set; }
    public long BytesWritten { get; set; }
    public bool BufferedInRam { get; set; }
    public SignatureCheck Signature { get; set; } = SignatureCheck.NotApplicable;
    public string? SignatureName { get; set; }

    /// <summary>Observações informativas (não contam como aviso).</summary>
    public List<string> Notes { get; } = new();

    /// <summary>Avisos reais: assinatura divergente, leitura truncada, risco de sobrescrita, falhas de E/S...</summary>
    public List<string> Warnings { get; } = new();

    public string? Error { get; set; }

    public static RecoveryResult Failed(RecoveryJob job, string error) =>
        new() { Job = job, Success = false, Error = error };
}

/// <summary>
/// Grava arquivos apagados lendo clusters contíguos a partir do primeiro cluster.
/// NÃO segue a cadeia da FAT (o Windows zera a cadeia ao apagar).
/// </summary>
public sealed class Fat32Recoverer : IFileRecoverer
{
    /// <summary>Limite para o modo "tudo na RAM antes de gravar" (mesma partição).</summary>
    public const long RamBufferLimitBytes = 50L * 1024 * 1024;

    private const int ChunkSize = 1024 * 1024; // múltiplo de qualquer tamanho de setor

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"
    };

    private readonly Win32VolumeReader _reader;
    private readonly IClusterGeometry _bpb;

    public Fat32Recoverer(Win32VolumeReader reader, IClusterGeometry bpb)
    {
        _reader = reader;
        _bpb = bpb;
    }

    /// <summary>Lê o arquivo inteiro para a memória (usado no modo de mesma partição, até 50 MB).</summary>
    public LoadedFile Load(RecoveryJob job, Action<long, long>? progress = null)
    {
        var (start, toRead, warning) = ComputeRange(job);
        var data = new byte[toRead];
        long done = 0;
        while (done < toRead)
        {
            int chunk = (int)Math.Min(ChunkSize, toRead - done);
            byte[] part = _reader.ReadBytes(start + done, chunk);
            if (part.Length == 0) break;
            Buffer.BlockCopy(part, 0, data, (int)done, part.Length);
            done += part.Length;
            progress?.Invoke(done, toRead);
            if (part.Length < chunk) break;
        }

        var loaded = new LoadedFile { Data = done == toRead ? data : data.AsSpan(0, (int)done).ToArray() };
        if (warning is not null) loaded.Warnings.Add(warning);
        if (done < toRead) loaded.Warnings.Add("A leitura terminou antes do esperado; o arquivo foi salvo incompleto.");
        return loaded;
    }

    /// <summary>
    /// Recupera um item. Usa <paramref name="preloaded"/> se informado; se <paramref name="bufferInRam"/>
    /// for true, lê tudo para a RAM antes de criar o arquivo; senão grava em fluxo, bloco a bloco.
    /// Nunca lança exceção: erros voltam no resultado.
    /// </summary>
    public RecoveryResult Recover(RecoveryJob job, LoadedFile? preloaded, bool bufferInRam, Action<long, long>? progress = null)
    {
        var result = new RecoveryResult { Job = job };
        string? createdPath = null;
        try
        {
            if (job.Entry is { } f)
            {
                if (f.Status is RecoveryStatus.ZeroCluster or RecoveryStatus.OutOfBounds)
                    return RecoveryResult.Failed(job, $"arquivo não recuperável ({f.Status.ToDisplayText()}).");

                if (f.Status == RecoveryStatus.PossibleOverwrite)
                    result.Warnings.Add($"{f.BusyClusters} de {f.NeededClusters} cluster(s) já estão em uso por outro arquivo; o conteúdo pode estar misturado.");
                else if (f.Status == RecoveryStatus.MultiClusterContiguous)
                    result.Notes.Add("Lido como bloco contíguo (se o original estava fragmentado, parte pode estar corrompida).");
                if (f.IsOrphan && !f.HadDeletedMarker)
                    result.Notes.Add("Entrada encontrada intacta dentro de uma pasta órfã.");
                if (f.ReconstructedFirstCluster is uint rebuilt)
                    result.Notes.Add($"Lido do cluster reconstruído {rebuilt:N0} (gravado na entrada: {f.RawFirstCluster:N0}).");
                if (f.ClusterReconstruction is ClusterReconstructionStatus.Ambiguo or ClusterReconstructionStatus.EstimadoPelaPasta)
                    result.Warnings.Add(f.VerificationLongText + ".");
            }
            else if (job.Carved is { } c)
            {
                if (!c.CleanEndFound)
                    result.Warnings.Add(c.Note ?? "O fim do arquivo não foi confirmado pela estrutura; ele pode estar incompleto.");
                if (c.BusyClusters > 0)
                    result.Warnings.Add($"{c.BusyClusters} cluster(s) deste trecho estão em uso por outros arquivos; o conteúdo pode estar misturado.");
            }

            string fileName = SanitizeFileName(job.Name);
            Directory.CreateDirectory(job.TargetFolder);

            if (job.Size == 0)
            {
                using (CreateUniqueFile(job.TargetFolder, fileName, out createdPath)) { }
                result.OutputPath = createdPath;
                result.Success = true;
                ApplyTimestamp(result);
                return result;
            }

            if (preloaded is null && bufferInRam)
                preloaded = Load(job, progress);

            if (preloaded is not null)
            {
                result.BufferedInRam = true;
                result.Warnings.AddRange(preloaded.Warnings);
                CheckSignature(result, preloaded.Data);
                using (FileStream fs = CreateUniqueFile(job.TargetFolder, fileName, out createdPath))
                {
                    fs.Write(preloaded.Data, 0, preloaded.Data.Length);
                    fs.Flush(true);
                }
                result.BytesWritten = preloaded.Data.Length;
                progress?.Invoke(preloaded.Data.Length, preloaded.Data.Length);
            }
            else
            {
                var (start, toRead, warning) = ComputeRange(job);
                if (warning is not null) result.Warnings.Add(warning);

                long done = 0;
                using (FileStream fs = CreateUniqueFile(job.TargetFolder, fileName, out createdPath))
                {
                    while (done < toRead)
                    {
                        int chunk = (int)Math.Min(ChunkSize, toRead - done);
                        byte[] part = _reader.ReadBytes(start + done, chunk);
                        if (part.Length == 0) break;
                        if (done == 0) CheckSignature(result, part);
                        fs.Write(part, 0, part.Length);
                        done += part.Length;
                        progress?.Invoke(done, toRead);
                        if (part.Length < chunk) break;
                    }
                    fs.Flush(true);
                }
                result.BytesWritten = done;
                if (done < toRead)
                    result.Warnings.Add("A leitura terminou antes do esperado; o arquivo foi salvo incompleto.");
            }

            result.OutputPath = createdPath;
            result.Success = true;
            ApplyTimestamp(result);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (createdPath is not null)
            {
                try { File.Delete(createdPath); } catch (Exception) { /* melhor esforço */ }
            }
            result.Success = false;
            result.OutputPath = null;
            result.Error = ErrorText.Describe(ex);
            return result;
        }
        catch (Exception)
        {
            // Cancelamento ou erro inesperado: não deixa arquivo pela metade no destino; quem chamou registra o motivo.
            if (createdPath is not null)
            {
                try { File.Delete(createdPath); } catch (Exception) { /* melhor esforço */ }
            }
            throw;
        }
    }

    /// <summary>Calcula início e quantidade de bytes a ler, limitados ao fim da área de dados.</summary>
    private (long Start, long ToRead, string? Warning) ComputeRange(RecoveryJob job)
    {
        long start;
        if (job.Entry is { } f)
        {
            if (f.FirstCluster < 2)
                throw new IOException("o cluster inicial está zerado; não há onde ler os dados.");
            start = _bpb.ClusterToByteOffset(f.FirstCluster);
        }
        else if (job.Carved is { } c)
        {
            start = c.StartByteOffset;
        }
        else
        {
            throw new ArgumentException("Item de recuperação sem origem.");
        }

        long available = Math.Max(0, _bpb.DataEndByte - start);
        long size = job.Size;
        if (size <= available) return (start, size, null);
        return (start, available,
            $"O arquivo ultrapassa o fim da área de dados; foram lidos apenas {available:N0} de {size:N0} bytes.");
    }

    internal static void ApplyTimestamp(RecoveryResult result)
    {
        if (result.Job.Modified is not DateTime modified || result.OutputPath is null) return;
        try
        {
            File.SetLastWriteTime(result.OutputPath, modified);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            result.Notes.Add("Não foi possível restaurar a data de modificação original.");
        }
    }

    internal static void CheckSignature(RecoveryResult result, ReadOnlySpan<byte> head)
    {
        string ext = Path.GetExtension(result.Job.Name).ToLowerInvariant();
        if (ext.Length == 0 && result.Job.Entry is { } f)
            ext = Path.GetExtension(f.ShortName).ToLowerInvariant();

        SignatureProfile? profile = FileSignatures.ForExtension(ext);
        if (profile is null)
        {
            result.Signature = SignatureCheck.NotApplicable;
            return;
        }

        result.SignatureName = profile.Name;
        bool ok = profile.Match(head[..Math.Min(64, head.Length)].ToArray());
        result.Signature = ok ? SignatureCheck.Match : SignatureCheck.Mismatch;
        if (!ok)
            result.Warnings.Add(result.Job.Entry?.ClusterReconstruction == ClusterReconstructionStatus.NaoEncontrado
                ? "Aviso: assinatura não bate (possível sobrescrita/HI perdido)."
                : "Aviso: assinatura do arquivo não bate – possível sobrescrita ou fragmentação.");
    }

    /// <summary>Remove caracteres inválidos, trata nomes reservados do DOS e pontos/espaços finais.</summary>
    public static string SanitizeFileName(string name)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
        var chars = name.Select(c => c < 0x20 || invalid.Contains(c) ? '_' : c).ToArray();
        string s = new string(chars).Trim().TrimEnd('.', ' ');
        if (s.Length == 0) s = "arquivo_recuperado";

        string stem = s.Split('.')[0].TrimEnd(' ');
        if (ReservedNames.Contains(stem)) s = "_" + s;

        if (s.Length > 200)
        {
            string ext = Path.GetExtension(s);
            if (ext.Length > 20) ext = "";
            s = s[..(200 - ext.Length)].TrimEnd('.', ' ') + ext;
        }
        return s;
    }

    /// <summary>Cria o arquivo sem nunca sobrescrever: foto.jpg, foto_1.jpg, foto_2.jpg...</summary>
    internal static FileStream CreateUniqueFile(string folder, string fileName, out string path)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 0; i < 100_000; i++)
        {
            string candidate = i == 0 ? fileName : $"{stem}_{i}{ext}";
            path = Path.Combine(folder, candidate);
            if (File.Exists(path) || Directory.Exists(path)) continue;
            try
            {
                return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Outro processo criou o mesmo nome no meio do caminho: tenta o próximo.
            }
        }
        throw new IOException("não foi possível gerar um nome de arquivo livre na pasta de destino.");
    }
}


