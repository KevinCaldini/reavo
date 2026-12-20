using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace RecuperadorDisco;

/// <summary>Constantes do formato FAT32.</summary>
public static class FatConstants
{
    public const uint EntryMask = 0x0FFFFFFFu;
    public const uint FreeCluster = 0x00000000u;
    public const uint BadCluster = 0x0FFFFFF7u;
    public const uint EndOfChainMin = 0x0FFFFFF8u;
    public const long MinFat32Clusters = 65525;
    public const long MaxFat32Clusters = 0x0FFFFFF5;

    public const int DirEntrySize = 32;
    public const byte EndOfDirectory = 0x00;
    public const byte DeletedMarker = 0xE5;
    public const byte KanjiE5Marker = 0x05;

    public const byte AttrReadOnly = 0x01;
    public const byte AttrHidden = 0x02;
    public const byte AttrSystem = 0x04;
    public const byte AttrVolumeId = 0x08;
    public const byte AttrDirectory = 0x10;
    public const byte AttrArchive = 0x20;
    public const byte AttrLongName = 0x0F;
    public const byte AttrLongNameMask = 0x3F;

    public const byte NtResLowerBase = 0x08;
    public const byte NtResLowerExt = 0x10;
}

/// <summary>Metadados do BPB (setor de boot) de um volume FAT32, com o layout calculado em 64 bits.</summary>
public sealed class Fat32BootSector : IClusterGeometry
{
    public uint FirstDataCluster => 2;

    public ushort BytesPerSector { get; init; }
    public byte SectorsPerCluster { get; init; }
    public ushort ReservedSectors { get; init; }
    public byte NumberOfFats { get; init; }
    public ushort RootEntryCount { get; init; }
    public ushort TotalSectors16 { get; init; }
    public ushort SectorsPerFat16 { get; init; }
    public uint TotalSectors32 { get; init; }
    public uint SectorsPerFat32 { get; init; }
    public uint RootCluster { get; init; }
    public uint VolumeSerial { get; init; }
    public string OemName { get; init; } = "";
    public string VolumeLabel { get; init; } = "";
    public string FileSystemType { get; init; } = "";

    // ---- Layout (sempre em long) ----
    public long FatStartByte => (long)ReservedSectors * BytesPerSector;
    public long FatSizeBytes => (long)SectorsPerFat32 * BytesPerSector;
    public long DataStartSector => (long)ReservedSectors + ((long)NumberOfFats * SectorsPerFat32);
    public long DataStartByte => DataStartSector * BytesPerSector;
    public long ClusterSizeBytes => (long)SectorsPerCluster * BytesPerSector;
    public long TotalDataSectors => (long)TotalSectors32 - DataStartSector;
    public long TotalClusters => TotalDataSectors / SectorsPerCluster;
    public long VolumeSizeBytes => (long)TotalSectors32 * BytesPerSector;
    public long DataEndByte => DataStartByte + TotalClusters * ClusterSizeBytes;

    /// <summary>Maior número de cluster de dados válido (clusters válidos: 2 .. TotalClusters + 1).</summary>
    public uint MaxValidCluster => (uint)(TotalClusters + 1);

    public bool IsValidDataCluster(uint cluster) => cluster >= 2 && cluster <= MaxValidCluster;

    public long ClusterToByteOffset(uint cluster)
    {
        if (cluster < 2) throw new ArgumentOutOfRangeException(nameof(cluster), "Clusters de dados começam em 2.");
        return DataStartByte + ((long)(cluster - 2) * ClusterSizeBytes);
    }

    /// <summary>Valida e interpreta o setor de boot. Nunca assume FAT32 às cegas.</summary>
    public static bool TryParse(byte[] boot, out Fat32BootSector? bpb, out string error)
    {
        bpb = null;
        if (boot.Length < 512)
        {
            error = "não foi possível ler o setor de boot completo.";
            return false;
        }
        if (boot[510] != 0x55 || boot[511] != 0xAA)
        {
            error = "a assinatura de boot (55 AA) não foi encontrada no setor 0. O volume não parece ter um sistema de arquivos FAT válido.";
            return false;
        }

        string oem = Ascii(boot, 3, 8);
        if (oem.StartsWith("NTFS", StringComparison.Ordinal))
        {
            error = "esta unidade usa NTFS. Esta versão do RecuperadorDisco trabalha somente com FAT32.";
            return false;
        }
        if (oem.StartsWith("EXFAT", StringComparison.Ordinal))
        {
            error = "esta unidade usa exFAT. Esta versão do RecuperadorDisco trabalha somente com FAT32.";
            return false;
        }

        ushort bps = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(11));
        byte spc = boot[13];
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(14));
        byte fats = boot[16];
        ushort rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(17));
        ushort total16 = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(19));
        ushort fat16Size = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(22));
        uint total32 = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(32));
        uint fat32Size = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(36));
        uint rootCluster = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(44));
        uint serial = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(67));

        if (bps < 512 || bps > 4096 || !BitOperations.IsPow2(bps))
        {
            error = $"bytes por setor inválido ({bps}). Esperado: potência de 2 entre 512 e 4096.";
            return false;
        }
        if (spc == 0 || !BitOperations.IsPow2(spc))
        {
            error = $"setores por cluster inválido ({spc}).";
            return false;
        }
        if (reserved == 0)
        {
            error = "número de setores reservados é zero (BPB corrompido).";
            return false;
        }
        if (fats == 0)
        {
            error = "número de tabelas FAT é zero (BPB corrompido).";
            return false;
        }
        if (rootEntries != 0 || fat16Size != 0)
        {
            error = "o volume parece ser FAT12 ou FAT16 (não FAT32). Esta versão trabalha somente com FAT32.";
            return false;
        }
        if (total16 != 0)
        {
            error = "o campo de total de setores de 16 bits não é zero, o que não é válido em FAT32.";
            return false;
        }
        if (fat32Size == 0)
        {
            error = "o tamanho da FAT32 (setores por FAT) é zero.";
            return false;
        }
        if (total32 == 0)
        {
            error = "o total de setores do volume é zero.";
            return false;
        }

        var candidate = new Fat32BootSector
        {
            BytesPerSector = bps,
            SectorsPerCluster = spc,
            ReservedSectors = reserved,
            NumberOfFats = fats,
            RootEntryCount = rootEntries,
            TotalSectors16 = total16,
            SectorsPerFat16 = fat16Size,
            TotalSectors32 = total32,
            SectorsPerFat32 = fat32Size,
            RootCluster = rootCluster,
            VolumeSerial = serial,
            OemName = oem.Trim(),
            VolumeLabel = Ascii(boot, 71, 11).Trim(),
            FileSystemType = Ascii(boot, 82, 8).Trim()
        };

        if (candidate.DataStartSector >= total32)
        {
            error = "o layout do volume é inconsistente (a área de dados começa depois do fim do volume).";
            return false;
        }
        if (candidate.TotalClusters < FatConstants.MinFat32Clusters)
        {
            error = $"o volume tem apenas {candidate.TotalClusters:N0} clusters; um FAT32 válido precisa de pelo menos 65.525.";
            return false;
        }
        if (candidate.TotalClusters > FatConstants.MaxFat32Clusters)
        {
            error = "o número de clusters excede o limite do FAT32.";
            return false;
        }
        if ((candidate.TotalClusters + 2) * 4 > candidate.FatSizeBytes)
        {
            error = "a tabela FAT é menor do que o necessário para o número de clusters (BPB inconsistente).";
            return false;
        }
        if (!candidate.IsValidDataCluster(rootCluster))
        {
            error = $"o cluster da pasta raiz ({rootCluster}) está fora dos limites do volume.";
            return false;
        }

        bpb = candidate;
        error = "";
        return true;
    }

    private static string Ascii(byte[] data, int offset, int count)
    {
        var sb = new StringBuilder(count);
        for (int i = 0; i < count; i++)
        {
            byte b = data[offset + i];
            sb.Append(b is >= 0x20 and < 0x7F ? (char)b : ' ');
        }
        return sb.ToString();
    }
}

/// <summary>Situação de um arquivo apagado em relação à chance de recuperação.</summary>
public enum RecoveryStatus
{
    /// <summary>Tamanho 0: não há dados a recuperar.</summary>
    EmptyFile,
    /// <summary>Cluster inicial zerado ou inválido com tamanho &gt; 0.</summary>
    ZeroCluster,
    /// <summary>O intervalo estimado de clusters ultrapassa o fim do volume.</summary>
    OutOfBounds,
    /// <summary>Cabe em um cluster e o cluster está livre na FAT.</summary>
    SingleClusterOk,
    /// <summary>Vários clusters contíguos, todos livres na FAT.</summary>
    MultiClusterContiguous,
    /// <summary>Um ou mais clusters do intervalo já estão em uso por outro arquivo.</summary>
    PossibleOverwrite
}

public static class RecoveryStatusExtensions
{
    public static string ToDisplayText(this RecoveryStatus status) => status switch
    {
        RecoveryStatus.EmptyFile => "Vazio (0 bytes)",
        RecoveryStatus.ZeroCluster => "Não recuperável (cluster zerado)",
        RecoveryStatus.OutOfBounds => "Fora dos limites do volume",
        RecoveryStatus.SingleClusterOk => "OK",
        RecoveryStatus.MultiClusterContiguous => "OK (contíguo – se fragmentado pode corromper)",
        RecoveryStatus.PossibleOverwrite => "Risco de sobrescrita",
        _ => status.ToString()
    };

    /// <summary>Há dados legíveis no disco para tentar recuperar.</summary>
    public static bool IsRecoverable(this RecoveryStatus status) =>
        status is RecoveryStatus.SingleClusterOk or RecoveryStatus.MultiClusterContiguous or RecoveryStatus.PossibleOverwrite;

    /// <summary>Pode ser selecionado pelo usuário (inclui arquivos vazios, que viram arquivos de 0 bytes).</summary>
    public static bool IsSelectable(this RecoveryStatus status) =>
        status.IsRecoverable() || status == RecoveryStatus.EmptyFile;
}

/// <summary>Um arquivo apagado encontrado na varredura.</summary>
public sealed class DeletedFileEntry
{
    /// <summary>Nome exibido: nome longo reconstruído (LFN) ou o 8.3 com "_" no lugar do primeiro caractere.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Nome curto 8.3 com "_" no lugar do 0xE5.</summary>
    public required string ShortName { get; init; }

    /// <summary>True se o nome veio das entradas LFN apagadas.</summary>
    public bool NameFromLfn { get; init; }

    /// <summary>True se o checksum LFN confirma que o nome longo pertence a esta entrada.</summary>
    public bool LfnChecksumConfirmed { get; init; }

    /// <summary>Pasta relativa (ex.: "\Fotos\2024").</summary>
    public required string FolderPath { get; set; }

    /// <summary>True se o arquivo estava dentro de uma pasta que também foi apagada.</summary>
    public bool InsideDeletedFolder { get; init; }

    /// <summary>True se o arquivo veio de uma pasta órfã encontrada na varredura profunda.</summary>
    public bool IsOrphan { get; init; }

    /// <summary>Cluster da pasta órfã de onde a entrada veio (0 se não for órfã).</summary>
    public uint OrphanDirCluster { get; init; }

    /// <summary>Origem exibida (ex.: "Pasta órfã (cluster 68120)"); null para a varredura rápida.</summary>
    public string? SourceLabel { get; init; }

    /// <summary>False quando a entrada ainda não estava marcada com 0xE5 (filho de pasta apagada).</summary>
    public bool HadDeletedMarker { get; init; } = true;

    /// <summary>Cluster efetivamente usado na leitura: o reconstruído, se houver, senão o original.</summary>
    public uint FirstCluster { get; set; }

    /// <summary>Cluster como gravado na entrada (FstClusHI &lt;&lt; 16 | FstClusLO).</summary>
    public uint RawFirstCluster { get; init; }
    public ushort RawClusterHigh => (ushort)(RawFirstCluster >> 16);
    public ushort RawClusterLow => (ushort)(RawFirstCluster & 0xFFFF);

    /// <summary>Cluster reconstruído (parte alta corrigida), ou null se o original foi mantido.</summary>
    public uint? ReconstructedFirstCluster { get; set; }
    public ClusterReconstructionStatus ClusterReconstruction { get; set; } = ClusterReconstructionStatus.NaoAplicavel;

    /// <summary>True/false conforme a assinatura conferiu no cluster usado; null se a extensão não tem assinatura.</summary>
    public bool? MagicBytePrecheckOK { get; set; }
    public string? ReconstructionNote { get; set; }

    /// <summary>Cluster real da pasta que contém a entrada (usado como referência de proximidade).</summary>
    public uint ParentCluster { get; init; }

    public uint FileSize { get; init; }
    public DateTime? Modified { get; init; }
    public byte Attributes { get; init; }

    /// <summary>Selo curto exibido na coluna "Verificação".</summary>
    public string VerificationText => ClusterReconstruction switch
    {
        ClusterReconstructionStatus.OriginalOK => "OK (original)",
        ClusterReconstructionStatus.ReconstruidoConfirmado => "OK (HI reconstruído)",
        ClusterReconstructionStatus.ReconstruidoProximoDaPasta => "Provável (HI pela pasta)",
        ClusterReconstructionStatus.Ambiguo => "Ambíguo (HI reconstruído)",
        ClusterReconstructionStatus.NaoEncontrado => "Aviso: assinatura não bate",
        ClusterReconstructionStatus.NaoVerificavel => "Não verificável",
        ClusterReconstructionStatus.EstimadoPelaPasta => $"Estimado pela pasta (HI {FirstCluster >> 16})",
        _ => "—"
    };

    /// <summary>Texto longo usado no diagnóstico detalhado.</summary>
    public string VerificationLongText => ClusterReconstruction switch
    {
        ClusterReconstructionStatus.OriginalOK => "OK (original): o cluster gravado já tem a assinatura do arquivo",
        ClusterReconstructionStatus.ReconstruidoConfirmado => "OK (HI reconstruído): assinatura e tamanho conferem",
        ClusterReconstructionStatus.ReconstruidoProximoDaPasta => "Provável: assinatura confere; escolhido pela proximidade da pasta",
        ClusterReconstructionStatus.Ambiguo => "Ambíguo: mais de um cluster possível; confira o arquivo recuperado",
        ClusterReconstructionStatus.NaoEncontrado => "Aviso: assinatura não bate (possível sobrescrita/HI perdido)",
        ClusterReconstructionStatus.NaoVerificavel => "Não verificável (extensão sem assinatura)",
        ClusterReconstructionStatus.EstimadoPelaPasta => $"Estimado pela pasta (HI={FirstCluster >> 16}, não verificável)",
        _ => "Não se aplica (arquivo vazio ou sem cluster)"
    };

    /// <summary>True se a verificação indica risco de conteúdo errado.</summary>
    public bool HasVerificationProblem =>
        ClusterReconstruction is ClusterReconstructionStatus.NaoEncontrado or ClusterReconstructionStatus.Ambiguo;

    public RecoveryStatus Status { get; set; }
    public long NeededClusters { get; set; }
    public long BusyClusters { get; set; }

    public string FullPath => FolderPath == "\\" ? "\\" + DisplayName : FolderPath + "\\" + DisplayName;
}

/// <summary>Resultado da varredura de um volume.</summary>
public sealed class ScanResult
{
    public List<DeletedFileEntry> DeletedFiles { get; } = new();
    public int ActiveFiles { get; set; }
    public int ActiveDirectories { get; set; }
    public int DeletedFoldersFound => DeletedFolders.Count;
    public int DeletedFoldersScanned => DeletedFolders.Count(d => d.WasScanned);
    public List<DeletedFolderDiagnostic> DeletedFolders { get; } = new();

    /// <summary>Clusters de pastas já lidos na varredura rápida (ativas e apagadas).</summary>
    public HashSet<uint> DirectoryClusters { get; set; } = new();

    public List<string> Warnings { get; } = new();
}

/// <summary>Por que uma pasta apagada foi (ou não) lida na varredura rápida.</summary>
public enum DeletedFolderOutcome
{
    Scanned,
    ScannedWithRebuiltHigh,
    ZeroCluster,
    OutOfBounds,
    AlreadyVisited,
    ClusterInUse,
    NotDirectoryContent,
    MaxDepth,
    ReadError,
    NoValidCandidate
}

/// <summary>Resultado da verificação/reconstrução do cluster inicial (FstClusHI) de um arquivo apagado.</summary>
public enum ClusterReconstructionStatus
{
    NaoAplicavel,
    OriginalOK,
    ReconstruidoConfirmado,
    ReconstruidoProximoDaPasta,
    Ambiguo,
    NaoEncontrado,
    NaoVerificavel,
    EstimadoPelaPasta
}

/// <summary>Diagnóstico de uma entrada de pasta apagada.</summary>
public sealed class DeletedFolderDiagnostic
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public ushort ClusterHigh { get; init; }
    public ushort ClusterLow { get; init; }
    public uint FirstCluster { get; init; }
    public DateTime? Modified { get; init; }
    public DeletedFolderOutcome Outcome { get; set; }

    /// <summary>Cluster efetivamente lido, quando a parte alta (FstClusHI) foi reconstruída.</summary>
    public uint? ResolvedCluster { get; set; }

    public string? Note { get; set; }

    public bool WasScanned => Outcome is DeletedFolderOutcome.Scanned or DeletedFolderOutcome.ScannedWithRebuiltHigh;

    public string OutcomeText => Outcome switch
    {
        DeletedFolderOutcome.Scanned => "Lida e analisada",
        DeletedFolderOutcome.ScannedWithRebuiltHigh => $"Lida no cluster {ResolvedCluster:N0} (parte alta do cluster reconstruída)",
        DeletedFolderOutcome.ZeroCluster => "Cluster inicial zerado",
        DeletedFolderOutcome.OutOfBounds => "Cluster fora dos limites do volume",
        DeletedFolderOutcome.AlreadyVisited => "Cluster já pertence a outra pasta lida",
        DeletedFolderOutcome.ClusterInUse => "Cluster reutilizado por outro arquivo (FAT[c] ≠ 0)",
        DeletedFolderOutcome.NotDirectoryContent => "O cluster não começa com as entradas \".\" e \"..\"",
        DeletedFolderOutcome.MaxDepth => "Profundidade máxima atingida",
        DeletedFolderOutcome.ReadError => "Erro de leitura",
        DeletedFolderOutcome.NoValidCandidate =>
            $"Nenhum outro cluster com LO 0x{ClusterLow:X4} e cabeçalho válido de pasta foi encontrado",
        _ => Outcome.ToString()
    };
}

/// <summary>Decodificação segura de datas/horas do DOS.</summary>
public static class DosDateTime
{
    public static DateTime? Decode(ushort date, ushort time)
    {
        if (date == 0) return null;
        int day = date & 0x1F;
        int month = (date >> 5) & 0x0F;
        int year = 1980 + (date >> 9);
        int second = (time & 0x1F) * 2;
        int minute = (time >> 5) & 0x3F;
        int hour = time >> 11;

        try
        {
            return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
        }
        catch (ArgumentOutOfRangeException)
        {
            try
            {
                // Hora corrompida, mas a data pode ser válida.
                return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }
    }
}
