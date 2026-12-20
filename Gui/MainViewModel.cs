using System.Windows;

namespace RecuperadorDisco.Gui;

public enum AppPage
{
    Home,
    Scanning,
    Results,
    Recovering,
    Summary
}

/// <summary>Pedido de confirmação mostrado pela janela (diálogo próprio no tema).</summary>
public sealed record DialogRequest(string Title, string Message, Tone Tone, string ConfirmText, string? CancelText = "Cancelar",
    string? RequiredPhrase = null);

/// <summary>Estado da janela principal. Todo trabalho pesado roda fora da thread da interface.</summary>
public sealed class MainViewModel : ObservableObject
{
    public const string ConfirmationPhrase = "SIM, ASSUMO O RISCO";

    private AppPage _page = AppPage.Home;
    private DriveEntry? _selectedDrive;
    private ScanMode? _selectedMode;
    private VolumeSession? _session;
    private bool _isBusy;
    private double _progress;
    private bool _indeterminate = true;
    private string _progressStatus = "";
    private string _progressDetail = "";
    private string _progressTitle = "";
    private CancellationTokenSource? _cts;
    private string _search = "";
    private int _category;
    private bool _onlyRecoverable;
    private bool _onlyNew;
    private ResultItem? _selectedItem;
    private string _destination = "";
    private string _destinationText = "Escolha uma pasta em outro disco ou pendrive.";
    private Tone _destinationTone = Tone.Neutral;
    private string? _cloudWarning;
    private DestinationSafetyReport? _safety;
    private string _resultsHeadline = "";
    private string? _resultsNote;
    private string _summaryHeadline = "";
    private bool _isLoadingDrives;
    private string? _homeMessage;

    public Func<DialogRequest, Task<bool>> ShowDialog { get; set; } = _ => Task.FromResult(false);

    public bool IsAdmin { get; } = SystemInfo.IsAdministrator();
    public ObservableList<DriveEntry> Drives { get; } = new();
    public ObservableList<ScanMode> ScanModes { get; } = new();
    public List<ResultItem> AllItems { get; } = new();
    public ObservableList<ResultItem> Items { get; } = new();
    public ObservableList<SummaryCount> SummaryCounts { get; } = new();
    public ObservableList<RecoveryLine> RecoveryLines { get; } = new();

    public static IReadOnlyList<string> Categories { get; } = new[] { "Todos os tipos", "Fotos", "Vídeos", "PDFs", "Documentos e ZIP", "Outros" };

    public AppPage Page { get => _page; private set => Set(ref _page, value); }
    public VolumeSession? Session { get => _session; private set { Set(ref _session, value); Raise(nameof(VolumeSummary)); Raise(nameof(CanRunDeep)); } }
    public string VolumeSummary => _session?.VolumeSummary ?? "";
    public bool IsLoadingDrives { get => _isLoadingDrives; private set => Set(ref _isLoadingDrives, value); }
    public string? HomeMessage { get => _homeMessage; private set { Set(ref _homeMessage, value); Raise(nameof(HasHomeMessage)); } }
    public bool HasHomeMessage => !string.IsNullOrEmpty(_homeMessage);

    public DriveEntry? SelectedDrive
    {
        get => _selectedDrive;
        set
        {
            if (!Set(ref _selectedDrive, value)) return;
            BuildScanModes();
            Raise(nameof(CanStartScan));
            Raise(nameof(SelectedDriveWarning));
        }
    }

    public string? SelectedDriveWarning => _selectedDrive is { IsSystemDrive: true }
        ? "Esta é a unidade do Windows. Ela muda o tempo todo, então arquivos apagados nela são sobrescritos rápido; pare de usar o PC o quanto puder."
        : null;

    public ScanMode? SelectedMode { get => _selectedMode; set { Set(ref _selectedMode, value); Raise(nameof(CanStartScan)); } }
    public bool CanStartScan => IsAdmin && _selectedDrive is { Supported: true } && _selectedMode is not null && !_isBusy;

    public bool IsBusy { get => _isBusy; private set { Set(ref _isBusy, value); Raise(nameof(CanStartScan)); } }
    public double ProgressValue { get => _progress; private set => Set(ref _progress, value); }
    public bool ProgressIndeterminate { get => _indeterminate; private set => Set(ref _indeterminate, value); }
    public string ProgressTitle { get => _progressTitle; private set => Set(ref _progressTitle, value); }
    public string ProgressStatus { get => _progressStatus; private set => Set(ref _progressStatus, value); }
    public string ProgressDetail { get => _progressDetail; private set => Set(ref _progressDetail, value); }

    public string SearchText { get => _search; set { if (Set(ref _search, value)) ApplyFilter(); } }
    public int CategoryIndex { get => _category; set { if (Set(ref _category, value)) ApplyFilter(); } }
    public bool OnlyRecoverable { get => _onlyRecoverable; set { if (Set(ref _onlyRecoverable, value)) ApplyFilter(); } }
    public bool OnlyNew { get => _onlyNew; set { if (Set(ref _onlyNew, value)) ApplyFilter(); } }
    public ResultItem? SelectedItem { get => _selectedItem; set => Set(ref _selectedItem, value); }
    public string ResultsHeadline { get => _resultsHeadline; private set => Set(ref _resultsHeadline, value); }
    public string? ResultsNote { get => _resultsNote; private set { Set(ref _resultsNote, value); Raise(nameof(HasResultsNote)); } }
    public bool HasResultsNote => !string.IsNullOrEmpty(_resultsNote);
    public bool CanRunDeep => _session is not null && !_isBusy;
    public string DeepButtonText => _session?.Kind == VolumeKind.Ntfs ? "Procurar por assinatura" : "Varredura profunda";
    public bool IsStale => _session?.Stale ?? false;

    public int CheckedCount => AllItems.Count(i => i.IsChecked);
    public string CheckedText
    {
        get
        {
            var chosen = AllItems.Where(i => i.IsChecked).ToList();
            return chosen.Count == 0 ? "Nenhum item marcado" : $"{chosen.Count:N0} marcado(s) · {ConsoleUi.FormatSize(chosen.Sum(i => i.Size))}";
        }
    }

    public string SelectionCountText
    {
        get
        {
            int n = CheckedCount;
            return n switch { 0 => "Nenhum arquivo", 1 => "1 arquivo", _ => $"{n:N0} arquivos" };
        }
    }
    public string SelectionSizeText => $"Total a recuperar: {ConsoleUi.FormatSize(AllItems.Where(i => i.IsChecked).Sum(i => i.Size))}";
    public string Destination { get => _destination; set { if (Set(ref _destination, value)) _ = EvaluateDestinationAsync(); } }
    public string DestinationText { get => _destinationText; private set => Set(ref _destinationText, value); }
    public Tone DestinationTone { get => _destinationTone; private set => Set(ref _destinationTone, value); }
    public string? CloudWarning { get => _cloudWarning; private set { Set(ref _cloudWarning, value); Raise(nameof(HasCloudWarning)); } }
    public bool HasCloudWarning => !string.IsNullOrEmpty(_cloudWarning);
    public bool CanRecover => CheckedCount > 0 && _destination.Length > 0 && !_isBusy && _safety is not null && !IsStale;

    public string SummaryHeadline { get => _summaryHeadline; private set => Set(ref _summaryHeadline, value); }
    public string LastDestination { get; private set; } = "";

    private int _conflictIndex;
    private bool _keepFolders = true;
    private string? _summaryDetail;
    private string? _summaryLog;

    public static IReadOnlyList<string> ConflictOptions { get; } = new[] { "Se o nome já existir: renomear", "Se o nome já existir: pular" };
    public int ConflictIndex { get => _conflictIndex; set => Set(ref _conflictIndex, value); }
    public ConflictPolicy Policy => _conflictIndex == 1 ? ConflictPolicy.Pular : ConflictPolicy.Renomear;

    /// <summary>Recria as pastas de origem no destino (evita que fotos de pastas diferentes colidam no mesmo nome).</summary>
    public bool KeepFolders { get => _keepFolders; set => Set(ref _keepFolders, value); }

    public string? SummaryDetail { get => _summaryDetail; private set => Set(ref _summaryDetail, value); }
    public string? SummaryLog { get => _summaryLog; private set { Set(ref _summaryLog, value); Raise(nameof(HasSummaryLog)); } }
    public bool HasSummaryLog => !string.IsNullOrEmpty(_summaryLog);

    // ------------------------------------------------------------------
    // Unidades
    // ------------------------------------------------------------------

    public async Task LoadDrivesAsync()
    {
        IsLoadingDrives = true;
        char? previous = _selectedDrive?.Letter;
        List<DriveEntry> drives = await Task.Run(SystemInfo.ListDrives);
        Drives.Reset(drives);
        SelectedDrive = drives.FirstOrDefault(d => d.Letter == previous && d.Supported)
                        ?? drives.FirstOrDefault(d => d.Supported && !d.IsSystemDrive && d.TypeText == "Removível")
                        ?? drives.FirstOrDefault(d => d.Supported && !d.IsSystemDrive);
        IsLoadingDrives = false;
        HomeMessage = drives.Any(d => d.Supported) ? null : "Nenhuma unidade FAT32 ou NTFS foi encontrada. Conecte o pendrive ou cartão e clique em Atualizar.";
    }

    private void BuildScanModes()
    {
        var modes = new List<ScanMode>();
        if (_selectedDrive is { Supported: true } d)
        {
            if (d.FileSystem == "NTFS")
            {
                modes.Add(new ScanMode { Id = "mft", Glyph = "\uE8B7", Title = "Ler a MFT (recomendado)",
                    Description = "Lista os arquivos apagados com nome e pasta originais. Indica se cada um está residente, contíguo ou fragmentado." });
                modes.Add(new ScanMode { Id = "carve", Glyph = "\uE721", Title = "Procurar por assinatura no espaço livre",
                    Description = "Para quando a MFT já foi reutilizada: acha fotos, vídeos, PDFs e documentos pelo conteúdo, sem o nome original." });
            }
            else
            {
                modes.Add(new ScanMode { Id = "index", Glyph = "\uE8B7", Title = "Análise rápida do índice (recomendado)",
                    Description = "Lê as pastas, reconstrói a parte alta do cluster (FstClusHI) dos arquivos e das pastas apagadas e confere a assinatura." });
                modes.Add(new ScanMode { Id = "deepfree", Glyph = "\uE721", Title = "Varredura profunda no espaço livre",
                    Description = "Índice + pastas órfãs + fotos, PDFs, vídeos e documentos pela assinatura nos clusters livres." });
                modes.Add(new ScanMode { Id = "deepall", Glyph = "\uE9F5", Title = "Varredura profunda em toda a área de dados",
                    Description = "Ignora o mapa da FAT. Mais completa e mais demorada." });
            }
        }
        if (modes.Count > 0) modes[0].IsSelected = true;
        ScanModes.Reset(modes);
        SelectedMode = modes.FirstOrDefault();
    }

    // ------------------------------------------------------------------
    // Análises
    // ------------------------------------------------------------------

    public async Task StartScanAsync()
    {
        if (_selectedDrive is not { } drive || _selectedMode is not { } mode) return;
        HomeMessage = null;

        if (_session is null || _session.Letter != drive.Letter)
        {
            _session?.Dispose();
            Session = null;
            try
            {
                Session = await VolumeSession.OpenAsync(drive.Letter);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HomeMessage = ex.Message;
                return;
            }
        }

        AllItems.Clear();
        Items.Reset(Array.Empty<ResultItem>());
        bool ok = mode.Id switch
        {
            "mft" or "index" => await RunAsync("Analisando", ct => Session!.RunIndexScanAsync(Reporter(), ct)),
            "carve" => await RunAsync("Lendo a MFT", ct => Session!.RunIndexScanAsync(Reporter(), ct))
                       && await RunAsync("Procurando por assinatura", ct => Session!.RunDeepScanAsync(false, Reporter(), ct)),
            "deepfree" => await RunAsync("Varredura profunda", ct => Session!.RunDeepScanAsync(false, Reporter(), ct)),
            "deepall" => await RunAsync("Varredura profunda", ct => Session!.RunDeepScanAsync(true, Reporter(), ct)),
            _ => false
        };
        if (!ok && Session?.FatScan is null && Session?.NtfsScan is null)
        {
            Page = AppPage.Home;
            return;
        }
        ShowResults();
    }

    /// <summary>Varredura extra a partir da tela de resultados (somando aos achados do índice).</summary>
    public async Task RunDeepFromResultsAsync()
    {
        if (_session is null) return;
        await RunAsync(_session.Kind == VolumeKind.Ntfs ? "Procurando por assinatura" : "Varredura profunda",
            ct => _session.RunDeepScanAsync(false, Reporter(), ct));
        ShowResults();
    }

    private Progress<ScanProgressInfo> Reporter() => new(p =>
    {
        ProgressIndeterminate = p.Percent is null;
        if (p.Percent is double v) ProgressValue = v;
        ProgressStatus = p.Status;
        ProgressDetail = p.Detail;
    });

    private async Task<bool> RunAsync(string title, Func<CancellationToken, Task> work)
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        ProgressTitle = title;
        ProgressStatus = "Preparando…";
        ProgressDetail = "";
        ProgressIndeterminate = true;
        Page = AppPage.Scanning;
        try
        {
            await work(_cts.Token);
            return !_cts.IsCancellationRequested;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (ex is not OperationCanceledException)
                await ShowDialog(new DialogRequest("A análise foi interrompida", ex.Message, Tone.Danger, "OK", null));
            return false;
        }
        finally
        {
            IsBusy = false;
            _cts.Dispose();
            _cts = null;
            Raise(nameof(CanRunDeep));
        }
    }

    public void CancelScan() => _cts?.Cancel();

    // ------------------------------------------------------------------
    // Resultados
    // ------------------------------------------------------------------

    private void ShowResults()
    {
        VolumeSession s = _session!;
        // Mantém marcados os itens que continuam na lista (ex.: depois da varredura profunda).
        var keepChecked = new HashSet<object>(AllItems.Where(i => i.IsChecked).Select(i => i.Origin), ReferenceEqualityComparer.Instance);
        AllItems.Clear();
        var notes = new List<string>();

        if (s.FatScan is { } fat)
        {
            AllItems.AddRange(fat.DeletedFiles.Select(f => ResultItem.FromFat(f, ResultSource.Indice)));
            int fixedCount = fat.DeletedFiles.Count(f => f.ReconstructedFirstCluster is not null &&
                f.ClusterReconstruction is ClusterReconstructionStatus.ReconstruidoConfirmado or ClusterReconstructionStatus.ReconstruidoProximoDaPasta);
            int bad = fat.DeletedFiles.Count(f => f.HasVerificationProblem);
            notes.Add($"Reconstrução de clusters (FstClusHI): {fixedCount:N0} arquivo(s) corrigido(s) automaticamente, {bad:N0} com assinatura inválida/não localizada.");
            int unreadable = fat.DeletedFolders.Count(d => !d.WasScanned);
            if (fat.DeletedFolders.Count > 0)
                notes.Add($"Pastas apagadas: {fat.DeletedFolders.Count:N0} ({fat.DeletedFoldersScanned:N0} lidas" +
                          (unreadable > 0 ? $", {unreadable} ilegíveis: a varredura profunda procura o conteúdo delas" : "") + ").");
        }
        if (s.NtfsScan is { } mft)
        {
            AllItems.AddRange(mft.DeletedFiles.Select(ResultItem.FromNtfs));
            notes.Add($"MFT: {mft.RecordsRead:N0} de {mft.TotalRecords:N0} registros lidos, $MFT em {mft.MftFragments} trecho(s)" +
                      (mft.Cancelled ? " (leitura interrompida, lista parcial)" : "") + ".");
            notes.AddRange(mft.Warnings);
        }
        if (s.Deep is { } deep)
        {
            AllItems.AddRange(deep.OrphanFiles.Select(f => ResultItem.FromFat(f, ResultSource.PastaOrfa)));
            AllItems.AddRange(deep.Carved.Select(c => ResultItem.FromCarved(c, s.Kind == VolumeKind.Ntfs)));
            string area = deep.FullArea ? "área inteira" : "espaço livre";
            notes.Add($"Varredura profunda ({area}): {deep.Carved.Count:N0} achado(s) por assinatura" +
                      (s.Kind == VolumeKind.Fat32 ? $", {deep.Orphans.Count:N0} pasta(s) órfã(s)" : "") +
                      (deep.Cancelled ? " (interrompida, resultados parciais)" : "") + ".");
        }

        foreach (ResultItem item in AllItems)
        {
            if (keepChecked.Contains(item.Origin)) item.IsChecked = true;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(ResultItem.IsChecked)) return;
                Raise(nameof(CheckedCount));
                Raise(nameof(CheckedText)); Raise(nameof(SelectionCountText)); Raise(nameof(SelectionSizeText));
                Raise(nameof(CanRecover));
            };
        }

        int recoverable = AllItems.Count(i => i.Recoverable);
        ResultsHeadline = AllItems.Count == 0
            ? "Nada encontrado"
            : $"{AllItems.Count:N0} arquivo(s) encontrado(s) · {recoverable:N0} recuperável(is), {ConsoleUi.FormatSize(AllItems.Where(i => i.Recoverable).Sum(i => i.Size))}";
        ResultsNote = string.Join("\n", notes);
        Raise(nameof(DeepButtonText));
        Raise(nameof(IsStale));
        ApplyFilter();
        RaiseChecked();
        Page = AppPage.Results;

        if (string.IsNullOrEmpty(_destination)) Destination = SuggestDestination();
    }

    private void ApplyFilter()
    {
        IEnumerable<ResultItem> q = AllItems;
        if (_category > 0) q = q.Where(i => (int)i.Category == _category - 1);
        if (_onlyRecoverable) q = q.Where(i => i.Recoverable);
        if (_onlyNew) q = q.Where(i => i.IsNew);
        if (!string.IsNullOrWhiteSpace(_search))
        {
            string term = _search.Trim();
            q = q.Where(i => i.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase));
        }
        Items.Reset(q.ToList());
    }

    /// <summary>Marcar age só nos itens visíveis (filtro atual); desmarcar limpa tudo, inclusive o que está filtrado.</summary>
    public void CheckVisible(bool value)
    {
        foreach (ResultItem i in value ? Items : (IEnumerable<ResultItem>)AllItems)
            if (!value || i.Recoverable) i.IsChecked = value;
        RaiseChecked();
    }

    /// <summary>Marca só os recuperáveis (de todos, não só os visíveis); com newOnly, só os novos achados entre eles.</summary>
    public void SelectOnly(bool newOnly)
    {
        foreach (ResultItem i in AllItems)
            i.IsChecked = i.Selectable && i.Recoverable && (!newOnly || i.IsNew);
        RaiseChecked();
    }
    private void RaiseChecked()
    {
        Raise(nameof(CheckedCount));
        Raise(nameof(CheckedText)); Raise(nameof(SelectionCountText)); Raise(nameof(SelectionSizeText));
        Raise(nameof(CanRecover));
    }

    // ------------------------------------------------------------------
    // Destino e segurança
    // ------------------------------------------------------------------

    private string SuggestDestination()
    {
        char source = _session?.Letter ?? 'C';
        string system = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        if (char.ToUpperInvariant(system[0]) != source)
            return Path.Combine(system, $"Reavo_{source}");
        DriveEntry? other = Drives.FirstOrDefault(d => d.Letter != source && d.TypeText == "Disco fixo" && d.TotalBytes > 0);
        return other is null ? "" : $"{other.Letter}:\\RecuperadorDisco_{source}";
    }

    private async Task EvaluateDestinationAsync()
    {
        string dest = _destination.Trim().Trim('"');
        _safety = null;
        Raise(nameof(CanRecover));
        CloudWarning = null;

        if (dest.Length == 0)
        {
            DestinationText = "Escolha uma pasta em outro disco ou pendrive.";
            DestinationTone = Tone.Neutral;
            return;
        }
        if (!Path.IsPathFullyQualified(dest) || dest.StartsWith(@"\\", StringComparison.Ordinal))
        {
            DestinationText = "Informe o caminho completo de uma pasta local, começando pela letra da unidade.";
            DestinationTone = Tone.Warning;
            return;
        }
        if (_session is null) return;

        char letter = _session.Letter;
        DestinationSafetyReport report;
        try
        {
            report = await Task.Run(() => DiskSafetyInspector.Evaluate(letter, dest));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            DestinationText = $"Não foi possível verificar o destino: {ex.Message}";
            DestinationTone = Tone.Warning;
            return;
        }
        if (dest != _destination.Trim().Trim('"')) return; // o usuário já trocou o caminho

        _safety = report;
        string diskList(IReadOnlyList<uint> disks) => disks.Count == 0 ? "desconhecido" : string.Join(", ", disks.Select(d => $"Disco {d}"));
        (DestinationText, DestinationTone) = report.Risk switch
        {
            DestinationRisk.SamePartition => ($"Mesma partição da origem ({letter}:). Gravar aqui pode sobrescrever o que você quer recuperar.", Tone.Danger),
            DestinationRisk.SameDisk => ($"Mesmo disco físico da origem ({diskList(report.SourceDisks)}), em outra partição. Prefira outro disco.", Tone.Warning),
            DestinationRisk.DifferentDisk => ($"Destino seguro: disco físico diferente da origem.", Tone.Success),
            _ => ($"Não deu para confirmar o disco do destino ({report.Detail}). Confira se não é a própria unidade de origem.", Tone.Warning)
        };
        if (SystemInfo.CloudFolderName(dest) is { } cloud)
            CloudWarning = $"Esta pasta fica dentro do {cloud}: os arquivos recuperados podem ser enviados para a nuvem, ocupando espaço e internet.";
        Raise(nameof(CanRecover));
    }

    // ------------------------------------------------------------------
    // Recuperação
    // ------------------------------------------------------------------

    public async Task RecoverAsync()
    {
        if (_session is null || _safety is null) return;
        var chosen = AllItems.Where(i => i.IsChecked).ToList();
        if (chosen.Count == 0) return;
        string dest = Path.GetFullPath(_destination.Trim().Trim('"'));

        switch (_safety.Risk)
        {
            case DestinationRisk.SamePartition:
                if (!await ShowDialog(new DialogRequest("Destino na mesma partição",
                        $"A pasta escolhida fica NA MESMA PARTIÇÃO ({_session.Letter}:) de onde os arquivos foram apagados. " +
                        "Gravar ali pode sobrescrever os próprios dados que você quer recuperar e corromper os demais arquivos deste lote, de forma permanente.\n\n" +
                        "O recomendado é cancelar e escolher uma pasta em outro disco ou pendrive. Para continuar mesmo assim, digite a frase abaixo.",
                        Tone.Danger, "Gravar mesmo assim", "Cancelar", ConfirmationPhrase)))
                    return;
                break;
            case DestinationRisk.SameDisk:
                if (!await ShowDialog(new DialogRequest("Mesmo disco físico",
                        "O destino é outra partição do mesmo disco. Os dados apagados não serão sobrescritos diretamente, mas o ideal é salvar em outro disco ou pendrive.",
                        Tone.Warning, "Continuar")))
                    return;
                break;
            case DestinationRisk.Unknown:
                if (!await ShowDialog(new DialogRequest("Destino não confirmado",
                        "Não foi possível confirmar em qual disco físico fica o destino. Confira se ele não está no mesmo pendrive ou cartão de origem.",
                        Tone.Warning, "Continuar")))
                    return;
                break;
        }

        try
        {
            Directory.CreateDirectory(dest);
            string? root = Path.GetPathRoot(dest);
            long needed = chosen.Sum(i => i.Size);
            if (root is not null && new DriveInfo(root).AvailableFreeSpace < needed &&
                !await ShowDialog(new DialogRequest("Pouco espaço no destino",
                    $"São necessários {ConsoleUi.FormatSize(needed)} e há {ConsoleUi.FormatSize(new DriveInfo(root).AvailableFreeSpace)} livres.",
                    Tone.Warning, "Tentar mesmo assim")))
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await ShowDialog(new DialogRequest("Não foi possível usar a pasta", ex.Message, Tone.Danger, "OK", null));
            return;
        }

        var jobs = chosen.Select(i => i.CreateJob(dest, KeepFolders)).ToList();
        bool samePartition = _safety.Risk == DestinationRisk.SamePartition;
        ConflictPolicy policy = Policy;

        _cts = new CancellationTokenSource();
        IsBusy = true;
        ProgressTitle = "Recuperando";
        ProgressStatus = "Preparando…";
        ProgressDetail = dest;
        ProgressIndeterminate = false;
        ProgressValue = 0;
        Page = AppPage.Recovering;

        BatchReport report;
        try
        {
            report = await _session.RecoverAsync(jobs, dest, samePartition, policy, new Progress<RecoveryProgressInfo>(p =>
            {
                ProgressValue = p.Percent;
                ProgressStatus = $"Arquivo {p.Index:N0} de {p.Count:N0}";
                ProgressDetail = p.Name;
            }), _cts.Token);
        }
        catch (Exception ex)
        {
            // Não deveria acontecer (o lote registra cada item), mas nunca some sem aviso.
            await ShowDialog(new DialogRequest("A recuperação foi interrompida", ex.Message, Tone.Danger, "OK", null));
            Page = AppPage.Results;
            return;
        }
        finally
        {
            IsBusy = false;
            _cts.Dispose();
            _cts = null;
        }

        ShowSummary(report);
    }

    private void ShowSummary(BatchReport s)
    {
        LastDestination = s.Destination;
        SummaryHeadline = (s.Cancelled ? "Recuperação cancelada: " : "") +
                          $"{s.Written:N0} de {s.Selected:N0} arquivo(s) gravado(s) · {ConsoleUi.FormatSize(s.BytesWritten)}";
        var parts = new List<string> { $"{s.Selected:N0} selecionado(s)", $"{s.Written:N0} gravado(s)" };
        if (s.Renamed > 0) parts.Add($"{s.Renamed:N0} com nome trocado");
        if (s.Skipped > 0) parts.Add($"{s.Skipped:N0} ignorado(s) por nome repetido");
        if (s.Failed > 0) parts.Add($"{s.Failed:N0} com falha");
        if (s.NotProcessed > 0) parts.Add($"{s.NotProcessed:N0} não processado(s)");
        SummaryDetail = string.Join(" · ", parts) +
                        (s.Balanced ? "" : " · a contagem não fechou com o total selecionado; confira o relatório .txt");
        SummaryLog = s.LogPath is not null ? $"Relatório completo: {s.LogPath}"
                   : s.LogError is not null ? $"Não foi possível gravar o relatório .txt: {s.LogError}" : null;

        SummaryCounts.Reset(new[]
        {
            new SummaryCount("Selecionados", s.Selected, Tone.Neutral),
            new SummaryCount("Gravados", s.Written, s.Written > 0 ? Tone.Accent : Tone.Neutral),
            new SummaryCount("Validados por assinatura", s.Validated, Tone.Success),
            new SummaryCount("Ignorados/colisões", s.Skipped + s.Renamed, s.Skipped + s.Renamed > 0 ? Tone.Warning : Tone.Neutral),
            new SummaryCount("Divergentes", s.Divergent, s.Divergent > 0 ? Tone.Warning : Tone.Neutral),
            new SummaryCount("Falhas", s.Failed + s.NotProcessed, s.Failed + s.NotProcessed > 0 ? Tone.Danger : Tone.Neutral)
        });

        var lines = new List<RecoveryLine>();
        foreach (BatchItemResult item in s.Items)
        {
            RecoveryResult? r = item.Result;
            string outName = r?.OutputPath is { } op ? Path.GetFileName(op) : item.Job.Name;
            switch (item.Outcome)
            {
                case BatchOutcome.Falha:
                    lines.Add(new RecoveryLine { Name = item.Job.Name, Message = "Falha: " + item.Message, Tone = Tone.Danger });
                    break;
                case BatchOutcome.NaoProcessado:
                    lines.Add(new RecoveryLine { Name = item.Job.Name, Message = item.Message ?? "Não processado.", Tone = Tone.Danger });
                    break;
                case BatchOutcome.IgnoradoColisao:
                    lines.Add(new RecoveryLine { Name = item.Job.Name, Message = "Ignorado: " + item.Message, Tone = Tone.Warning });
                    break;
                default:
                    var text = new List<string>();
                    if (r!.Signature == SignatureCheck.Match) text.Add($"Assinatura {r.SignatureName} confere.");
                    else if (r.Signature == SignatureCheck.NotApplicable) text.Add("Gravado (tipo sem assinatura conhecida).");
                    text.AddRange(r.Warnings);
                    text.AddRange(r.Notes);
                    lines.Add(new RecoveryLine
                    {
                        Name = outName,
                        Message = string.Join(" ", text),
                        Tone = r.Warnings.Count > 0 || item.Outcome == BatchOutcome.GravadoRenomeado ? Tone.Warning
                             : r.Signature == SignatureCheck.Match ? Tone.Success : Tone.Neutral
                    });
                    break;
            }
        }
        RecoveryLines.Reset(lines.OrderBy(l => l.Tone switch { Tone.Danger => 0, Tone.Warning => 1, _ => 2 }));

        if (s.WroteToSource)
        {
            ResultsNote = "Houve gravação na própria unidade de origem. Refaça a análise antes de recuperar mais arquivos, porque os status mudaram.";
            Raise(nameof(IsStale));
        }
        Raise(nameof(CanRecover));
        Page = AppPage.Summary;
    }

    /// <summary>Recria os itens visíveis para que as cores por tom sigam o tema novo.</summary>
    public void RefreshTheme()
    {
        ResultItem? selected = _selectedItem;
        Items.Reset(Items.ToList());
        SummaryCounts.Reset(SummaryCounts.ToList());
        RecoveryLines.Reset(RecoveryLines.ToList());
        SelectedItem = null;
        SelectedItem = selected;
        Raise(nameof(DestinationTone));
    }

    public void GoHome()
    {
        if (_isBusy) return;
        Page = AppPage.Home;
    }

    public void BackToResults()
    {
        if (_session is null) { Page = AppPage.Home; return; }
        Page = AppPage.Results;
    }

    public async Task RescanAsync()
    {
        if (_session is null) return;
        _session.Stale = false;
        await RunAsync("Analisando de novo", ct => _session.RunIndexScanAsync(Reporter(), ct));
        ShowResults();
    }

    /// <summary>Há arquivos encontrados na tela de resultados (fechar perderia a lista).</summary>
    public bool HasResultsOnScreen => Page == AppPage.Results && AllItems.Count > 0;

    /// <summary>
    /// Pede o cancelamento da análise/recuperação e espera ela terminar (no máximo <paramref name="max"/>),
    /// para o arquivo parcial ser apagado e a unidade ser fechada só depois que ninguém mais lê dela.
    /// </summary>
    public async Task CancelAndWaitAsync(TimeSpan max)
    {
        _cts?.Cancel();
        var limit = DateTime.UtcNow + max;
        while (IsBusy && DateTime.UtcNow < limit)
            await Task.Delay(50);
    }
    public void Shutdown()
    {
        _cts?.Cancel();
        _session?.Dispose();
    }

    public static void OpenFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            MessageBox.Show("Não foi possível abrir a pasta.", "Reavo");
        }
    }
}
