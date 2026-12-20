using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace RecuperadorDisco.Gui;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action _run;
    private readonly Func<bool>? _can;

    public RelayCommand(Action run, Func<bool>? can = null)
    {
        _run = run;
        _can = can;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _can?.Invoke() ?? true;
    public void Execute(object? parameter) => _run();
}

public enum ResultSource
{
    Indice,
    PastaOrfa,
    Assinatura,
    Mft
}

public enum ResultCategory
{
    Fotos,
    Videos,
    Pdfs,
    Documentos,
    Outros
}

/// <summary>
/// Uma linha da lista de resultados, igual para FAT32 (índice, pasta órfã), NTFS (MFT) e carving.
/// Guarda o objeto original do motor, então nenhuma informação (FstClusHI, data runs) se perde.
/// </summary>
public sealed class ResultItem : ObservableObject
{
    private static readonly HashSet<string> PhotoExt = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jpe", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".tif", ".tiff", ".dng", ".nef", ".cr2", ".arw", ".avif" };
    private static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".m4v", ".avi", ".wmv", ".mkv", ".3gp", ".mts", ".webm" };
    private static readonly HashSet<string> DocExt = new(StringComparer.OrdinalIgnoreCase)
        { ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".txt", ".rtf", ".csv", ".zip", ".rar", ".7z" };
    private static readonly HashSet<string> PreviewExt = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jpe", ".png", ".gif", ".bmp", ".tif", ".tiff" };

    private bool _isChecked;

    public DeletedFileEntry? Entry { get; init; }
    public CarvedFile? Carved { get; init; }
    public NtfsDeletedFile? Ntfs { get; init; }
    public ResultSource Source { get; init; }

    public required string Name { get; init; }
    public string Folder { get; init; } = "";
    public long Size { get; init; }
    public DateTime? Modified { get; init; }
    public string StatusText { get; init; } = "";
    public Tone StatusTone { get; init; }
    public string Badge { get; init; } = "";
    public Tone BadgeTone { get; init; }
    public string BadgeTip { get; init; } = "";
    public bool Recoverable { get; init; }
    public bool Selectable { get; init; }
    public bool IsNew { get; init; } = true;
    public string LocationText { get; init; } = "";
    public string? OrphanLabel { get; init; }
    public IReadOnlyList<string> Details { get; init; } = Array.Empty<string>();

    public string Extension => Path.GetExtension(Name);
    public string SizeText => ConsoleUi.FormatSize(Size);
    public string ModifiedText => Modified?.ToString("dd/MM/yyyy HH:mm", ConsoleUi.PtBr) ?? "—";

    /// <summary>
    /// Linha secundária da lista: na raiz mostra só a data; dentro de uma pasta, "\Pasta · data".
    /// Sem data e na raiz, mostra só a origem do achado para a linha não ficar vazia.
    /// </summary>
    public string FolderDateText
    {
        get
        {
            bool root = Folder.Length == 0 || Folder == "\\";
            if (root) return Modified is null ? SourceText : ModifiedText;
            return Modified is null ? Folder : $"{Folder}  ·  {ModifiedText}";
        }
    }

    private static readonly HashSet<string> PlayableVideoExt = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".m4v", ".wmv", ".avi", ".3gp", ".mov" };

    /// <summary>Vídeos curtos (até 30 MB) ganham prévia muda em loop no painel de detalhes.</summary>
    public bool CanPreviewVideo => PlayableVideoExt.Contains(Extension) && Selectable && Size is > 0 and <= 30L * 1024 * 1024;
    public string FullPath => Folder.Length == 0 ? Name : (Folder == "\\" ? "\\" + Name : Folder + "\\" + Name);
    public string SourceText => Source switch
    {
        ResultSource.Indice => "Índice FAT32",
        ResultSource.PastaOrfa => "Pasta órfã",
        ResultSource.Assinatura => "Assinatura",
        _ => "MFT"
    };

    public ResultCategory Category => Carved?.Category switch
    {
        CarvedCategory.Fotos => ResultCategory.Fotos,
        CarvedCategory.Videos => ResultCategory.Videos,
        CarvedCategory.PDFs => ResultCategory.Pdfs,
        CarvedCategory.DocsZip => ResultCategory.Documentos,
        _ => PhotoExt.Contains(Extension) ? ResultCategory.Fotos
           : VideoExt.Contains(Extension) ? ResultCategory.Videos
           : Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? ResultCategory.Pdfs
           : DocExt.Contains(Extension) ? ResultCategory.Documentos
           : ResultCategory.Outros
    };

    public string Glyph => Category switch
    {
        ResultCategory.Fotos => "\uEB9F",
        ResultCategory.Videos => "\uE714",
        ResultCategory.Pdfs => "\uEA90",
        ResultCategory.Documentos => "\uE8A5",
        _ => "\uE7C3"
    };

    public Tone GlyphTone => Category switch
    {
        ResultCategory.Fotos => Tone.Accent,
        ResultCategory.Videos => Tone.Warning,
        ResultCategory.Pdfs => Tone.Danger,
        ResultCategory.Documentos => Tone.Success,
        _ => Tone.Neutral
    };

    public bool CanPreview => PreviewExt.Contains(Extension) && Selectable && Size is > 0 and <= 40L * 1024 * 1024;

    public bool IsChecked
    {
        get => _isChecked;
        set { if (Selectable || !value) Set(ref _isChecked, value); }
    }

    /// <summary>Objeto original do motor (usado para manter a marcação quando a lista é refeita).</summary>
    public object Origin => (object?)Entry ?? (object?)Ntfs ?? Carved!;

    private static string AppendFolders(string root, string folderPath)
    {
        string folder = root;
        foreach (string part in folderPath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            folder = Path.Combine(folder, Fat32Recoverer.SanitizeFileName(part));
        return folder;
    }

    /// <summary>
    /// Monta o pedido de recuperação. Com <paramref name="keepFolders"/>, os arquivos do índice FAT32 vão para a
    /// pasta de origem recriada (como já acontece no NTFS), o que evita colisões entre pastas; sem ele, segue o
    /// padrão do modo console (todos na raiz do destino).
    /// </summary>
    public RecoveryJob CreateJob(string destination, bool keepFolders = false)
    {
        if (Entry is { IsOrphan: false } && keepFolders)
            return RecoveryJob.ForEntry(Entry, AppendFolders(destination, Entry.FolderPath));
        if (Carved is not null) return RecoveryJob.ForCarved(Carved, destination);
        if (Ntfs is not null)
        {
            string folder = destination;
            foreach (string part in Ntfs.FolderPath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                folder = Path.Combine(folder, Fat32Recoverer.SanitizeFileName(part));
            return RecoveryJob.ForNtfs(Ntfs, folder);
        }
        if (Entry is { IsOrphan: true })
            return RecoveryJob.ForEntry(Entry, Path.Combine(destination, "Pastas_Orfas",
                Fat32Recoverer.SanitizeFileName(Entry.FolderPath.TrimStart('\\'))));
        return RecoveryJob.ForEntry(Entry!, destination);
    }

    // ------------------------------------------------------------------
    // Fábricas a partir dos objetos dos motores
    // ------------------------------------------------------------------

    private static Tone FatStatusTone(RecoveryStatus s) => s switch
    {
        RecoveryStatus.SingleClusterOk or RecoveryStatus.MultiClusterContiguous => Tone.Success,
        RecoveryStatus.PossibleOverwrite => Tone.Danger,
        _ => Tone.Muted
    };

    private static Tone VerificationTone(ClusterReconstructionStatus s) => s switch
    {
        ClusterReconstructionStatus.OriginalOK or ClusterReconstructionStatus.ReconstruidoConfirmado => Tone.Success,
        ClusterReconstructionStatus.ReconstruidoProximoDaPasta => Tone.Accent,
        ClusterReconstructionStatus.Ambiguo or ClusterReconstructionStatus.NaoEncontrado => Tone.Warning,
        _ => Tone.Muted
    };

    public static ResultItem FromFat(DeletedFileEntry f, ResultSource source)
    {
        var details = new List<string>
        {
            $"Origem: {(source == ResultSource.PastaOrfa ? f.SourceLabel ?? "pasta órfã" : "índice da FAT32")}",
            $"Cluster gravado: {f.RawFirstCluster:N0} (HI 0x{f.RawClusterHigh:X4}, LO 0x{f.RawClusterLow:X4})",
            f.ReconstructedFirstCluster is uint rc
                ? $"Cluster usado na recuperação: {rc:N0} (HI reconstruído = {rc >> 16})"
                : $"Cluster usado na recuperação: {f.FirstCluster:N0}",
            $"Verificação: {f.VerificationLongText}"
        };
        if (f.ReconstructionNote is not null) details.Add(f.ReconstructionNote);
        if (f.NeededClusters > 0) details.Add($"Clusters necessários: {f.NeededClusters:N0}" + (f.BusyClusters > 0 ? $" ({f.BusyClusters:N0} já em uso)" : ""));
        if (f.NameFromLfn && !f.LfnChecksumConfirmed) details.Add("Nome longo reconstruído sem confirmação do checksum.");

        return new ResultItem
        {
            Entry = f,
            Source = source,
            Name = f.DisplayName,
            Folder = f.FolderPath,
            Size = f.FileSize,
            Modified = f.Modified,
            StatusText = f.Status.ToDisplayText(),
            StatusTone = FatStatusTone(f.Status),
            Badge = f.VerificationText,
            BadgeTone = VerificationTone(f.ClusterReconstruction),
            BadgeTip = f.VerificationLongText,
            Recoverable = f.Status.IsRecoverable(),
            Selectable = f.Status.IsSelectable(),
            LocationText = f.ReconstructedFirstCluster is not null ? $"Cluster {f.FirstCluster:N0}*" : $"Cluster {f.FirstCluster:N0}",
            Details = details
        };
    }

    public static ResultItem FromNtfs(NtfsDeletedFile f)
    {
        Tone tone = f.Status switch
        {
            NtfsRecoveryStatus.Resident or NtfsRecoveryStatus.Contiguous => Tone.Success,
            NtfsRecoveryStatus.Fragmented => Tone.Accent,
            NtfsRecoveryStatus.PossibleOverwrite or NtfsRecoveryStatus.Compressed => Tone.Warning,
            NtfsRecoveryStatus.Encrypted => Tone.Danger,
            _ => Tone.Muted
        };
        string badge = f.Status switch
        {
            NtfsRecoveryStatus.Resident => "Residente",
            NtfsRecoveryStatus.Contiguous => "Contíguo",
            NtfsRecoveryStatus.Fragmented => $"Fragmentado ({f.FragmentCount})",
            NtfsRecoveryStatus.PossibleOverwrite => "Sobrescrita?",
            NtfsRecoveryStatus.NoRuns => "Sem data runs",
            NtfsRecoveryStatus.Compressed => "Comprimido",
            NtfsRecoveryStatus.Encrypted => "Criptografado",
            _ => "Vazio"
        };
        var details = new List<string>
        {
            $"Origem: registro {f.RecordNumber:N0} da MFT (sequência {f.Sequence})",
            $"Situação: {f.Status.ToDisplayText()}"
        };
        if (f.ResidentData is null && f.Runs.Count > 0)
        {
            details.Add($"Trechos (data runs): {f.FragmentCount:N0}, {f.TotalClusters:N0} cluster(s)");
            foreach (NtfsDataRun r in f.Runs.Take(6))
                details.Add(r.Sparse ? $"  VCN {r.Vcn:N0}: {r.Length:N0} cluster(s) esparsos (zeros)" : $"  VCN {r.Vcn:N0}: LCN {r.Lcn:N0}, {r.Length:N0} cluster(s)");
            if (f.Runs.Count > 6) details.Add($"  … e mais {f.Runs.Count - 6} trecho(s)");
        }
        if (f.BusyClusters > 0) details.Add($"{f.BusyClusters:N0} cluster(s) já estão em uso por outro arquivo.");
        if (f.ParentDeleted) details.Add("A pasta original também foi apagada.");
        if (f.ParentUnknown) details.Add("A pasta original não foi identificada (registro reaproveitado).");
        if (f.RunsIncomplete) details.Add("A lista de trechos está incompleta; o que faltar sai com zeros.");

        return new ResultItem
        {
            Ntfs = f,
            Source = ResultSource.Mft,
            Name = f.Name,
            Folder = f.FolderPath,
            Size = f.FileSize,
            Modified = f.Modified,
            StatusText = f.Status.ToDisplayText(),
            StatusTone = tone,
            Badge = badge,
            BadgeTone = tone,
            BadgeTip = f.Status.ToDisplayText(),
            Recoverable = f.Status.IsRecoverable(),
            Selectable = f.Status.IsSelectable(),
            LocationText = f.ResidentData is not null ? "Na MFT" : f.FirstLcn is long l ? $"LCN {l:N0}" : "—",
            Details = details
        };
    }

    public static ResultItem FromCarved(CarvedFile c, bool ntfs)
    {
        string origin = c.AlreadyInIndex
            ? (c.IndexName is { } n ? $"Já listado como {n}" : "Já listado no índice")
            : "Novo achado";
        var details = new List<string>
        {
            $"Origem: varredura por assinatura ({c.TypeLabel})",
            $"{(ntfs ? "LCN" : "Cluster")} inicial: {c.StartCluster:N0} (byte {c.StartByteOffset:N0})",
            c.CleanEndFound ? "Fim do arquivo confirmado pela estrutura." : (c.Note ?? "Fim do arquivo não confirmado; pode estar incompleto."),
            origin
        };
        if (c.BusyClusters > 0) details.Add($"{c.BusyClusters:N0} cluster(s) do trecho estão em uso por outros arquivos.");

        return new ResultItem
        {
            Carved = c,
            Source = ResultSource.Assinatura,
            Name = c.FileName,
            Folder = c.FolderName,
            Size = c.EstimatedSizeBytes,
            StatusText = c.CleanEndFound ? "Fim confirmado" : "Fim não confirmado",
            StatusTone = c.CleanEndFound ? Tone.Success : Tone.Warning,
            Badge = c.AlreadyInIndex ? "Já no índice" : "Novo",
            BadgeTone = c.AlreadyInIndex ? Tone.Muted : Tone.Accent,
            BadgeTip = origin,
            Recoverable = true,
            Selectable = true,
            IsNew = !c.AlreadyInIndex,
            LocationText = $"{(ntfs ? "LCN" : "Cluster")} {c.StartCluster:N0}",
            Details = details
        };
    }
}

/// <summary>Um modo de análise oferecido para a unidade escolhida.</summary>
public sealed class ScanMode : ObservableObject
{
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public string Glyph { get; init; } = "\uE721";
}

/// <summary>Cartão de contagem no resumo da recuperação.</summary>
public sealed record SummaryCount(string Label, int Value, Tone Tone);

/// <summary>Linha do relatório final da recuperação.</summary>
public sealed class RecoveryLine
{
    public required string Name { get; init; }
    public required string Message { get; init; }
    public Tone Tone { get; init; }
    public string Glyph => Tone switch
    {
        Tone.Success => "\uE73E",
        Tone.Danger => "\uE711",
        Tone.Warning => "\uE7BA",
        _ => "\uE946"
    };
}

public sealed class ObservableList<T> : ObservableCollection<T>
{
    public void Reset(IEnumerable<T> items)
    {
        Items.Clear();
        foreach (T item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }
}
