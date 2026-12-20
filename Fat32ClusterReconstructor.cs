using System.Buffers.Binary;

namespace RecuperadorDisco;

/// <summary>Como o tamanho real do arquivo pode ser conferido a partir do disco.</summary>
public enum SizeCheckKind
{
    /// <summary>Só a assinatura é verificável.</summary>
    None,
    /// <summary>FF D9 no fim exato; se não, percorre os segmentos JPEG (pulando EXIF).</summary>
    JpegTail,
    /// <summary>Usa o analisador estrutural do FileCarver (PNG, GIF, MP4/MOV/HEIC).</summary>
    CarverMeasure,
    /// <summary>Tamanho no cabeçalho BMP (offset 2).</summary>
    BmpHeader,
    /// <summary>Tamanho RIFF (offset 4) + 8: WebP, AVI, WAV.</summary>
    RiffHeader,
    /// <summary>"%%EOF" no último 1 KB.</summary>
    PdfTail,
    /// <summary>End of Central Directory terminando exatamente no fim.</summary>
    ZipTail
}

/// <summary>Assinatura (magic bytes) de um tipo de arquivo.</summary>
public sealed class SignatureProfile
{
    public required string Name { get; init; }
    public required string[] Extensions { get; init; }
    public required Func<byte[], bool> Match { get; init; }
    public SizeCheckKind SizeCheck { get; init; } = SizeCheckKind.None;
    public SignatureKind CarveKind { get; init; } = SignatureKind.None;
}

/// <summary>Tabela única de assinaturas, usada na reconstrução de clusters e na verificação após gravar.</summary>
public static class FileSignatures
{
    private static bool At(byte[] h, int offset, params byte[] magic) =>
        h.Length >= offset + magic.Length && h.AsSpan(offset, magic.Length).SequenceEqual(magic);

    private static bool Ascii(byte[] h, int offset, string text) =>
        h.Length >= offset + text.Length && h.AsSpan(offset, text.Length).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(text));

    public static bool IsValidJpegHeader(byte[] h) =>
        h.Length >= 4 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF &&
        h[3] is (>= 0xE0 and <= 0xEF) or 0xDB or (>= 0xC0 and <= 0xC4) or 0xFE or 0xDD;

    private static readonly SignatureProfile[] Profiles =
    {
        new() { Name = "JPEG", Extensions = new[] { ".jpg", ".jpeg", ".jpe", ".jfif" }, Match = IsValidJpegHeader,
                SizeCheck = SizeCheckKind.JpegTail, CarveKind = SignatureKind.Jpeg },
        new() { Name = "PNG", Extensions = new[] { ".png" }, Match = h => At(h, 0, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A),
                SizeCheck = SizeCheckKind.CarverMeasure, CarveKind = SignatureKind.Png },
        new() { Name = "GIF", Extensions = new[] { ".gif" }, Match = h => Ascii(h, 0, "GIF87a") || Ascii(h, 0, "GIF89a"),
                SizeCheck = SizeCheckKind.CarverMeasure, CarveKind = SignatureKind.Gif },
        new() { Name = "BMP", Extensions = new[] { ".bmp", ".dib" }, Match = h => Ascii(h, 0, "BM") && At(h, 6, 0, 0, 0, 0),
                SizeCheck = SizeCheckKind.BmpHeader },
        new() { Name = "WebP", Extensions = new[] { ".webp" }, Match = h => Ascii(h, 0, "RIFF") && Ascii(h, 8, "WEBP"),
                SizeCheck = SizeCheckKind.RiffHeader },
        new() { Name = "PDF", Extensions = new[] { ".pdf" }, Match = h => Ascii(h, 0, "%PDF-"), SizeCheck = SizeCheckKind.PdfTail },
        new() { Name = "ZIP/Office", Extensions = new[] { ".zip", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub", ".jar", ".apk" },
                Match = h => At(h, 0, 0x50, 0x4B, 0x03, 0x04), SizeCheck = SizeCheckKind.ZipTail },
        new() { Name = "MP4/MOV/HEIC", Extensions = new[] { ".mp4", ".m4v", ".m4a", ".mov", ".3gp", ".3g2", ".heic", ".heif", ".avif" },
                Match = h => Ascii(h, 4, "ftyp"), SizeCheck = SizeCheckKind.CarverMeasure, CarveKind = SignatureKind.Ftyp },
        new() { Name = "AVI", Extensions = new[] { ".avi" }, Match = h => Ascii(h, 0, "RIFF") && Ascii(h, 8, "AVI "),
                SizeCheck = SizeCheckKind.RiffHeader },
        new() { Name = "WAV", Extensions = new[] { ".wav" }, Match = h => Ascii(h, 0, "RIFF") && Ascii(h, 8, "WAVE"),
                SizeCheck = SizeCheckKind.RiffHeader },
        new() { Name = "WMV/ASF", Extensions = new[] { ".wmv", ".wma", ".asf" },
                Match = h => At(h, 0, 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11) },
        new() { Name = "MP3", Extensions = new[] { ".mp3" },
                Match = h => Ascii(h, 0, "ID3") || (h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0) },
        new() { Name = "Office antigo (OLE)", Extensions = new[] { ".doc", ".xls", ".ppt", ".pps", ".msg", ".vsd" },
                Match = h => At(h, 0, 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1) },
        new() { Name = "RAR", Extensions = new[] { ".rar" }, Match = h => At(h, 0, 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07) },
        new() { Name = "7z", Extensions = new[] { ".7z" }, Match = h => At(h, 0, 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C) },
        new() { Name = "TIFF/RAW", Extensions = new[] { ".tif", ".tiff", ".dng", ".nef", ".cr2", ".arw" },
                Match = h => At(h, 0, 0x49, 0x49, 0x2A, 0x00) || At(h, 0, 0x4D, 0x4D, 0x00, 0x2A) },
        new() { Name = "MKV/WebM", Extensions = new[] { ".mkv", ".webm" }, Match = h => At(h, 0, 0x1A, 0x45, 0xDF, 0xA3) },
        new() { Name = "FLAC", Extensions = new[] { ".flac" }, Match = h => Ascii(h, 0, "fLaC") },
        new() { Name = "OGG", Extensions = new[] { ".ogg", ".oga", ".opus" }, Match = h => Ascii(h, 0, "OggS") },
        new() { Name = "RTF", Extensions = new[] { ".rtf" }, Match = h => Ascii(h, 0, "{\\rtf") },
        new() { Name = "PSD", Extensions = new[] { ".psd" }, Match = h => Ascii(h, 0, "8BPS") }
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".csv", ".log", ".xml", ".html", ".htm", ".json", ".ini", ".md", ".srt", ".cfg", ".bat", ".js", ".css" };

    public static SignatureProfile? ForExtension(string extension)
    {
        string ext = extension.ToLowerInvariant();
        return Profiles.FirstOrDefault(p => p.Extensions.Contains(ext));
    }

    /// <summary>Primeiro tipo conhecido cujo cabeçalho aparece nos bytes (ignora MP3, que é fraco demais).</summary>
    public static SignatureProfile? Detect(byte[] head) =>
        Profiles.FirstOrDefault(p => p.Name != "MP3" && p.Match(head));

    public static bool IsTextExtension(string extension) => TextExtensions.Contains(extension);
}

/// <summary>
/// Reconstrói a parte alta (FstClusHI) do cluster inicial de arquivos apagados. O Windows zera esse campo
/// ao apagar em alguns casos; testamos os poucos candidatos possíveis (k &lt;&lt; 16 | LO) e escolhemos pela
/// assinatura, pelo tamanho estrutural, pela proximidade da pasta e pelo estado na FAT.
/// </summary>
public sealed class Fat32ClusterReconstructor
{
    private const long SizeTolerance = 4096;
    private const long MeasureSlack = 64 * 1024;

    private readonly Win32VolumeReader _reader;
    private readonly Fat32BootSector _bpb;
    private readonly Fat32FatTable _fat;
    private readonly FileCarver _measurer;
    private readonly Dictionary<uint, string> _claimedBy = new();

    private sealed record Candidate(uint Cluster, int High, int Score, bool Free, string? ClaimedBy, int Proximity, string? Detail);

    public Fat32ClusterReconstructor(Win32VolumeReader reader, Fat32BootSector bpb, Fat32FatTable fat)
    {
        _reader = reader;
        _bpb = bpb;
        _fat = fat;
        _measurer = new FileCarver(reader, bpb); // instância própria: não mexe nos contadores do carving
    }

    /// <summary>Registra clusters já atribuídos (por exemplo, os do índice) para evitar atribuições duplicadas.</summary>
    public void Claim(uint cluster, string owner)
    {
        if (cluster >= 2) _claimedBy.TryAdd(cluster, owner);
    }

    private int MaxHigh => (int)(_bpb.MaxValidCluster >> 16);

    private static string ExtensionOf(DeletedFileEntry e)
    {
        string ext = Path.GetExtension(e.DisplayName);
        return ext.Length > 0 ? ext : Path.GetExtension(e.ShortName);
    }

    /// <summary>Verifica o cluster gravado e, se a parte alta parece zerada, procura o cluster real.</summary>
    public void Process(DeletedFileEntry e)
    {
        try
        {
            ProcessCore(e);
        }
        catch (IOException ex)
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.NaoVerificavel;
            e.ReconstructionNote = $"Não foi possível verificar o cluster: {ex.Message}";
        }
        if (e.FirstCluster >= 2) Claim(e.FirstCluster, e.FullPath);
    }

    private void ProcessCore(DeletedFileEntry e)
    {
        e.ReconstructedFirstCluster = null;
        e.FirstCluster = e.RawFirstCluster;
        if (e.FileSize == 0 || e.RawFirstCluster == 0)
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.NaoAplicavel;
            return;
        }

        string ext = ExtensionOf(e);
        SignatureProfile? profile = FileSignatures.ForExtension(ext);
        uint raw = e.RawFirstCluster;
        ushort lo = e.RawClusterLow;
        int parentHigh = (int)(e.ParentCluster >> 16);
        bool highZeroed = e.RawClusterHigh == 0 && lo != 0;

        if (profile is null)
        {
            HandleUnverifiable(e, ext, highZeroed, parentHigh);
            return;
        }

        Candidate? rawCandidate = Evaluate(e, profile, raw, e.RawClusterHigh, parentHigh);

        // Mantém o original quando a parte alta não estava zerada, quando ele confere com o tamanho exato,
        // ou quando a pasta está abaixo de 256 MB e o original tem a assinatura certa.
        bool keepRaw = !highZeroed ||
                       rawCandidate is { Score: >= 4 } ||
                       (rawCandidate is { Score: >= 2 } && parentHigh == 0);
        if (keepRaw)
        {
            SetOriginal(e, rawCandidate, profile);
            return;
        }

        var candidates = new List<Candidate>();
        if (rawCandidate is not null) candidates.Add(rawCandidate);
        for (int k = 1; k <= MaxHigh; k++)
        {
            Candidate? c = Evaluate(e, profile, ((uint)k << 16) | lo, k, parentHigh);
            if (c is not null) candidates.Add(c);
        }

        var matches = candidates.Where(c => c.Score > 0).ToList();
        if (matches.Count == 0)
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.NaoEncontrado;
            e.MagicBytePrecheckOK = false;
            e.ReconstructionNote =
                $"Nenhum dos {MaxHigh + 1} clusters possíveis com LO 0x{lo:X4} tem a assinatura {profile.Name}. Possível sobrescrita.";
            return;
        }

        int top = matches.Max(m => m.Score);
        var best = matches.Where(m => m.Score == top).ToList();
        var unclaimed = best.Where(m => m.ClaimedBy is null).ToList();
        if (unclaimed.Count > 0) best = unclaimed;
        // Em empate, o cluster gravado (k = 0) tem preferência: só é trocado quando outro confere melhor.
        best = best.OrderByDescending(m => m.Cluster == raw).ThenBy(m => m.Proximity)
                   .ThenByDescending(m => m.Free).ThenBy(m => m.Cluster).ToList();

        Candidate chosen = best[0];
        bool tie = chosen.Cluster != raw && best.Count > 1 &&
                   best[1].Proximity == chosen.Proximity && best[1].Free == chosen.Free;

        e.MagicBytePrecheckOK = true;
        if (chosen.Cluster == raw)
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.OriginalOK;
            e.ReconstructionNote = top == 1
                ? "A assinatura confere, mas o tamanho estrutural difere do registrado."
                : chosen.Detail;
            return;
        }

        e.ReconstructedFirstCluster = chosen.Cluster;
        e.FirstCluster = chosen.Cluster;
        string move = $"Cluster {raw:N0} → {chosen.Cluster:N0} (HI {chosen.High}, LO 0x{lo:X4})";

        if (chosen.ClaimedBy is not null)
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.Ambiguo;
            e.ReconstructionNote = $"{move}. Este cluster também foi atribuído a {chosen.ClaimedBy}.";
        }
        else if (tie)
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.Ambiguo;
            e.ReconstructionNote = $"{move}. Outros {best.Count - 1} cluster(s) conferem igualmente.";
        }
        else if (best.Count > 1 || top < 2)
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.ReconstruidoProximoDaPasta;
            e.ReconstructionNote = top < 2
                ? $"{move}. A assinatura confere, mas o tamanho estrutural difere do registrado."
                : $"{move}. Escolhido pela proximidade da pasta entre {best.Count} candidatos.";
        }
        else
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.ReconstruidoConfirmado;
            e.ReconstructionNote = $"{move}. {chosen.Detail ?? "Assinatura confere."}";
        }
    }

    private static void SetOriginal(DeletedFileEntry e, Candidate? raw, SignatureProfile profile)
    {
        if (raw is null || raw.Score == 0)
        {
            e.ClusterReconstruction = ClusterReconstructionStatus.NaoEncontrado;
            e.MagicBytePrecheckOK = false;
            e.ReconstructionNote = raw is null
                ? "O cluster gravado está fora dos limites do volume."
                : $"O cluster gravado não começa com a assinatura {profile.Name}. Possível sobrescrita.";
            return;
        }
        e.ClusterReconstruction = ClusterReconstructionStatus.OriginalOK;
        e.MagicBytePrecheckOK = true;
        e.ReconstructionNote = raw.Score == 1
            ? "A assinatura confere, mas o tamanho estrutural difere do registrado."
            : raw.Detail;
    }

    private void HandleUnverifiable(DeletedFileEntry e, string ext, bool highZeroed, int parentHigh)
    {
        e.MagicBytePrecheckOK = null;
        e.ClusterReconstruction = ClusterReconstructionStatus.NaoVerificavel;
        if (!highZeroed || parentHigh == 0) return;

        // A pasta está acima de 256 MB e o HI veio zerado: confere se o cluster original parece o lugar errado.
        bool rawLooksWrong = true;
        if (FitsInVolume(e.RawFirstCluster, e.FileSize))
        {
            byte[] head = ReadHead(e.RawFirstCluster);
            rawLooksWrong = FileSignatures.Detect(head) is not null ||
                            (FileSignatures.IsTextExtension(ext) && !MostlyPrintable(head));
        }

        uint estimate = ((uint)parentHigh << 16) | e.RawClusterLow;
        if (rawLooksWrong && FitsInVolume(estimate, e.FileSize))
        {
            e.ReconstructedFirstCluster = estimate;
            e.FirstCluster = estimate;
            e.ClusterReconstruction = ClusterReconstructionStatus.EstimadoPelaPasta;
            e.ReconstructionNote =
                $"Estimado pela pasta (HI={parentHigh}, não verificável): cluster {e.RawFirstCluster:N0} → {estimate:N0}.";
        }
        else
        {
            e.ReconstructionNote = $"A parte alta (FstClusHI) pode ter sido zerada; a pasta fica no HI {parentHigh}.";
        }
    }

    private bool FitsInVolume(uint cluster, uint fileSize)
    {
        if (!_bpb.IsValidDataCluster(cluster)) return false;
        long needed = Math.Max(1, ((long)fileSize + _bpb.ClusterSizeBytes - 1) / _bpb.ClusterSizeBytes);
        return (long)cluster + needed - 1 <= _bpb.MaxValidCluster;
    }

    private byte[] ReadHead(uint cluster) =>
        _reader.ReadBytes(_bpb.ClusterToByteOffset(cluster), Math.Min(512, (int)_bpb.ClusterSizeBytes));

    private static bool MostlyPrintable(byte[] head)
    {
        if (head.Length == 0) return false;
        int printable = head.Count(b => b is 0x09 or 0x0A or 0x0D || (b >= 0x20 && b != 0x7F));
        return printable >= head.Length * 0.9;
    }

    /// <summary>Lê só o cabeçalho do candidato e pontua: 0 sem assinatura, 1 assinatura com tamanho divergente,
    /// 2 assinatura (tamanho não verificável), 3 tamanho confere com tolerância, 4 tamanho exato.</summary>
    private Candidate? Evaluate(DeletedFileEntry e, SignatureProfile profile, uint cluster, int high, int parentHigh)
    {
        if (!FitsInVolume(cluster, e.FileSize)) return null;

        byte[] head;
        try { head = ReadHead(cluster); }
        catch (IOException) { return null; }

        int score = 0;
        string? detail = null;
        if (profile.Match(head))
            (score, detail) = ScoreSize(profile, cluster, e.FileSize, head);

        bool free;
        try { free = Fat32FatTable.IsFree(_fat.GetEntry(cluster)); }
        catch (IOException) { free = false; }

        _claimedBy.TryGetValue(cluster, out string? claimedBy);
        int proximity = high == parentHigh ? 0 : high == parentHigh + 1 ? 1 : 2 + Math.Abs(high - parentHigh);
        return new Candidate(cluster, high, score, free, claimedBy, proximity, detail);
    }

    private (int Score, string? Detail) ScoreSize(SignatureProfile profile, uint cluster, uint fileSize, byte[] head)
    {
        long start = _bpb.ClusterToByteOffset(cluster);
        long end = start + fileSize;

        switch (profile.SizeCheck)
        {
            case SizeCheckKind.BmpHeader:
                return head.Length >= 6 && BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(2, 4)) == fileSize
                    ? (4, "Assinatura e tamanho do cabeçalho BMP conferem.")
                    : (1, null);

            case SizeCheckKind.RiffHeader:
                return head.Length >= 8 && (long)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4, 4)) + 8 == fileSize
                    ? (4, "Assinatura e tamanho RIFF conferem.")
                    : (1, null);

            case SizeCheckKind.JpegTail:
            {
                if (fileSize >= 4)
                {
                    byte[] tail = _reader.ReadBytes(end - 2, 2);
                    if (tail.Length == 2 && tail[0] == 0xFF && tail[1] == 0xD9)
                    {
                        // FF D9 no fim exato; confirma pela estrutura que não é só coincidência (miniatura EXIF etc.).
                        int walk = JpegWalkScore(cluster, fileSize);
                        return walk >= 3
                            ? (4, "Assinatura JPEG e marcador de fim (FF D9) no tamanho exato.")
                            : (3, "Assinatura JPEG e FF D9 no tamanho exato (estrutura não confirmada).");
                    }
                }
                int score = JpegWalkScore(cluster, fileSize);
                return score >= 3
                    ? (score, "Assinatura JPEG e tamanho estrutural (segmentos) conferem.")
                    : (1, null);
            }

            case SizeCheckKind.PdfTail:
            {
                int n = (int)Math.Min(1024, fileSize);
                byte[] tail = _reader.ReadBytes(end - n, n);
                return tail.AsSpan().IndexOf("%%EOF"u8) >= 0 ? (4, "Assinatura PDF e %%EOF no fim conferem.") : (1, null);
            }

            case SizeCheckKind.ZipTail:
            {
                int n = (int)Math.Min(1024 + 22, fileSize);
                byte[] tail = _reader.ReadBytes(end - n, n);
                for (int i = tail.Length - 22; i >= 0; i--)
                {
                    if (tail[i] != 0x50 || tail[i + 1] != 0x4B || tail[i + 2] != 0x05 || tail[i + 3] != 0x06) continue;
                    int comment = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                    if (i + 22 + comment == tail.Length) return (4, "Assinatura ZIP e diretório central no fim conferem.");
                }
                return (1, null);
            }

            case SizeCheckKind.CarverMeasure:
            {
                var measured = _measurer.Measure(start, profile.CarveKind, fileSize + MeasureSlack);
                int score = measured is { } m ? SizeScore(m.Size, fileSize) : 1;
                return score >= 3 ? (score, $"Assinatura {profile.Name} e tamanho estrutural conferem.") : (1, null);
            }

            default:
                return (2, null);
        }
    }

    /// <summary>4 = tamanho exato; 3 = diferença de até 4 KB sem mudar o número de clusters; 1 = diverge.</summary>
    private int SizeScore(long measured, long fileSize)
    {
        if (measured == fileSize) return 4;
        long cs = _bpb.ClusterSizeBytes;
        bool sameClusters = (measured + cs - 1) / cs == (fileSize + cs - 1) / cs;
        return Math.Abs(measured - fileSize) <= SizeTolerance && sameClusters ? 3 : 1;
    }

    /// <summary>Percorre os segmentos JPEG (pulando a miniatura EXIF) e compara o fim real com o tamanho registrado.</summary>
    private int JpegWalkScore(uint cluster, uint fileSize)
    {
        var measured = _measurer.Measure(_bpb.ClusterToByteOffset(cluster), SignatureKind.Jpeg, fileSize + MeasureSlack);
        return measured is { Clean: true } m ? SizeScore(m.Size, fileSize) : 1;
    }
}

