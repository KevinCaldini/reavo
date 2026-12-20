using System.Buffers.Binary;
using System.Text;

namespace RecuperadorDisco;

/// <summary>Setor de boot (VBR) de um volume NTFS, com o layout em 64 bits.</summary>
public sealed class NtfsBootSector : IClusterGeometry
{
    public ushort BytesPerSector { get; init; }
    public uint SectorsPerCluster { get; init; }
    public long TotalSectors { get; init; }
    public long MftClusterLcn { get; init; }
    public long MftMirrClusterLcn { get; init; }
    public sbyte ClustersPerMftRecordRaw { get; init; }
    public int MftRecordSize { get; init; }
    public ulong VolumeSerialNumber { get; init; }

    public long ClusterSizeBytes => (long)SectorsPerCluster * BytesPerSector;
    public long TotalClusters => TotalSectors / SectorsPerCluster;
    public long VolumeSizeBytes => TotalSectors * BytesPerSector;
    public long MftStartByte => MftClusterLcn * ClusterSizeBytes;

    // ---- IClusterGeometry: no NTFS o LCN 0 é o primeiro setor do volume ----
    public long DataStartByte => 0;
    public long DataEndByte => TotalClusters * ClusterSizeBytes;
    public uint FirstDataCluster => 0;

    /// <summary>Último LCN que a varredura por assinatura alcança (limitado a 32 bits).</summary>
    public uint MaxValidCluster => (uint)Math.Min(TotalClusters - 1, uint.MaxValue);

    /// <summary>True se o volume tem mais clusters do que a varredura por assinatura consegue numerar.</summary>
    public bool ExceedsCarvingRange => TotalClusters - 1 > uint.MaxValue;

    public long ClusterToByteOffset(uint cluster) => cluster * ClusterSizeBytes;

    public bool IsValidLcn(long lcn) => lcn >= 0 && lcn < TotalClusters;

    /// <summary>Verifica só a assinatura "NTFS    " (OEM ID) do setor de boot.</summary>
    public static bool LooksLikeNtfs(byte[] boot) =>
        boot.Length >= 11 && Encoding.ASCII.GetString(boot, 3, 8) == "NTFS    ";

    public static bool TryParse(byte[] boot, out NtfsBootSector? result, out string error)
    {
        result = null;
        if (boot.Length < 512)
        {
            error = "o setor de boot lido está incompleto.";
            return false;
        }
        if (!LooksLikeNtfs(boot))
        {
            error = "o setor de boot não tem a assinatura NTFS.";
            return false;
        }
        if (boot[510] != 0x55 || boot[511] != 0xAA)
        {
            error = "o setor de boot NTFS não tem a assinatura 55 AA; ele pode estar danificado.";
            return false;
        }

        ushort bps = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(11, 2));
        if (bps is not (512 or 1024 or 2048 or 4096))
        {
            error = $"bytes por setor inválido ({bps}).";
            return false;
        }

        // Volumes com clusters de 128 KB ou mais gravam o valor como expoente negativo (ex.: 0xF4 = 2^12).
        byte spcRaw = boot[13];
        uint spc = spcRaw <= 0x80 ? spcRaw : 1u << (256 - spcRaw);
        if (spc == 0 || (spc & (spc - 1)) != 0 || (long)spc * bps > 2 * 1024 * 1024)
        {
            error = $"setores por cluster inválido ({spcRaw}).";
            return false;
        }
        long clusterSize = (long)spc * bps;

        long totalSectors = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(40, 8));
        long mftLcn = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(48, 8));
        long mirrLcn = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(56, 8));
        sbyte cpr = unchecked((sbyte)boot[64]);
        ulong serial = BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(72, 8));

        long totalClusters = totalSectors / spc;
        if (totalSectors <= 0 || totalClusters < 16)
        {
            error = "o total de setores do volume NTFS é inválido.";
            return false;
        }
        if (mftLcn <= 0 || mftLcn >= totalClusters)
        {
            error = $"a posição da $MFT ({mftLcn}) está fora do volume.";
            return false;
        }

        // Sinal negativo: o registro tem 2^(-valor) bytes; positivo: valor x tamanho do cluster.
        long recordSize = cpr < 0 ? 1L << -cpr : cpr * clusterSize;
        if (recordSize is < 512 or > 65536 || (recordSize & (recordSize - 1)) != 0)
        {
            error = $"tamanho de registro da MFT inválido ({recordSize} bytes).";
            return false;
        }

        result = new NtfsBootSector
        {
            BytesPerSector = bps,
            SectorsPerCluster = spc,
            TotalSectors = totalSectors,
            MftClusterLcn = mftLcn,
            MftMirrClusterLcn = mirrLcn,
            ClustersPerMftRecordRaw = cpr,
            MftRecordSize = (int)recordSize,
            VolumeSerialNumber = serial
        };
        error = "";
        return true;
    }
}

/// <summary>Um trecho de dados: VCN inicial, LCN no disco (ou esparso) e quantidade de clusters.</summary>
public readonly record struct NtfsDataRun(long Vcn, long Lcn, long Length, bool Sparse);

/// <summary>Atributo $DATA (sem nome) de um registro: residente ou com a lista de data runs.</summary>
public sealed class NtfsDataAttribute
{
    public bool Resident { get; init; }
    public byte[]? ResidentData { get; init; }
    public long StartVcn { get; init; }
    public long LastVcn { get; init; }
    public long DataSize { get; init; }
    public long InitializedSize { get; init; }
    public long AllocatedSize { get; init; }
    public bool Compressed { get; init; }
    public bool Encrypted { get; init; }
    public bool SparseFlag { get; init; }
    public List<NtfsDataRun>? Runs { get; init; }

    /// <summary>True se os data runs não puderam ser decodificados (registro danificado).</summary>
    public bool RunsInvalid { get; init; }
}

/// <summary>Atributo $FILE_NAME.</summary>
public sealed class NtfsFileName
{
    public required string Name { get; init; }
    public byte Namespace { get; init; }
    public ulong ParentRecord { get; init; }
    public ushort ParentSequence { get; init; }
    public long RealSize { get; init; }
    public DateTime? Modified { get; init; }

    /// <summary>Win32 e Win32+DOS primeiro, depois POSIX e, por último, o nome curto DOS.</summary>
    public int Preference => Namespace switch { 1 => 0, 3 => 0, 0 => 1, _ => 2 };
}

/// <summary>Registro da MFT já com o fixup aplicado e os atributos relevantes interpretados.</summary>
public sealed class NtfsRecord
{
    public const uint FileSignature = 0x454C4946; // "FILE"

    public ulong RecordNumber { get; init; }
    public ushort Sequence { get; init; }
    public bool InUse { get; init; }
    public bool IsDirectory { get; init; }
    public ulong BaseRecord { get; init; }
    public DateTime? Created { get; set; }
    public DateTime? Modified { get; set; }
    public uint FileAttributes { get; set; }
    public List<NtfsFileName> FileNames { get; } = new();
    public NtfsDataAttribute? Data { get; set; }
    public bool HasAttributeList { get; set; }

    /// <summary>Referências (registro) de extensão listadas no $ATTRIBUTE_LIST residente para o $DATA.</summary>
    public List<ulong> DataExtensionRecords { get; } = new();

    public NtfsFileName? BestName =>
        FileNames.OrderBy(f => f.Preference).FirstOrDefault();

    /// <summary>
    /// Aplica o Update Sequence Array (fixup) no próprio buffer: confere os 2 últimos bytes de cada bloco
    /// de 512 bytes contra o número de sequência e devolve os bytes originais. Retorna false se o registro
    /// estiver incompleto ou corrompido (assinatura errada ou fixup não confere).
    /// </summary>
    public static bool ApplyFixup(Span<byte> record)
    {
        if (record.Length < 48) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(record) != FileSignature) return false;

        int usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        const int stride = 512; // o NTFS protege cada bloco de 512 bytes, qualquer que seja o setor físico
        if (usaCount < 2 || usaCount - 1 != record.Length / stride) return false;
        if (usaOffset < 40 || usaOffset + usaCount * 2 > record.Length || (usaOffset & 1) != 0) return false;

        ushort usn = BinaryPrimitives.ReadUInt16LittleEndian(record[usaOffset..]);
        for (int i = 1; i < usaCount; i++)
        {
            int end = i * stride - 2;
            if (BinaryPrimitives.ReadUInt16LittleEndian(record[end..]) != usn) return false;
            record[end] = record[usaOffset + i * 2];
            record[end + 1] = record[usaOffset + i * 2 + 1];
        }
        return true;
    }

    /// <summary>
    /// Interpreta um registro (o fixup já deve ter sido aplicado). Só lê $STANDARD_INFORMATION,
    /// $ATTRIBUTE_LIST, $FILE_NAME e o $DATA sem nome; streams alternativos são ignorados.
    /// </summary>
    public static NtfsRecord? Parse(ReadOnlySpan<byte> r, ulong recordNumber, NtfsBootSector boot)
    {
        if (r.Length < 48 || BinaryPrimitives.ReadUInt32LittleEndian(r) != FileSignature) return null;

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(r[22..]);
        int firstAttr = BinaryPrimitives.ReadUInt16LittleEndian(r[20..]);
        int bytesInUse = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(r[24..]), (uint)r.Length);
        if (firstAttr < 42 || firstAttr >= bytesInUse) return null;

        var rec = new NtfsRecord
        {
            RecordNumber = recordNumber,
            Sequence = BinaryPrimitives.ReadUInt16LittleEndian(r[16..]),
            InUse = (flags & 0x01) != 0,
            IsDirectory = (flags & 0x02) != 0,
            BaseRecord = BinaryPrimitives.ReadUInt64LittleEndian(r[32..]) & 0x0000FFFFFFFFFFFF
        };

        int pos = firstAttr;
        for (int guard = 0; guard < 512 && pos + 16 <= bytesInUse; guard++)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(r[pos..]);
            if (type == 0xFFFFFFFF) break;
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(r[(pos + 4)..]);
            if (length < 16 || (length & 7) != 0 || pos + length > bytesInUse) break;

            ReadOnlySpan<byte> a = r.Slice(pos, length);
            bool nonResident = a[8] != 0;
            int nameLength = a[9];

            try
            {
                switch (type)
                {
                    case 0x10 when !nonResident:
                        ParseStandardInformation(rec, Resident(a));
                        break;
                    case 0x20:
                        rec.HasAttributeList = true;
                        if (!nonResident) ParseAttributeList(rec, Resident(a));
                        break;
                    case 0x30 when !nonResident:
                        if (ParseFileName(Resident(a)) is { } fn) rec.FileNames.Add(fn);
                        break;
                    case 0x80 when nameLength == 0:
                        rec.Data ??= ParseData(a, nonResident, boot);
                        break;
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                // Atributo danificado: ignora só ele.
            }

            pos += length;
        }
        return rec;
    }

    private static ReadOnlySpan<byte> Resident(ReadOnlySpan<byte> a)
    {
        int valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(a[16..]);
        int valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(a[20..]);
        if (valueOffset > a.Length || valueLength < 0 || valueOffset + valueLength > a.Length)
            throw new ArgumentOutOfRangeException(nameof(a));
        return a.Slice(valueOffset, valueLength);
    }

    internal static DateTime? FromFileTime(long ft)
    {
        if (ft <= 0) return null;
        try { return DateTime.FromFileTimeUtc(ft).ToLocalTime(); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static void ParseStandardInformation(NtfsRecord rec, ReadOnlySpan<byte> v)
    {
        if (v.Length < 36) return;
        rec.Created = FromFileTime(BinaryPrimitives.ReadInt64LittleEndian(v));
        rec.Modified = FromFileTime(BinaryPrimitives.ReadInt64LittleEndian(v[8..]));
        rec.FileAttributes = BinaryPrimitives.ReadUInt32LittleEndian(v[32..]);
    }

    private static void ParseAttributeList(NtfsRecord rec, ReadOnlySpan<byte> v)
    {
        int pos = 0;
        while (pos + 26 <= v.Length)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(v[pos..]);
            int len = BinaryPrimitives.ReadUInt16LittleEndian(v[(pos + 4)..]);
            if (len < 26 || pos + len > v.Length) break;
            int nameLen = v[pos + 6];
            ulong reference = BinaryPrimitives.ReadUInt64LittleEndian(v[(pos + 16)..]) & 0x0000FFFFFFFFFFFF;
            if (type == 0x80 && nameLen == 0 && reference != rec.RecordNumber && !rec.DataExtensionRecords.Contains(reference))
                rec.DataExtensionRecords.Add(reference);
            pos += len;
        }
    }

    private static NtfsFileName? ParseFileName(ReadOnlySpan<byte> v)
    {
        if (v.Length < 66) return null;
        int nameLength = v[64];
        if (nameLength == 0 || 66 + nameLength * 2 > v.Length) return null;
        ulong parent = BinaryPrimitives.ReadUInt64LittleEndian(v);
        return new NtfsFileName
        {
            ParentRecord = parent & 0x0000FFFFFFFFFFFF,
            ParentSequence = (ushort)(parent >> 48),
            Modified = FromFileTime(BinaryPrimitives.ReadInt64LittleEndian(v[16..])),
            RealSize = BinaryPrimitives.ReadInt64LittleEndian(v[48..]),
            Namespace = v[65],
            Name = Encoding.Unicode.GetString(v.Slice(66, nameLength * 2))
        };
    }

    private static NtfsDataAttribute? ParseData(ReadOnlySpan<byte> a, bool nonResident, NtfsBootSector boot)
    {
        ushort attrFlags = BinaryPrimitives.ReadUInt16LittleEndian(a[12..]);
        bool compressed = (attrFlags & 0x00FF) != 0;
        bool encrypted = (attrFlags & 0x4000) != 0;
        bool sparse = (attrFlags & 0x8000) != 0;

        if (!nonResident)
        {
            byte[] value = Resident(a).ToArray();
            return new NtfsDataAttribute
            {
                Resident = true, ResidentData = value, DataSize = value.Length, InitializedSize = value.Length,
                Compressed = compressed, Encrypted = encrypted, SparseFlag = sparse
            };
        }

        if (a.Length < 64) return null;
        long startVcn = BinaryPrimitives.ReadInt64LittleEndian(a[16..]);
        long lastVcn = BinaryPrimitives.ReadInt64LittleEndian(a[24..]);
        int runOffset = BinaryPrimitives.ReadUInt16LittleEndian(a[32..]);
        long allocated = BinaryPrimitives.ReadInt64LittleEndian(a[40..]);
        long dataSize = BinaryPrimitives.ReadInt64LittleEndian(a[48..]);
        long initialized = BinaryPrimitives.ReadInt64LittleEndian(a[56..]);

        List<NtfsDataRun>? runs = runOffset < a.Length ? DecodeRuns(a[runOffset..], startVcn, boot) : null;
        return new NtfsDataAttribute
        {
            Resident = false,
            StartVcn = startVcn,
            LastVcn = lastVcn,
            AllocatedSize = allocated,
            DataSize = dataSize,
            InitializedSize = initialized,
            Compressed = compressed,
            Encrypted = encrypted,
            SparseFlag = sparse,
            Runs = runs,
            RunsInvalid = runs is null
        };
    }

    /// <summary>
    /// Decodifica a lista de data runs (cabeçalho: nibble baixo = bytes do tamanho, nibble alto = bytes
    /// do deslocamento; o deslocamento é relativo ao LCN anterior e com sinal; sem deslocamento = esparso).
    /// Retorna null se algum trecho sair do volume ou estiver malformado.
    /// </summary>
    public static List<NtfsDataRun>? DecodeRuns(ReadOnlySpan<byte> data, long startVcn, NtfsBootSector boot)
    {
        var runs = new List<NtfsDataRun>();
        long vcn = startVcn, lcn = 0;
        int pos = 0;
        while (pos < data.Length)
        {
            byte header = data[pos++];
            if (header == 0) return runs;
            int lenBytes = header & 0x0F, offBytes = header >> 4;
            if (lenBytes is 0 or > 8 || offBytes > 8 || pos + lenBytes + offBytes > data.Length) return null;

            long length = 0;
            for (int i = 0; i < lenBytes; i++) length |= (long)data[pos + i] << (8 * i);
            pos += lenBytes;
            if (length <= 0 || length > boot.TotalClusters) return null;

            if (offBytes == 0)
            {
                runs.Add(new NtfsDataRun(vcn, 0, length, Sparse: true));
            }
            else
            {
                long delta = 0;
                for (int i = 0; i < offBytes; i++) delta |= (long)data[pos + i] << (8 * i);
                if ((data[pos + offBytes - 1] & 0x80) != 0 && offBytes < 8) delta -= 1L << (8 * offBytes); // sinal
                lcn += delta;
                if (!boot.IsValidLcn(lcn) || lcn + length > boot.TotalClusters) return null;
                runs.Add(new NtfsDataRun(vcn, lcn, length, Sparse: false));
            }
            pos += offBytes;
            vcn += length;
        }
        return runs; // terminou sem o byte 0: aceita o que foi lido
    }
}

/// <summary>Como o conteúdo de um arquivo apagado do NTFS pode ser recuperado.</summary>
public enum NtfsRecoveryStatus
{
    /// <summary>Dados dentro do próprio registro da MFT: recuperação exata.</summary>
    Resident,
    /// <summary>Um único trecho contíguo.</summary>
    Contiguous,
    /// <summary>Vários trechos (fragmentado): lido pelos data runs.</summary>
    Fragmented,
    /// <summary>Arquivo vazio.</summary>
    Empty,
    /// <summary>Sem data runs válidos: só a varredura por assinatura pode achar o conteúdo.</summary>
    NoRuns,
    /// <summary>Parte dos clusters já está em uso por outro arquivo.</summary>
    PossibleOverwrite,
    /// <summary>Comprimido pelo NTFS: os dados no disco não são o arquivo original.</summary>
    Compressed,
    /// <summary>Criptografado (EFS): ilegível sem a chave do usuário.</summary>
    Encrypted
}

public static class NtfsRecoveryStatusExtensions
{
    public static string ToDisplayText(this NtfsRecoveryStatus s) => s switch
    {
        NtfsRecoveryStatus.Resident => "Residente na MFT (exato)",
        NtfsRecoveryStatus.Contiguous => "Contíguo (1 trecho)",
        NtfsRecoveryStatus.Fragmented => "Fragmentado (vários trechos)",
        NtfsRecoveryStatus.Empty => "Arquivo vazio",
        NtfsRecoveryStatus.NoRuns => "Sem data runs (use o carving)",
        NtfsRecoveryStatus.PossibleOverwrite => "Possível sobrescrita",
        NtfsRecoveryStatus.Compressed => "Comprimido pelo NTFS",
        NtfsRecoveryStatus.Encrypted => "Criptografado (EFS)",
        _ => s.ToString()
    };

    public static bool IsRecoverable(this NtfsRecoveryStatus s) =>
        s is NtfsRecoveryStatus.Resident or NtfsRecoveryStatus.Contiguous or NtfsRecoveryStatus.Fragmented;

    /// <summary>Pode ser escolhido manualmente (com aviso), mesmo com risco.</summary>
    public static bool IsSelectable(this NtfsRecoveryStatus s) =>
        s is not (NtfsRecoveryStatus.NoRuns or NtfsRecoveryStatus.Encrypted);
}

/// <summary>Arquivo apagado encontrado na MFT. Só metadados (o conteúdo residente tem no máximo ~1 KB).</summary>
public sealed class NtfsDeletedFile
{
    public ulong RecordNumber { get; init; }
    public ushort Sequence { get; init; }
    public required string Name { get; init; }
    public string FolderPath { get; set; } = "\\";
    public bool ParentDeleted { get; set; }
    public bool ParentUnknown { get; set; }
    public ulong ParentRecord { get; init; }
    public ushort ParentSequence { get; init; }
    public long FileSize { get; set; }
    public long InitializedSize { get; set; }
    public DateTime? Created { get; init; }
    public DateTime? Modified { get; init; }
    public uint FileAttributes { get; init; }

    public byte[]? ResidentData { get; set; }
    public List<NtfsDataRun> Runs { get; set; } = new();
    public bool Compressed { get; set; }
    public bool Encrypted { get; set; }
    public bool RunsIncomplete { get; set; }

    public NtfsRecoveryStatus Status { get; set; }
    public long BusyClusters { get; set; }
    public long TotalClusters => Runs.Where(r => !r.Sparse).Sum(r => r.Length);
    public int FragmentCount => Runs.Count(r => !r.Sparse);

    /// <summary>LCN do primeiro trecho com dados (usado para cruzar com o carving).</summary>
    public long? FirstLcn => Runs.FirstOrDefault(r => !r.Sparse) is { Length: > 0 } run ? (long?)run.Lcn : null;

    public string FullPath => FolderPath == "\\" ? "\\" + Name : FolderPath + "\\" + Name;
}

