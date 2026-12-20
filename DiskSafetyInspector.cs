using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RecuperadorDisco;

/// <summary>Nível de risco de gravar os arquivos recuperados no destino escolhido.</summary>
public enum DestinationRisk
{
    /// <summary>Mesma partição da origem: pode sobrescrever os dados apagados.</summary>
    SamePartition,
    /// <summary>Outra partição, mas no mesmo disco físico.</summary>
    SameDisk,
    /// <summary>Disco físico diferente: o cenário seguro.</summary>
    DifferentDisk,
    /// <summary>Não foi possível determinar (ex.: pasta de rede).</summary>
    Unknown
}

/// <summary>Um trecho do volume em um disco físico (DISK_EXTENT).</summary>
public sealed record DiskExtentInfo(uint DiskNumber, long StartingOffset, long ExtentLength);

public sealed class DestinationSafetyReport
{
    public required DestinationRisk Risk { get; init; }
    public required char SourceLetter { get; init; }
    public string? DestinationRoot { get; init; }
    public IReadOnlyList<uint> SourceDisks { get; init; } = Array.Empty<uint>();
    public IReadOnlyList<uint> DestinationDisks { get; init; } = Array.Empty<uint>();
    public string? Detail { get; init; }
}

/// <summary>
/// Descobre em qual disco físico ficam a origem e o destino (IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS)
/// e classifica o risco da gravação.
/// </summary>
public static class DiskSafetyInspector
{
    private const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

    // Layout de VOLUME_DISK_EXTENTS em 64 bits:
    //   offset 0 : uint NumberOfDiskExtents
    //   offset 4 : 4 bytes de preenchimento (alinhamento do LARGE_INTEGER seguinte)
    //   offset 8 : DISK_EXTENT[0] = { uint DiskNumber (+0), 4 bytes padding (+4),
    //                                 long StartingOffset (+8), long ExtentLength (+16) }  => 24 bytes cada
    private const int HeaderSize = 8;
    private const int ExtentSize = 24;

    /// <summary>Lê os extents de disco de um caminho de dispositivo (\\.\E: ou \\?\Volume{...}).</summary>
    public static IReadOnlyList<DiskExtentInfo> GetDiskExtents(string volumeDevicePath)
    {
        using SafeFileHandle handle = NativeMethods.CreateFileW(
            volumeDevicePath,
            NativeMethods.QUERY_ONLY_ACCESS,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new VolumeAccessException(Win32ErrorText.Describe(err, $"Não foi possível consultar {volumeDevicePath}"), err);
        }

        int size = HeaderSize + ExtentSize * 4;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            byte[] buffer = new byte[size];
            if (NativeMethods.DeviceIoControl(handle, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, IntPtr.Zero, 0,
                    buffer, (uint)buffer.Length, out uint returned, IntPtr.Zero))
            {
                return ParseExtents(buffer, (int)returned);
            }

            int err = Marshal.GetLastWin32Error();
            if (err == Win32ErrorText.ERROR_MORE_DATA || err == Win32ErrorText.ERROR_INSUFFICIENT_BUFFER)
            {
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                int needed = HeaderSize + ExtentSize * (int)Math.Max(count, 1);
                size = Math.Max(size * 2, needed);
                continue;
            }
            throw new VolumeAccessException(Win32ErrorText.Describe(err, $"Falha ao obter os discos físicos de {volumeDevicePath}"), err);
        }
        throw new VolumeAccessException($"Falha ao obter os discos físicos de {volumeDevicePath}.", Win32ErrorText.ERROR_MORE_DATA);
    }

    private static List<DiskExtentInfo> ParseExtents(byte[] buffer, int returned)
    {
        var list = new List<DiskExtentInfo>();
        if (returned < HeaderSize) return list;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4));
        for (int i = 0; i < count; i++)
        {
            int off = HeaderSize + i * ExtentSize;
            if (off + ExtentSize > returned || off + ExtentSize > buffer.Length) break;
            uint disk = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off, 4));
            long start = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(off + 8, 8));
            long length = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(off + 16, 8));
            list.Add(new DiskExtentInfo(disk, start, length));
        }
        return list;
    }

    /// <summary>Retorna a raiz do volume que contém o caminho (ex.: "C:\" ou "C:\Montagem\USB\").</summary>
    public static string? GetVolumeRootOfPath(string path)
    {
        char[] buffer = new char[1024];
        if (!NativeMethods.GetVolumePathNameW(path, buffer, (uint)buffer.Length)) return null;
        string s = CharsToString(buffer);
        return s.Length == 0 ? null : s;
    }

    /// <summary>Retorna o GUID do volume (ex.: "\\?\Volume{...}\") a partir de uma raiz como "E:\".</summary>
    public static string? GetVolumeGuidPath(string volumeRoot)
    {
        if (!volumeRoot.EndsWith('\\')) volumeRoot += "\\";
        char[] buffer = new char[260];
        if (!NativeMethods.GetVolumeNameForVolumeMountPointW(volumeRoot, buffer, (uint)buffer.Length)) return null;
        string s = CharsToString(buffer);
        return s.Length == 0 ? null : s;
    }

    private static string CharsToString(char[] buffer)
    {
        int len = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, len < 0 ? buffer.Length : len);
    }

    private static string NearestExistingAncestor(string fullPath)
    {
        string? current = fullPath;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current)) return current;
            current = Path.GetDirectoryName(current);
        }
        return Path.GetPathRoot(fullPath) ?? fullPath;
    }

    private static IReadOnlyList<uint> TryGetDisks(string devicePath)
    {
        try
        {
            return GetDiskExtents(devicePath).Select(e => e.DiskNumber).Distinct().OrderBy(d => d).ToList();
        }
        catch (IOException)
        {
            return Array.Empty<uint>();
        }
    }

    /// <summary>Classifica o risco de gravar em <paramref name="destinationFolder"/> arquivos vindos de <paramref name="sourceLetter"/>.</summary>
    public static DestinationSafetyReport Evaluate(char sourceLetter, string destinationFolder)
    {
        sourceLetter = char.ToUpperInvariant(sourceLetter);
        string full = Path.GetFullPath(destinationFolder);
        string existing = NearestExistingAncestor(full);
        string? destRoot = GetVolumeRootOfPath(existing) ?? Path.GetPathRoot(full);

        string sourceRoot = $"{sourceLetter}:\\";
        string? sourceGuid = GetVolumeGuidPath(sourceRoot);
        string? destGuid = destRoot is null ? null : GetVolumeGuidPath(destRoot);

        bool samePartition;
        if (sourceGuid is not null && destGuid is not null)
            samePartition = string.Equals(sourceGuid, destGuid, StringComparison.OrdinalIgnoreCase);
        else
            samePartition = destRoot is not null && destRoot.Length >= 2 &&
                            char.ToUpperInvariant(destRoot[0]) == sourceLetter && destRoot[1] == ':';

        IReadOnlyList<uint> sourceDisks = TryGetDisks($@"\\.\{sourceLetter}:");

        if (samePartition)
        {
            return new DestinationSafetyReport
            {
                Risk = DestinationRisk.SamePartition,
                SourceLetter = sourceLetter,
                DestinationRoot = destRoot,
                SourceDisks = sourceDisks,
                DestinationDisks = sourceDisks
            };
        }

        IReadOnlyList<uint> destDisks = Array.Empty<uint>();
        if (destGuid is not null)
            destDisks = TryGetDisks(destGuid.TrimEnd('\\'));
        if (destDisks.Count == 0 && destRoot is { Length: >= 2 } && destRoot[1] == ':')
            destDisks = TryGetDisks($@"\\.\{char.ToUpperInvariant(destRoot[0])}:");

        if (sourceDisks.Count == 0 || destDisks.Count == 0)
        {
            return new DestinationSafetyReport
            {
                Risk = DestinationRisk.Unknown,
                SourceLetter = sourceLetter,
                DestinationRoot = destRoot,
                SourceDisks = sourceDisks,
                DestinationDisks = destDisks,
                Detail = destGuid is null
                    ? "o destino não é um volume local (por exemplo, uma pasta de rede)"
                    : "o Windows não informou o disco físico de uma das unidades"
            };
        }

        bool sameDisk = sourceDisks.Intersect(destDisks).Any();
        return new DestinationSafetyReport
        {
            Risk = sameDisk ? DestinationRisk.SameDisk : DestinationRisk.DifferentDisk,
            SourceLetter = sourceLetter,
            DestinationRoot = destRoot,
            SourceDisks = sourceDisks,
            DestinationDisks = destDisks
        };
    }
}
