namespace RecuperadorDisco;

/// <summary>
/// Geometria de clusters comum a FAT32 e NTFS, usada pelo carving, pela varredura profunda e pela
/// recuperação de achados por assinatura. Todos os deslocamentos são em bytes, em 64 bits.
/// </summary>
public interface IClusterGeometry
{
    long ClusterSizeBytes { get; }

    /// <summary>Byte onde começa o primeiro cluster de dados (<see cref="FirstDataCluster"/>).</summary>
    long DataStartByte { get; }

    /// <summary>Byte logo após o último cluster de dados.</summary>
    long DataEndByte { get; }

    long TotalClusters { get; }

    /// <summary>Número do primeiro cluster de dados: 2 no FAT32, 0 (LCN) no NTFS.</summary>
    uint FirstDataCluster { get; }

    /// <summary>Maior número de cluster que a varredura percorre.</summary>
    uint MaxValidCluster { get; }

    long ClusterToByteOffset(uint cluster);
}

/// <summary>Recupera itens de um volume (FAT32 ou NTFS) para o destino, com o mesmo formato de resultado.</summary>
public interface IFileRecoverer
{
    /// <summary>Lê o arquivo inteiro para a RAM (modo mesma partição, até 50 MB).</summary>
    LoadedFile Load(RecoveryJob job, Action<long, long>? progress = null);

    /// <summary>Grava o item no destino. Nunca lança exceção: erros voltam no resultado.</summary>
    RecoveryResult Recover(RecoveryJob job, LoadedFile? preloaded, bool bufferInRam, Action<long, long>? progress = null);
}
