using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RecuperadorDisco;

/// <summary>
/// Declarações Win32 usadas pelo motor. Por segurança, este código NÃO define nenhuma
/// constante de acesso de escrita: o volume de origem só pode ser aberto para leitura.
/// </summary>
internal static class NativeMethods
{
    internal const uint GENERIC_READ = 0x80000000;
    internal const uint FILE_SHARE_READ = 0x00000001;
    internal const uint FILE_SHARE_WRITE = 0x00000002;
    internal const uint OPEN_EXISTING = 3;
    internal const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    internal const uint FILE_BEGIN = 0;

    /// <summary>Acesso 0: apenas consulta de metadados (IOCTL), sem leitura nem escrita de dados.</summary>
    internal const uint QUERY_ONLY_ACCESS = 0;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetFilePointerEx(
        SafeFileHandle hFile,
        long liDistanceToMove,
        out long lpNewFilePointer,
        uint dwMoveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ReadFile(
        SafeFileHandle hFile,
        IntPtr lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumePathNameW(
        string lpszFileName,
        [Out] char[] lpszVolumePathName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        [Out] char[] lpszVolumeName,
        uint cchBufferLength);
}

/// <summary>Erro de acesso ao volume, já com mensagem amigável em português.</summary>
public sealed class VolumeAccessException : IOException
{
    public int Win32Error { get; }

    public VolumeAccessException(string message, int win32Error) : base(message)
    {
        Win32Error = win32Error;
    }
}

/// <summary>Traduz códigos de erro Win32 para mensagens claras em português.</summary>
public static class Win32ErrorText
{
    public const int ERROR_INVALID_FUNCTION = 1;
    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_PATH_NOT_FOUND = 3;
    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_INVALID_DRIVE = 15;
    public const int ERROR_NOT_READY = 21;
    public const int ERROR_CRC = 23;
    public const int ERROR_SECTOR_NOT_FOUND = 27;
    public const int ERROR_SHARING_VIOLATION = 32;
    public const int ERROR_HANDLE_EOF = 38;
    public const int ERROR_INVALID_PARAMETER = 87;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;
    public const int ERROR_MORE_DATA = 234;
    public const int ERROR_IO_DEVICE = 1117;
    public const int ERROR_DEVICE_NOT_CONNECTED = 1167;
    public const int ERROR_NO_MEDIA_IN_DRIVE = 1112;

    public static string Describe(int code, string context)
    {
        string detail = code switch
        {
            ERROR_ACCESS_DENIED =>
                "Acesso negado. Execute o RecuperadorDisco como Administrador (clique com o botão direito > Executar como administrador).",
            ERROR_NOT_READY =>
                "A unidade não está pronta. Verifique se o pendrive/cartão está bem conectado e tente novamente.",
            ERROR_NO_MEDIA_IN_DRIVE =>
                "Não há mídia na unidade. Insira o cartão ou pendrive e tente novamente.",
            ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND or ERROR_INVALID_DRIVE =>
                "A unidade não existe ou a letra informada é inválida.",
            ERROR_SHARING_VIOLATION =>
                "A unidade está bloqueada por outro programa. Feche programas que estejam usando a unidade e tente novamente.",
            ERROR_INVALID_PARAMETER =>
                "Parâmetro inválido na leitura (provável problema de alinhamento de setor).",
            ERROR_CRC =>
                "Erro de dados (CRC): há setores ilegíveis nesta região do dispositivo.",
            ERROR_SECTOR_NOT_FOUND =>
                "Setor não encontrado: o dispositivo não conseguiu localizar a região solicitada.",
            ERROR_IO_DEVICE =>
                "Erro de E/S no dispositivo. Pode haver defeito físico ou mau contato no pendrive/cartão.",
            ERROR_DEVICE_NOT_CONNECTED =>
                "O dispositivo foi desconectado.",
            _ => $"{new Win32Exception(code).Message}"
        };
        return $"{context}: {detail} (código Win32 {code})";
    }
}

/// <summary>
/// Acesso bruto e estritamente somente leitura a um volume lógico (\\.\X:).
/// Todas as leituras são alinhadas ao tamanho do setor e todos os deslocamentos usam 64 bits.
/// </summary>
public sealed class Win32VolumeReader : IDisposable
{
    /// <summary>Leitura inicial de 4096 bytes: múltiplo válido de qualquer setor entre 512 e 4096.</summary>
    public const int BootstrapReadSize = 4096;

    /// <summary>Limite de uma única leitura para evitar alocações gigantes.</summary>
    public const int MaxSingleReadBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Sem leituras por este tempo, o handle do volume é fechado para o Windows conseguir ejetar a unidade.
    /// A próxima leitura reabre sozinha (sempre só leitura) e confere se ainda é o mesmo volume.
    /// </summary>
    public static readonly TimeSpan IdleRelease = TimeSpan.FromSeconds(2);

    private SafeFileHandle? _handle;
    private readonly object _sync = new();
    private readonly System.Threading.Timer _idleTimer;
    private byte[]? _bootSignature;
    private bool _disposed;

    public char DriveLetter { get; }
    public string DevicePath { get; }

    /// <summary>Tamanho do setor usado no alinhamento. Começa em 512 e é atualizado com o valor do BPB.</summary>
    public int SectorSize { get; private set; } = 512;

    private Win32VolumeReader(SafeFileHandle handle, char letter, string devicePath)
    {
        _handle = handle;
        DriveLetter = letter;
        DevicePath = devicePath;
        _idleTimer = new System.Threading.Timer(_ => ReleaseIfIdle(), null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
    }

    private static SafeFileHandle OpenHandle(char letter, string path)
    {
        SafeFileHandle handle = NativeMethods.CreateFileW(
            path,
            NativeMethods.GENERIC_READ,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new VolumeAccessException(Win32ErrorText.Describe(err, $"Não foi possível abrir a unidade {letter}:"), err);
        }
        return handle;
    }

    /// <summary>Fecha o handle agora (ex.: ao voltar para o início ou fechar). Leituras futuras reabrem.</summary>
    public void ReleaseHandle()
    {
        lock (_sync)
        {
            _handle?.Dispose();
            _handle = null;
        }
    }

    private void ReleaseIfIdle()
    {
        // TryEnter: se uma leitura está em andamento, ela mesma reagenda o fechamento ao terminar.
        if (!System.Threading.Monitor.TryEnter(_sync)) return;
        try
        {
            _handle?.Dispose();
            _handle = null;
        }
        finally { System.Threading.Monitor.Exit(_sync); }
    }

    /// <summary>Handle aberto para a leitura atual; reabre se foi liberado e confere o setor de boot.</summary>
    private SafeFileHandle EnsureHandle()
    {
        if (_handle is { IsClosed: false }) return _handle;
        SafeFileHandle handle = OpenHandle(DriveLetter, DevicePath);
        if (_bootSignature is not null)
        {
            byte[] check = new byte[_bootSignature.Length];
            int got = ReadRaw(handle, 0, check, check.Length);
            if (got < check.Length || !check.AsSpan().SequenceEqual(_bootSignature))
            {
                handle.Dispose();
                throw new VolumeAccessException(
                    $"A unidade {DriveLetter}: foi trocada ou removida. Volte ao início e analise de novo.", Win32ErrorText.ERROR_INVALID_DRIVE);
            }
        }
        _handle = handle;
        return handle;
    }

    /// <summary>Converte "E", "e:", "E:\" em 'E'. Retorna null se inválido.</summary>
    public static char? NormalizeDriveLetter(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string s = input.Trim().TrimEnd('\\', '/');
        if (s.EndsWith(':')) s = s[..^1];
        if (s.Length != 1) return null;
        char c = char.ToUpperInvariant(s[0]);
        return c is >= 'A' and <= 'Z' ? c : null;
    }

    /// <summary>Abre \\.\X: com GENERIC_READ e compartilhamento de leitura/escrita. Nunca abre para escrita.</summary>
    public static Win32VolumeReader Open(char driveLetter)
    {
        char letter = char.ToUpperInvariant(driveLetter);
        if (letter is < 'A' or > 'Z')
            throw new VolumeAccessException($"Letra de unidade inválida: \"{driveLetter}\".", Win32ErrorText.ERROR_INVALID_DRIVE);

        string path = $@"\\.\{letter}:";
        return new Win32VolumeReader(OpenHandle(letter, path), letter, path);
    }

    /// <summary>Define o tamanho de setor lido do BPB (potência de 2 entre 512 e 4096).</summary>
    public void SetSectorSize(int bytesPerSector)
    {
        if (bytesPerSector < 512 || bytesPerSector > 4096 || (bytesPerSector & (bytesPerSector - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(bytesPerSector), "Tamanho de setor inválido.");
        SectorSize = bytesPerSector;
    }

    /// <summary>Lê os primeiros 4096 bytes do volume (contém o setor de boot).</summary>
    public byte[] ReadBootRegion()
    {
        byte[] buffer = new byte[BootstrapReadSize];
        int got = ReadAligned(0, buffer, BootstrapReadSize);
        if (got < 512)
            throw new VolumeAccessException("Não foi possível ler o setor de boot do volume.", Win32ErrorText.ERROR_HANDLE_EOF);
        lock (_sync) _bootSignature ??= buffer.AsSpan(0, 512).ToArray();
        if (got < buffer.Length) Array.Resize(ref buffer, got);
        return buffer;
    }

    /// <summary>
    /// Lê exatamente <paramref name="length"/> bytes a partir de <paramref name="byteOffset"/>.
    /// Internamente alinha o início para baixo e o tamanho para cima ao setor, e devolve só o trecho pedido.
    /// Se o fim do volume for atingido, devolve menos bytes.
    /// </summary>
    public byte[] ReadBytes(long byteOffset, int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (byteOffset < 0) throw new ArgumentOutOfRangeException(nameof(byteOffset));
        if (length < 0 || length > MaxSingleReadBytes) throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0) return Array.Empty<byte>();

        long sector = SectorSize;
        long alignedStart = byteOffset - (byteOffset % sector);
        long end = byteOffset + length;
        long alignedEnd = (end + sector - 1) / sector * sector;
        long alignedLength = alignedEnd - alignedStart;

        byte[] buffer = new byte[alignedLength];
        int got = ReadAligned(alignedStart, buffer, (int)alignedLength);

        int head = (int)(byteOffset - alignedStart);
        int available = Math.Max(0, Math.Min(length, got - head));

        if (head == 0 && available == length && alignedLength == length)
            return buffer;

        byte[] result = new byte[available];
        Buffer.BlockCopy(buffer, head, result, 0, available);
        return result;
    }

    /// <summary>
    /// Leitura com deslocamento e tamanho já alinhados ao setor. Retorna os bytes efetivamente lidos.
    /// Posicionar + ler é uma operação única (trava): a interface lê a pré-visualização enquanto uma varredura roda.
    /// </summary>
    private int ReadAligned(long alignedOffset, byte[] buffer, int count)
    {
        lock (_sync)
        {
            try { return ReadAlignedCore(alignedOffset, buffer, count); }
            finally { if (!_disposed) _idleTimer.Change(IdleRelease, System.Threading.Timeout.InfiniteTimeSpan); }
        }
    }

    private int ReadAlignedCore(long alignedOffset, byte[] buffer, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (alignedOffset % SectorSize != 0 || count % SectorSize != 0)
            throw new InvalidOperationException("Leitura desalinhada ao setor (erro interno).");
        return ReadRaw(EnsureHandle(), alignedOffset, buffer, count);
    }

    private static int ReadRaw(SafeFileHandle handle, long alignedOffset, byte[] buffer, int count)
    {
        if (!NativeMethods.SetFilePointerEx(handle, alignedOffset, out _, NativeMethods.FILE_BEGIN))
        {
            int err = Marshal.GetLastWin32Error();
            throw new VolumeAccessException(Win32ErrorText.Describe(err, $"Falha ao posicionar a leitura no byte {alignedOffset:N0}"), err);
        }

        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            IntPtr basePtr = pin.AddrOfPinnedObject();
            int total = 0;
            while (total < count)
            {
                if (!NativeMethods.ReadFile(handle, basePtr + total, (uint)(count - total), out uint read, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == Win32ErrorText.ERROR_HANDLE_EOF) break;
                    throw new VolumeAccessException(Win32ErrorText.Describe(err, $"Falha ao ler o volume no byte {alignedOffset + total:N0}"), err);
                }
                if (read == 0) break; // fim do volume
                total += (int)read;
            }
            return total;
        }
        finally
        {
            pin.Free();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _idleTimer.Dispose();
            _handle?.Dispose();
            _handle = null;
        }
    }
}

