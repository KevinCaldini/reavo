using System.Buffers.Binary;
using System.Text;

namespace RecuperadorDisco;

/// <summary>Categoria de um arquivo achado por assinatura.</summary>
public enum CarvedCategory
{
    Fotos,
    PDFs,
    Videos,
    DocsZip
}

/// <summary>Tipo de cabeçalho reconhecido no início de um cluster.</summary>
public enum SignatureKind
{
    None,
    Jpeg,
    Png,
    Gif,
    Bmp,
    WebP,
    Pdf,
    Ftyp,
    Zip
}

/// <summary>
/// Metadados de um arquivo achado por assinatura. Nenhum conteúdo fica em memória:
/// os bytes só são lidos na hora de gravar.
/// </summary>
public sealed class CarvedFile
{
    public int Index { get; set; }
    public required string Extension { get; init; }
    public required CarvedCategory Category { get; init; }
    public uint StartCluster { get; init; }
    public long StartByteOffset { get; init; }
    public long EstimatedSizeBytes { get; init; }
    public bool CleanEndFound { get; init; }
    public string? Note { get; init; }
    public bool AlreadyInIndex { get; set; }

    /// <summary>Caminho original conhecido quando o achado já está no índice (ex.: "\fotos para imprimir\IMG_01.jpg").</summary>
    public string? IndexName { get; set; }

    public long BusyClusters { get; set; }

    public string TypeLabel => Extension.TrimStart('.').ToUpperInvariant();

    public string FileName
    {
        get
        {
            string prefix = Category switch
            {
                CarvedCategory.Fotos => "foto",
                CarvedCategory.Videos => "video",
                _ => "doc"
            };
            return $"{prefix}_{Index:D4}_c{StartCluster:D6}{Extension}";
        }
    }

    public string FolderName => Category switch
    {
        CarvedCategory.Fotos => "Carved_Fotos",
        CarvedCategory.PDFs => "Carved_PDFs",
        CarvedCategory.Videos => "Carved_Videos",
        _ => "Carved_DocsZip"
    };

    public static string CategoryText(CarvedCategory category) => category switch
    {
        CarvedCategory.Fotos => "Fotos",
        CarvedCategory.PDFs => "PDFs",
        CarvedCategory.Videos => "Vídeos",
        _ => "Docs/ZIP"
    };
}

/// <summary>Contadores de diagnóstico dos cabeçalhos JPEG (FF D8 FF) encontrados.</summary>
public sealed class JpegDiagnostics
{
    public long RawHits { get; set; }
    public long Accepted { get; set; }
    public long TruncatedNoEoi { get; set; }
    public long RejectedInvalidMarker { get; set; }
    public long RejectedMissingSos { get; set; }
    public long RejectedTooSmall { get; set; }
    public long ReadErrors { get; set; }
}

/// <summary>
/// Janela de leitura sobre o volume, em blocos de 1 MB alinhados ao setor e com 64 KB de sobreposição,
/// para que cabeçalhos e padrões na divisa entre blocos nunca sejam perdidos.
/// </summary>
internal sealed class VolumeWindow
{
    public const int BlockSize = 1 << 20;
    public const int Overlap = 64 * 1024;
    private const int MaxBlocks = 8;

    private readonly Win32VolumeReader _reader;
    private readonly Dictionary<long, byte[]> _blocks = new();
    private readonly Queue<long> _order = new();

    public long Limit { get; }

    public VolumeWindow(Win32VolumeReader reader, long limit)
    {
        _reader = reader;
        Limit = limit;
    }

    private byte[] Block(long index)
    {
        if (_blocks.TryGetValue(index, out byte[]? block)) return block;
        long start = index * BlockSize;
        int length = (int)Math.Max(0, Math.Min(BlockSize + Overlap, Limit - start));
        block = length == 0 ? Array.Empty<byte>() : _reader.ReadBytes(start, length);
        if (_blocks.Count >= MaxBlocks) _blocks.Remove(_order.Dequeue());
        _blocks[index] = block;
        _order.Enqueue(index);
        return block;
    }

    public int ByteAt(long pos)
    {
        if (pos < 0 || pos >= Limit) return -1;
        long index = pos / BlockSize;
        byte[] block = Block(index);
        int i = (int)(pos - index * BlockSize);
        return i < block.Length ? block[i] : -1;
    }

    public bool TryRead(long pos, Span<byte> destination)
    {
        if (destination.Length > Overlap) throw new ArgumentOutOfRangeException(nameof(destination));
        if (pos < 0 || pos + destination.Length > Limit) return false;
        long index = pos / BlockSize;
        byte[] block = Block(index);
        int i = (int)(pos - index * BlockSize);
        if (i + destination.Length > block.Length) return false;
        block.AsSpan(i, destination.Length).CopyTo(destination);
        return true;
    }

    /// <summary>Posição absoluta da primeira ocorrência de <paramref name="pattern"/> que começa em [from, to), ou -1.</summary>
    public long IndexOf(ReadOnlySpan<byte> pattern, long from, long to)
    {
        to = Math.Min(to, Limit);
        while (from < to)
        {
            long index = from / BlockSize;
            long blockStart = index * BlockSize;
            byte[] block = Block(index);
            int i = (int)(from - blockStart);
            if (i >= block.Length) return -1;

            long searchEnd = Math.Min(blockStart + BlockSize, to);
            int regionEnd = (int)Math.Min(block.Length, searchEnd - blockStart + pattern.Length - 1);
            if (regionEnd > i)
            {
                int k = block.AsSpan(i, regionEnd - i).IndexOf(pattern);
                if (k >= 0 && blockStart + i + k < searchEnd) return blockStart + i + k;
            }
            from = searchEnd;
        }
        return -1;
    }
}

/// <summary>
/// Recuperação por assinatura (file carving) alinhada a clusters. Cada formato tem um analisador
/// estrutural que encontra o fim real do arquivo; tudo tem limite de tamanho e progresso garantido.
/// </summary>
public sealed class FileCarver
{
    private const long KB = 1024;
    private const long MB = 1024 * 1024;

    private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] PdfEof = "%%EOF"u8.ToArray();
    private static readonly byte[] PdfStartXref = "startxref"u8.ToArray();
    private static readonly byte[] ZipEocd = { 0x50, 0x4B, 0x05, 0x06 };
    private static readonly byte[] JpegFf = { 0xFF };

    private static readonly HashSet<string> IsoBoxes = new(StringComparer.Ordinal)
    {
        "ftyp", "moov", "mdat", "free", "skip", "wide", "uuid", "meta", "udta", "pdin",
        "moof", "mfra", "styp", "sidx", "iprp", "iinf", "iloc", "iref", "idat"
    };

    private static readonly HashSet<string> HeicBrands = new(StringComparer.Ordinal)
        { "heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs" };

    private static readonly HashSet<string> HeifBrands = new(StringComparer.Ordinal)
        { "mif1", "msf1", "heif" };

    private readonly IClusterGeometry _bpb;
    private readonly VolumeWindow _w;

    public JpegDiagnostics Jpeg { get; } = new();

    /// <summary>Quantidade aceita por tipo (JPG, PNG, HEIC...).</summary>
    public Dictionary<string, int> CountsByType { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cabeçalhos rejeitados por tipo (exceto JPEG, que tem contadores próprios).</summary>
    public Dictionary<string, int> RejectedByType { get; } = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Outcome(string Extension, CarvedCategory Category, long Size, bool Clean, string? Note);

    public FileCarver(Win32VolumeReader reader, IClusterGeometry bpb)
    {
        _bpb = bpb;
        _w = new VolumeWindow(reader, bpb.DataEndByte);
    }

    /// <summary>Reconhece um cabeçalho suportado nos primeiros bytes de um cluster.</summary>
    public static SignatureKind DetectHeader(ReadOnlySpan<byte> h)
    {
        if (h.Length < 12) return SignatureKind.None;
        if (h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return SignatureKind.Jpeg;
        if (h.Length >= 8 && h[..8].SequenceEqual(PngMagic)) return SignatureKind.Png;
        if (h[0] == 'G' && h[1] == 'I' && h[2] == 'F' && h[3] == '8' && (h[4] == '7' || h[4] == '9') && h[5] == 'a')
            return SignatureKind.Gif;
        if (h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F' && h[8] == 'W' && h[9] == 'E' && h[10] == 'B' && h[11] == 'P')
            return SignatureKind.WebP;
        if (h[0] == '%' && h[1] == 'P' && h[2] == 'D' && h[3] == 'F' && h[4] == '-') return SignatureKind.Pdf;
        if (h[4] == 'f' && h[5] == 't' && h[6] == 'y' && h[7] == 'p') return SignatureKind.Ftyp;
        if (h[0] == 0x50 && h[1] == 0x4B && h[2] == 0x03 && h[3] == 0x04) return SignatureKind.Zip;
        if (h[0] == 'B' && h[1] == 'M' && h[6] == 0 && h[7] == 0 && h[8] == 0 && h[9] == 0) return SignatureKind.Bmp;
        return SignatureKind.None;
    }

    /// <summary>Analisa o arquivo que começa no cluster. Retorna null se o cabeçalho não se confirmar.</summary>
    public CarvedFile? TryCarve(uint cluster, SignatureKind kind)
    {
        long s = _bpb.ClusterToByteOffset(cluster);
        if (kind == SignatureKind.Jpeg) Jpeg.RawHits++;

        Outcome? r;
        try
        {
            r = kind switch
            {
                SignatureKind.Jpeg => CarveJpeg(s),
                SignatureKind.Png => CarvePng(s),
                SignatureKind.Gif => CarveGif(s),
                SignatureKind.Bmp => CarveBmp(s),
                SignatureKind.WebP => CarveWebP(s),
                SignatureKind.Pdf => CarvePdf(s),
                SignatureKind.Ftyp => CarveFtyp(s),
                SignatureKind.Zip => CarveZip(s),
                _ => null
            };
        }
        catch (IOException)
        {
            if (kind == SignatureKind.Jpeg) Jpeg.ReadErrors++;
            else Reject(kind);
            return null;
        }

        if (r is null)
        {
            if (kind != SignatureKind.Jpeg) Reject(kind);
            return null;
        }

        var carved = new CarvedFile
        {
            Extension = r.Extension,
            Category = r.Category,
            StartCluster = cluster,
            StartByteOffset = s,
            EstimatedSizeBytes = r.Size,
            CleanEndFound = r.Clean,
            Note = r.Note
        };
        CountsByType[carved.TypeLabel] = CountsByType.GetValueOrDefault(carved.TypeLabel) + 1;
        return carved;
    }

    private void Reject(SignatureKind kind)
    {
        string key = kind.ToString().ToUpperInvariant();
        RejectedByType[key] = RejectedByType.GetValueOrDefault(key) + 1;
    }

    /// <summary>Limite de tamanho temporário usado por <see cref="Measure"/> (substitui o limite do formato).</summary>
    private long? _capOverride;

    private long Cap(long typeCap) => _capOverride ?? typeCap;

    private long Limit(long start, long cap) => Math.Min(start + Cap(cap), _w.Limit);

    /// <summary>
    /// Mede o tamanho estrutural de um arquivo que começa em <paramref name="startByte"/> (mesmos analisadores
    /// do carving, inclusive o que pula miniaturas EXIF), sem ultrapassar <paramref name="cap"/> bytes.
    /// </summary>
    internal (long Size, bool Clean)? Measure(long startByte, SignatureKind kind, long cap)
    {
        _capOverride = cap;
        try
        {
            Outcome? r = kind switch
            {
                SignatureKind.Jpeg => CarveJpeg(startByte),
                SignatureKind.Png => CarvePng(startByte),
                SignatureKind.Gif => CarveGif(startByte),
                SignatureKind.Bmp => CarveBmp(startByte),
                SignatureKind.WebP => CarveWebP(startByte),
                SignatureKind.Pdf => CarvePdf(startByte),
                SignatureKind.Ftyp => CarveFtyp(startByte),
                SignatureKind.Zip => CarveZip(startByte),
                _ => null
            };
            return r is null ? null : (r.Size, r.Clean);
        }
        catch (IOException)
        {
            return null;
        }
        finally
        {
            _capOverride = null;
        }
    }

    private ushort BE16(long pos)
    {
        Span<byte> b = stackalloc byte[2];
        if (!_w.TryRead(pos, b)) throw new EndOfStreamException();
        return BinaryPrimitives.ReadUInt16BigEndian(b);
    }

    // ------------------------------------------------------------------
    // JPEG: percorre os segmentos (pulando EXIF/miniaturas) até o EOI real
    // ------------------------------------------------------------------

    private static bool IsValidJpegByte3(int b) =>
        b is (>= 0xE0 and <= 0xEF) or 0xDB or (>= 0xC0 and <= 0xC4) or 0xFE or 0xDD;

    private Outcome? CarveJpeg(long s)
    {
        if (!IsValidJpegByte3(_w.ByteAt(s + 3)))
        {
            Jpeg.RejectedInvalidMarker++;
            return null;
        }

        long limit = Limit(s, 25 * MB);
        long pos = s + 2;
        bool sawSos = false;
        bool truncated = false;
        long end = -1;
        int segments = 0;

        while (true)
        {
            if (pos >= limit) { truncated = true; end = limit; break; }
            if (++segments > 200_000)
            {
                Jpeg.RejectedInvalidMarker++;
                return null;
            }

            long markerPos = pos;
            if (_w.ByteAt(pos) != 0xFF)
            {
                if (!sawSos)
                {
                    Jpeg.RejectedInvalidMarker++;
                    return null;
                }
                truncated = true;
                end = markerPos;
                break;
            }

            while (pos < limit && _w.ByteAt(pos) == 0xFF) pos++; // bytes de preenchimento
            if (pos >= limit) { truncated = true; end = limit; break; }
            int m = _w.ByteAt(pos);
            pos++;

            if (m == 0xD9)
            {
                if (!sawSos)
                {
                    Jpeg.RejectedMissingSos++;
                    return null;
                }
                end = pos;
                break;
            }
            if (m == 0x01 || m is >= 0xD0 and <= 0xD7) continue; // marcadores sem tamanho
            if (m < 0xC0 || m == 0xD8)
            {
                if (!sawSos)
                {
                    Jpeg.RejectedInvalidMarker++;
                    return null;
                }
                truncated = true; // outro arquivo começou ou estrutura quebrada
                end = markerPos;
                break;
            }

            // Segmento com tamanho (APPn/EXIF, DQT, SOFn, DHT, DRI, COM, SOS...): pula o conteúdo inteiro,
            // inclusive a miniatura EXIF com seu próprio FF D8 ... FF D9.
            if (pos + 2 > limit) { truncated = true; end = limit; break; }
            int len = BE16(pos);
            if (len < 2)
            {
                if (!sawSos)
                {
                    Jpeg.RejectedInvalidMarker++;
                    return null;
                }
                truncated = true;
                end = markerPos;
                break;
            }
            pos += len;

            if (m == 0xDA)
            {
                sawSos = true;
                // Dados comprimidos: procura o próximo marcador real (ignora FF 00 e RSTn).
                while (true)
                {
                    long ff = _w.IndexOf(JpegFf, pos, limit);
                    if (ff < 0) { pos = limit; break; }
                    int n = _w.ByteAt(ff + 1);
                    if (n < 0) { pos = limit; break; }
                    if (n == 0x00 || n is >= 0xD0 and <= 0xD7) { pos = ff + 2; continue; }
                    if (n == 0xFF) { pos = ff + 1; continue; }
                    pos = ff;
                    break;
                }
            }
        }

        if (!sawSos)
        {
            Jpeg.RejectedMissingSos++;
            return null;
        }

        long size = end - s;
        if (size < 4 * KB)
        {
            Jpeg.RejectedTooSmall++;
            return null;
        }

        if (!truncated)
        {
            Jpeg.Accepted++;
            return new Outcome(".jpg", CarvedCategory.Fotos, size, true, null);
        }

        Jpeg.TruncatedNoEoi++;
        return new Outcome(".jpg", CarvedCategory.Fotos, size, false,
            "Foto sem marcador de fim (EOI): pode estar incompleta ou cortada.");
    }

    // ------------------------------------------------------------------
    // PNG: percorre os chunks até o IEND
    // ------------------------------------------------------------------

    private Outcome? CarvePng(long s)
    {
        long limit = Limit(s, 50 * MB);
        long pos = s + 8;
        int chunks = 0;
        Span<byte> h = stackalloc byte[8];

        while (true)
        {
            if (pos + 12 > limit || !_w.TryRead(pos, h)) break;
            uint len = BinaryPrimitives.ReadUInt32BigEndian(h);
            for (int i = 4; i < 8; i++)
                if (!char.IsAsciiLetter((char)h[i])) return null;
            string type = Encoding.ASCII.GetString(h[4..8]);

            if (chunks == 0 && (type != "IHDR" || len != 13)) return null;
            if (len > 50 * MB) return null;

            long next = pos + 12 + len;
            if (next > limit) break;
            chunks++;
            if (type == "IEND")
                return new Outcome(".png", CarvedCategory.Fotos, next - s, true, null);
            pos = next;
        }

        return chunks >= 2
            ? new Outcome(".png", CarvedCategory.Fotos, pos - s, false, "PNG sem o bloco final (IEND): pode estar incompleto.")
            : null;
    }

    // ------------------------------------------------------------------
    // GIF: percorre blocos até o trailer 0x3B
    // ------------------------------------------------------------------

    private Outcome? CarveGif(long s)
    {
        Span<byte> h = stackalloc byte[13];
        if (!_w.TryRead(s, h)) return null;
        ushort width = BinaryPrimitives.ReadUInt16LittleEndian(h[6..8]);
        ushort height = BinaryPrimitives.ReadUInt16LittleEndian(h[8..10]);
        if (width == 0 || height == 0) return null;

        long limit = Limit(s, 25 * MB);
        long pos = s + 13;
        byte flags = h[10];
        if ((flags & 0x80) != 0) pos += 3L * (1 << ((flags & 7) + 1));

        int images = 0;
        while (pos < limit)
        {
            int b = _w.ByteAt(pos);
            if (b == 0x3B)
            {
                long size = pos + 1 - s;
                if (size < 1 * KB || images == 0) return null;
                return new Outcome(".gif", CarvedCategory.Fotos, size, true, null);
            }
            if (b == 0x21)
            {
                pos += 2;
                if (!SkipGifSubBlocks(ref pos, limit)) break;
                continue;
            }
            if (b == 0x2C)
            {
                int f = _w.ByteAt(pos + 9);
                if (f < 0) break;
                pos += 10;
                if ((f & 0x80) != 0) pos += 3L * (1 << ((f & 7) + 1));
                pos += 1; // tamanho mínimo do código LZW
                if (!SkipGifSubBlocks(ref pos, limit)) break;
                images++;
                continue;
            }
            break; // bloco inválido
        }

        long partial = Math.Min(pos, limit) - s;
        return images > 0 && partial >= 1 * KB
            ? new Outcome(".gif", CarvedCategory.Fotos, partial, false, "GIF sem o byte final (0x3B): pode estar incompleto.")
            : null;
    }

    private bool SkipGifSubBlocks(ref long pos, long limit)
    {
        while (pos < limit)
        {
            int n = _w.ByteAt(pos);
            if (n < 0) return false;
            pos++;
            if (n == 0) return true;
            pos += n;
        }
        return false;
    }

    // ------------------------------------------------------------------
    // BMP e WebP: tamanho exato no cabeçalho
    // ------------------------------------------------------------------

    private Outcome? CarveBmp(long s)
    {
        Span<byte> h = stackalloc byte[30];
        if (!_w.TryRead(s, h)) return null;
        uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian(h[2..6]);
        uint offBits = BinaryPrimitives.ReadUInt32LittleEndian(h[10..14]);
        uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(h[14..18]);

        if (fileSize < 54 || fileSize > 50 * MB) return null;
        if (offBits < 54 || offBits >= fileSize) return null;
        if (dibSize is not (12 or 40 or 52 or 56 or 108 or 124)) return null;
        if (dibSize >= 40)
        {
            int width = BinaryPrimitives.ReadInt32LittleEndian(h[18..22]);
            int height = BinaryPrimitives.ReadInt32LittleEndian(h[22..26]);
            ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(h[26..28]);
            ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(h[28..30]);
            if (width <= 0 || height == 0 || planes != 1) return null;
            if (bpp is not (1 or 4 or 8 or 16 or 24 or 32)) return null;
        }

        return ExactSize(s, fileSize, ".bmp", CarvedCategory.Fotos);
    }

    private Outcome? CarveWebP(long s)
    {
        Span<byte> h = stackalloc byte[16];
        if (!_w.TryRead(s, h)) return null;
        long total = (long)BinaryPrimitives.ReadUInt32LittleEndian(h[4..8]) + 8;
        if (total < 20 || total > 50 * MB) return null;
        string chunk = Encoding.ASCII.GetString(h[12..16]);
        if (chunk is not ("VP8 " or "VP8L" or "VP8X")) return null;
        return ExactSize(s, total, ".webp", CarvedCategory.Fotos);
    }

    private Outcome ExactSize(long s, long size, string ext, CarvedCategory category)
    {
        if (s + size <= _w.Limit) return new Outcome(ext, category, size, true, null);
        return new Outcome(ext, category, _w.Limit - s, false, "O arquivo ultrapassa o fim da área de dados: está incompleto.");
    }

    // ------------------------------------------------------------------
    // PDF: %%EOF precedido de startxref (com suporte a atualizações incrementais)
    // ------------------------------------------------------------------

    private Outcome? CarvePdf(long s)
    {
        Span<byte> h = stackalloc byte[8];
        if (!_w.TryRead(s, h)) return null;
        if (!char.IsAsciiDigit((char)h[5]) || h[6] != '.' || !char.IsAsciiDigit((char)h[7])) return null;

        long limit = Limit(s, 50 * MB);
        long searchFrom = s + 8;
        long lastEnd = -1;
        bool clean = false;

        for (int iteration = 0; iteration < 64; iteration++)
        {
            long eof = _w.IndexOf(PdfEof, searchFrom, limit);
            if (eof < 0) break;

            long end = eof + 5;
            if (_w.ByteAt(end) == '\r') end++;
            if (_w.ByteAt(end) == '\n') end++;

            lastEnd = end;
            clean = _w.IndexOf(PdfStartXref, Math.Max(s, eof - 1024), eof) >= 0;

            // Atualização incremental: depois do %%EOF vem outro objeto ("12 0 obj") ou "xref".
            long p = end;
            int skipped = 0;
            int c = _w.ByteAt(p);
            while (skipped < 16 && c is ' ' or '\r' or '\n' or '\t')
            {
                p++;
                skipped++;
                c = _w.ByteAt(p);
            }
            bool continues = c is (>= '0' and <= '9') or 'x';
            if (!continues) break;
            searchFrom = end;
        }

        if (lastEnd < 0) return null;

        long foreign = FindForeignHeader(s, lastEnd, SignatureKind.Pdf);
        if (foreign >= 0)
            return new Outcome(".pdf", CarvedCategory.PDFs, foreign - s, false,
                "Outro arquivo começa antes do fim do PDF: ele foi cortado e pode estar incompleto.");

        return new Outcome(".pdf", CarvedCategory.PDFs, lastEnd - s, clean,
            clean ? null : "%%EOF encontrado sem \"startxref\" logo antes: o fim do PDF não foi confirmado.");
    }

    // ------------------------------------------------------------------
    // MP4/MOV/HEIC/HEIF: caixas ISO BMFF de nível superior
    // ------------------------------------------------------------------

    private Outcome? CarveFtyp(long s)
    {
        Span<byte> h = stackalloc byte[16];
        if (!_w.TryRead(s, h)) return null;
        uint ftypSize = BinaryPrimitives.ReadUInt32BigEndian(h[..4]);
        if (ftypSize < 16 || ftypSize > 1024) return null;
        for (int i = 8; i < 12; i++)
            if (h[i] < 0x20 || h[i] > 0x7E) return null;
        string brand = Encoding.ASCII.GetString(h[8..12]);

        string ext;
        CarvedCategory category;
        long min, cap;
        if (HeicBrands.Contains(brand)) { ext = ".heic"; category = CarvedCategory.Fotos; min = 4 * KB; cap = 50 * MB; }
        else if (HeifBrands.Contains(brand)) { ext = ".heif"; category = CarvedCategory.Fotos; min = 4 * KB; cap = 50 * MB; }
        else if (brand == "qt  ") { ext = ".mov"; category = CarvedCategory.Videos; min = 16 * KB; cap = 500 * MB; }
        else { ext = ".mp4"; category = CarvedCategory.Videos; min = 16 * KB; cap = 500 * MB; }

        long pos = s;
        int boxes = 0;
        bool clean;
        bool sawMovie = false, sawMeta = false;

        while (true)
        {
            if (pos >= _w.Limit) { clean = true; break; }
            if (!_w.TryRead(pos, h[..8])) { clean = false; break; }

            string type = Encoding.ASCII.GetString(h[4..8]);
            if (!IsoBoxes.Contains(type)) { clean = true; break; } // o arquivo terminou

            ulong size = BinaryPrimitives.ReadUInt32BigEndian(h[..4]);
            if (size == 1)
            {
                if (!_w.TryRead(pos, h)) { clean = false; break; }
                size = BinaryPrimitives.ReadUInt64BigEndian(h[8..16]);
                if (size < 16) { clean = false; break; }
            }
            else if (size == 0 || size < 8)
            {
                clean = false; // tamanho "até o fim do arquivo" ou inválido
                break;
            }

            if ((ulong)(pos - s) + size > (ulong)Cap(cap)) { clean = false; break; }
            long next = pos + (long)size;
            if (next > _w.Limit) { clean = false; break; }

            boxes++;
            if (type is "moov" or "moof") sawMovie = true;
            if (type == "meta") sawMeta = true;
            pos = next;
        }

        if (boxes < 2) return null;
        long total = pos - s;
        if (total < min) return null;

        bool isPhoto = category == CarvedCategory.Fotos;
        string? note = null;
        if (!clean)
            note = "A estrutura do arquivo não terminou de forma limpa (limite, tamanho inválido ou fim da área de dados).";
        else if (isPhoto ? !sawMeta : !sawMovie)
        {
            clean = false;
            note = isPhoto
                ? "Foto HEIC/HEIF sem o bloco \"meta\": pode estar incompleta."
                : "Vídeo sem o bloco \"moov\": pode não abrir em todos os players.";
        }

        return new Outcome(ext, category, total, clean, note);
    }

    // ------------------------------------------------------------------
    // ZIP / Office: procura o End of Central Directory
    // ------------------------------------------------------------------

    private Outcome? CarveZip(long s)
    {
        Span<byte> h = stackalloc byte[30];
        if (!_w.TryRead(s, h)) return null;
        ushort method = BinaryPrimitives.ReadUInt16LittleEndian(h[8..10]);
        if (method is not (0 or 8)) return null;

        string ext = GuessZipExtension(s);

        long limit = Limit(s, 50 * MB);
        long eocd = _w.IndexOf(ZipEocd, s + 30, limit);
        if (eocd < 0) return null;

        Span<byte> tail = stackalloc byte[22];
        if (!_w.TryRead(eocd, tail)) return null;
        ushort commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail[20..22]);
        long end = eocd + 22 + commentLength;

        long foreign = FindForeignHeader(s, eocd, SignatureKind.Zip);
        if (foreign >= 0)
            return new Outcome(ext, CarvedCategory.DocsZip, foreign - s, false,
                "Outro arquivo começa antes do fim do ZIP: ele foi cortado e pode estar incompleto.");

        if (end > _w.Limit)
            return new Outcome(ext, CarvedCategory.DocsZip, _w.Limit - s, false, "O arquivo ultrapassa o fim da área de dados.");

        return new Outcome(ext, CarvedCategory.DocsZip, end - s, true, null);
    }

    private string GuessZipExtension(long s)
    {
        bool contentTypes = false;
        long pos = s;
        Span<byte> h = stackalloc byte[30];
        Span<byte> nameBuf = stackalloc byte[256];

        for (int i = 0; i < 8; i++)
        {
            if (!_w.TryRead(pos, h)) break;
            if (h[0] != 0x50 || h[1] != 0x4B || h[2] != 0x03 || h[3] != 0x04) break;
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(h[6..8]);
            uint compressed = BinaryPrimitives.ReadUInt32LittleEndian(h[18..22]);
            ushort nameLength = BinaryPrimitives.ReadUInt16LittleEndian(h[26..28]);
            ushort extraLength = BinaryPrimitives.ReadUInt16LittleEndian(h[28..30]);

            int n = Math.Min((int)nameLength, nameBuf.Length);
            if (n == 0 || !_w.TryRead(pos + 30, nameBuf[..n])) break;
            string name = Encoding.ASCII.GetString(nameBuf[..n]);

            if (name.StartsWith("word/", StringComparison.Ordinal)) return ".docx";
            if (name.StartsWith("xl/", StringComparison.Ordinal)) return ".xlsx";
            if (name.StartsWith("ppt/", StringComparison.Ordinal)) return ".pptx";
            if (name == "[Content_Types].xml") contentTypes = true;

            if ((flags & 0x08) != 0) break; // tamanho no descritor posterior: não dá para pular
            pos += 30L + nameLength + extraLength + compressed;
        }
        return contentTypes ? ".docx" : ".zip";
    }

    /// <summary>Primeira divisa de cluster em (start, end) que contém o cabeçalho de outro tipo de arquivo.</summary>
    private long FindForeignHeader(long start, long end, SignatureKind own)
    {
        long cs = _bpb.ClusterSizeBytes;
        long boundary = _bpb.DataStartByte + ((start - _bpb.DataStartByte) / cs + 1) * cs;
        Span<byte> h = stackalloc byte[16];
        for (; boundary < end; boundary += cs)
        {
            if (!_w.TryRead(boundary, h)) break;
            SignatureKind kind = DetectHeader(h);
            if (kind != SignatureKind.None && kind != own) return boundary;
        }
        return -1;
    }
}

