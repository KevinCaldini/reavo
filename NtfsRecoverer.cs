namespace RecuperadorDisco;

/// <summary>
/// Recupera arquivos apagados do NTFS: residentes direto do registro da MFT e não residentes trecho a
/// trecho, na ordem dos data runs (trechos esparsos viram zeros). Achados do carving são repassados ao
/// recuperador genérico, que só depende da geometria de clusters.
/// </summary>
public sealed class NtfsRecoverer : IFileRecoverer
{
    private const int ChunkSize = 4 * 1024 * 1024;

    private readonly Win32VolumeReader _reader;
    private readonly NtfsBootSector _boot;
    private readonly Fat32Recoverer _carvedRecoverer;

    public NtfsRecoverer(Win32VolumeReader reader, NtfsBootSector boot)
    {
        _reader = reader;
        _boot = boot;
        _carvedRecoverer = new Fat32Recoverer(reader, boot);
    }

    public LoadedFile Load(RecoveryJob job, Action<long, long>? progress = null)
    {
        if (job.Ntfs is not { } f) return _carvedRecoverer.Load(job, progress);
        if (f.FileSize > Fat32Recoverer.RamBufferLimitBytes)
            throw new IOException("arquivo grande demais para ser lido para a RAM.");

        using var ms = new MemoryStream((int)f.FileSize);
        var warnings = new List<string>();
        long written = Stream(f, ms, warnings, progress);
        return new LoadedFile { Data = ms.ToArray() }.WithWarnings(warnings, written < f.FileSize);
    }

    public RecoveryResult Recover(RecoveryJob job, LoadedFile? preloaded, bool bufferInRam, Action<long, long>? progress = null)
    {
        if (job.Ntfs is not { } f) return _carvedRecoverer.Recover(job, preloaded, bufferInRam, progress);

        var result = new RecoveryResult { Job = job };
        string? createdPath = null;
        try
        {
            switch (f.Status)
            {
                case NtfsRecoveryStatus.NoRuns:
                    return RecoveryResult.Failed(job, "a MFT não guarda mais onde estavam os dados (sem data runs). Use a varredura por assinatura (opção 2).");
                case NtfsRecoveryStatus.Encrypted:
                    return RecoveryResult.Failed(job, "o arquivo era criptografado (EFS); os dados no disco são ilegíveis sem a chave do usuário.");
                case NtfsRecoveryStatus.Compressed:
                    result.Warnings.Add("O arquivo era comprimido pelo NTFS: os bytes gravados são o conteúdo comprimido e provavelmente não abrem.");
                    break;
                case NtfsRecoveryStatus.PossibleOverwrite:
                    result.Warnings.Add($"{f.BusyClusters:N0} de {f.TotalClusters:N0} cluster(s) já estão em uso por outro arquivo; o conteúdo pode estar misturado.");
                    break;
                case NtfsRecoveryStatus.Fragmented:
                    result.Notes.Add($"Arquivo fragmentado: lido em {f.FragmentCount} trechos, na ordem dos data runs da MFT.");
                    break;
                case NtfsRecoveryStatus.Resident:
                    result.Notes.Add("Conteúdo guardado dentro do próprio registro da MFT (recuperação exata).");
                    break;
            }
            if (f.RunsIncomplete)
                result.Warnings.Add("A lista de trechos está incompleta; a parte sem trecho conhecido foi preenchida com zeros.");
            if (f.ParentUnknown)
                result.Notes.Add("A pasta original não foi identificada (o registro dela foi reaproveitado).");

            string fileName = Fat32Recoverer.SanitizeFileName(job.Name);
            Directory.CreateDirectory(job.TargetFolder);

            if (preloaded is null && bufferInRam && f.FileSize <= Fat32Recoverer.RamBufferLimitBytes)
                preloaded = Load(job, progress);

            if (preloaded is not null)
            {
                result.BufferedInRam = true;
                result.Warnings.AddRange(preloaded.Warnings);
                Fat32Recoverer.CheckSignature(result, preloaded.Data);
                using (FileStream fs = Fat32Recoverer.CreateUniqueFile(job.TargetFolder, fileName, out createdPath))
                {
                    fs.Write(preloaded.Data, 0, preloaded.Data.Length);
                    fs.Flush(true);
                }
                result.BytesWritten = preloaded.Data.Length;
                progress?.Invoke(preloaded.Data.Length, preloaded.Data.Length);
            }
            else
            {
                using (FileStream fs = Fat32Recoverer.CreateUniqueFile(job.TargetFolder, fileName, out createdPath))
                {
                    var sig = new SignatureProbe(result);
                    long written = Stream(f, new ProbeStream(fs, sig), result.Warnings, progress);
                    sig.Finish();
                    fs.Flush(true);
                    result.BytesWritten = written;
                    if (written < f.FileSize)
                        result.Warnings.Add("A leitura terminou antes do esperado; o arquivo foi salvo incompleto.");
                }
            }

            result.OutputPath = createdPath;
            result.Success = true;
            Fat32Recoverer.ApplyTimestamp(result);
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

    /// <summary>
    /// Copia o conteúdo para <paramref name="output"/> em blocos de até 4 MB, seguindo os data runs pela
    /// ordem de VCN. Esparsos, lacunas e a parte após o tamanho inicializado saem como zeros.
    /// </summary>
    private long Stream(NtfsDeletedFile f, Stream output, List<string> warnings, Action<long, long>? progress)
    {
        long size = f.FileSize;
        if (f.ResidentData is { } resident)
        {
            int n = (int)Math.Min(resident.Length, size);
            output.Write(resident, 0, n);
            progress?.Invoke(n, size);
            return n;
        }

        long cs = _boot.ClusterSizeBytes;
        long initialized = f.InitializedSize > 0 ? Math.Min(f.InitializedSize, size) : size;
        long done = 0;
        var zeros = new byte[Math.Min(ChunkSize, Math.Max(cs, 65536))];

        void WriteZeros(long count)
        {
            while (count > 0)
            {
                int n = (int)Math.Min(zeros.Length, count);
                output.Write(zeros, 0, n);
                count -= n;
                done += n;
                progress?.Invoke(done, size);
            }
        }

        foreach (NtfsDataRun run in f.Runs.OrderBy(r => r.Vcn))
        {
            if (done >= size) break;
            long runStart = run.Vcn * cs;
            if (runStart > done) WriteZeros(Math.Min(runStart, size) - done); // lacuna entre trechos
            if (runStart < done) continue;                                    // trecho repetido

            long runBytes = Math.Min(run.Length * cs, size - done);
            if (run.Sparse)
            {
                WriteZeros(runBytes);
                continue;
            }

            long disk = run.Lcn * cs;
            long runDone = 0;
            while (runDone < runBytes)
            {
                // Depois do tamanho inicializado o NTFS considera tudo zero, mesmo que o disco tenha lixo.
                if (done >= initialized)
                {
                    WriteZeros(runBytes - runDone);
                    break;
                }
                int chunk = (int)Math.Min(Math.Min(ChunkSize, runBytes - runDone), initialized - done);
                byte[] part = _reader.ReadBytes(disk + runDone, chunk);
                if (part.Length == 0)
                {
                    warnings.Add("Um trecho do arquivo fica além do fim do volume e não pôde ser lido.");
                    return done;
                }
                output.Write(part, 0, part.Length);
                runDone += part.Length;
                done += part.Length;
                progress?.Invoke(done, size);
                if (part.Length < chunk)
                {
                    warnings.Add("A leitura de um trecho terminou antes do esperado.");
                    return done;
                }
            }
        }

        if (done < size) WriteZeros(size - done);
        return done;
    }

    /// <summary>Guarda os primeiros bytes gravados para conferir a assinatura sem reler o disco.</summary>
    private sealed class SignatureProbe
    {
        private readonly RecoveryResult _result;
        private readonly byte[] _head = new byte[64];
        private int _filled;
        private bool _checked;

        public SignatureProbe(RecoveryResult result) => _result = result;

        public void Feed(ReadOnlySpan<byte> data)
        {
            if (_checked) return;
            int n = Math.Min(data.Length, _head.Length - _filled);
            data[..n].CopyTo(_head.AsSpan(_filled));
            _filled += n;
            if (_filled == _head.Length) Finish();
        }

        public void Finish()
        {
            if (_checked) return;
            _checked = true;
            Fat32Recoverer.CheckSignature(_result, _head.AsSpan(0, _filled));
        }
    }

    /// <summary>Repassa a escrita para o arquivo e alimenta a conferência de assinatura.</summary>
    private sealed class ProbeStream : Stream
    {
        private readonly Stream _inner;
        private readonly SignatureProbe _probe;

        public ProbeStream(Stream inner, SignatureProbe probe)
        {
            _inner = inner;
            _probe = probe;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _probe.Feed(buffer.AsSpan(offset, count));
            _inner.Write(buffer, offset, count);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

internal static class LoadedFileExtensions
{
    public static LoadedFile WithWarnings(this LoadedFile file, List<string> warnings, bool truncated)
    {
        file.Warnings.AddRange(warnings);
        if (truncated) file.Warnings.Add("A leitura terminou antes do esperado; o arquivo foi salvo incompleto.");
        return file;
    }
}

