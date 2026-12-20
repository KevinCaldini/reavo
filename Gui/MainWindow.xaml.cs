using System.Diagnostics;
using System.Net.Http;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace RecuperadorDisco.Gui;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private FrameworkElement? _current;
    private AppPage _currentPage = AppPage.Home;
    private TaskCompletionSource<bool>? _dialog;
    private string? _requiredPhrase;
    private CancellationTokenSource? _previewCts;

    public MainWindow()
    {
        InitializeComponent();
        ThemeManager.Attach(this);
        DataContext = _vm;
        _current = HomePage;
        _vm.ShowDialog = ShowDialogAsync;
        _vm.KeepFolders = AppSettings.Current.KeepFolders;
        _vm.ConflictIndex = AppSettings.Current.ConflictIndex;
        _vm.PropertyChanged += OnViewModelChanged;
        Loaded += async (_, _) => { CleanPreviewFolder(); _ = CheckUpdatesOnStartAsync(); await _vm.LoadDrivesAsync(); };
        Closing += OnClosing;
        ThemeManager.ThemeChanged += (_, _) => _vm.RefreshTheme();
        StateChanged += (_, _) => UpdateWindowState();
        // Clique numa área vazia (fundo, cartões, títulos) tira o foco da busca/campos.
        // MouseDown só chega aqui quando nenhum controle tratou o clique.
        MouseDown += (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox or ComboBox && e.OriginalSource is not TextBox)
            {
                Root.Focus(); // a raiz recebe o foco: a busca perde o destaque e os atalhos continuam funcionando
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            // Sem o menu de sistema, garante o Alt+F4.
            if (e.Key == System.Windows.Input.Key.System && e.SystemKey == System.Windows.Input.Key.F4)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    // ------------------------------------------------------------------
    // Barra de título própria
    // ------------------------------------------------------------------

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    /// <summary>
    /// Maximizada, a janela sem moldura passa um pouco das bordas da tela: compensa com margem
    /// para nada ficar cortado e troca o ícone de maximizar/restaurar.
    /// </summary>
    private void UpdateWindowState()
    {
        bool max = WindowState == WindowState.Maximized;
        Thickness frame = SystemParameters.WindowResizeBorderThickness;
        Root.Margin = max ? new Thickness(frame.Left + 1, frame.Top + 1, frame.Right + 1, frame.Bottom + 1) : new Thickness(0);
        MaxButton.Content = max ? "\uE923" : "\uE922";
        MaxButton.ToolTip = max ? "Restaurar" : "Maximizar";
    }

    // ------------------------------------------------------------------
    // Navegação com deslizamento
    // ------------------------------------------------------------------

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.Page)) return;
        AppPage page = _vm.Page;
        FrameworkElement target = page switch
        {
            AppPage.Home => HomePage,
            AppPage.Scanning or AppPage.Recovering => ProgressPage,
            AppPage.Results => ResultsPage,
            _ => SummaryPage
        };
        bool forward = page >= _currentPage;
        _currentPage = page;
        if (ReferenceEquals(target, _current)) return;
        if (_settingsOpen)
        {
            // Configurações abertas: troca a página de trás sem animação; ela aparece ao voltar.
            if (_current is not null) _current.Visibility = Visibility.Collapsed;
            _current = target;
            return;
        }
        PageTransition.Show(_current, target, forward);
        _current = target;
    }

    /// <summary>
    /// Fechar: sem pergunta na tela inicial; com análise/recuperação em andamento ou com arquivos
    /// encontrados na tela, pede confirmação (o foco fica em "Cancelar", então Enter não fecha por engano).
    /// Confirmado durante um processo, cancela e espera ele terminar antes de fechar a unidade.
    /// </summary>
    private bool _closeConfirmed;

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed) return;
        bool busy = _vm.IsBusy;
        if (!busy && !_vm.HasResultsOnScreen)
        {
            _previewCts?.Cancel();
            StopVideo();
            _vm.Shutdown();
            return;
        }

        e.Cancel = true;
        DialogRequest ask = busy
            ? new DialogRequest("Fechar o Reavo?",
                "Uma varredura ou recuperação ainda está em andamento. Tem certeza que deseja fechar? Isso interromperá o processo atual.",
                Tone.Warning, "Fechar", "Cancelar")
            : new DialogRequest("Fechar o Reavo?",
                "Você já possui arquivos encontrados nesta tela. Tem certeza que deseja fechar?",
                Tone.Warning, "Fechar", "Cancelar");
        if (!await ShowDialogAsync(ask)) return;

        _closeConfirmed = true;
        _previewCts?.Cancel();
        StopVideo();
        if (_vm.IsBusy) await _vm.CancelAndWaitAsync(TimeSpan.FromSeconds(5));
        _vm.Shutdown();
        Close();
    }

    // ------------------------------------------------------------------
    // Ações
    // ------------------------------------------------------------------

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _vm.LoadDrivesAsync();

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScanMode mode }) _vm.SelectedMode = mode;
    }

    private async void StartScan_Click(object sender, RoutedEventArgs e) => await _vm.StartScanAsync();
    private async void Deep_Click(object sender, RoutedEventArgs e) => await _vm.RunDeepFromResultsAsync();
    private async void Rescan_Click(object sender, RoutedEventArgs e) => await _vm.RescanAsync();
    private void Cancel_Click(object sender, RoutedEventArgs e) => _vm.CancelScan();
    private void Home_Click(object sender, RoutedEventArgs e) => _vm.GoHome();
    private void BackToResults_Click(object sender, RoutedEventArgs e) => _vm.BackToResults();
    private void CheckAll_Click(object sender, RoutedEventArgs e) => _vm.CheckVisible(true);
    private void UncheckAll_Click(object sender, RoutedEventArgs e) => _vm.CheckVisible(false);
    private void SelectRecoverable_Click(object sender, RoutedEventArgs e) => _vm.SelectOnly(newOnly: false);
    private void SelectNew_Click(object sender, RoutedEventArgs e) => _vm.SelectOnly(newOnly: true);

    /// <summary>Menu "Seleção": abre logo abaixo do botão, no estilo dos menus do Windows 11.</summary>
    private void SelectionMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button || button.ContextMenu is not { } menu) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 4;
        menu.DataContext = _vm;
        menu.IsOpen = true;
    }
    private async void Recover_Click(object sender, RoutedEventArgs e) => await _vm.RecoverAsync();
    private void OpenFolder_Click(object sender, RoutedEventArgs e) => MainViewModel.OpenFolder(_vm.LastDestination);

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Escolha onde salvar os arquivos recuperados" };
        string current = _vm.Destination.Trim();
        if (current.Length > 0 && Directory.Exists(current)) dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) == true) _vm.Destination = dialog.FolderName;
    }

    // ------------------------------------------------------------------
    // Configurações: tela própria com deslize (entra pela direita, volta pela esquerda)
    // ------------------------------------------------------------------

    private bool _settingsOpen;
    private bool _loadingSettings;
    private Updater.UpdateInfo? _available;
    private CancellationTokenSource? _updateCts;

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsOpen) { CloseSettings(); return; }
        _loadingSettings = true;
        AppSettings cfg = AppSettings.Current;
        ThemeCombo.SelectedIndex = (int)ThemeManager.Mode;
        AutoUpdateToggle.IsChecked = cfg.CheckUpdatesOnStart;
        KeepFoldersToggle.IsChecked = cfg.KeepFolders;
        ConflictCombo.SelectedIndex = cfg.ConflictIndex;
        VideoPreviewToggle.IsChecked = cfg.VideoPreview;
        NotesList.ItemsSource ??= ReleaseHistory.Notes;
        _loadingSettings = false;
        RefreshUpdateRow();

        _settingsOpen = true;
        SettingsScroll.ScrollToTop();
        PageTransition.Show(_current, SettingsPage, forward: true);
    }

    private void SettingsBack_Click(object sender, RoutedEventArgs e) => CloseSettings();

    private void CloseSettings()
    {
        if (!_settingsOpen) return;
        _settingsOpen = false;
        if (_current is not null) PageTransition.Show(SettingsPage, _current, forward: false);
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || ThemeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (Enum.TryParse(tag, out ThemeMode mode) && mode != ThemeManager.Mode) ThemeManager.SetMode(mode);
    }

    private void AutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.CheckUpdatesOnStart = AutoUpdateToggle.IsChecked == true;
        AppSettings.Current.Save();
    }

    private void KeepFolders_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.KeepFolders = KeepFoldersToggle.IsChecked == true;
        AppSettings.Current.Save();
        _vm.KeepFolders = AppSettings.Current.KeepFolders;
    }

    private void ConflictCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || ConflictCombo.SelectedIndex < 0) return;
        AppSettings.Current.ConflictIndex = ConflictCombo.SelectedIndex;
        AppSettings.Current.Save();
        _vm.ConflictIndex = ConflictCombo.SelectedIndex;
    }

    private void VideoPreview_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.VideoPreview = VideoPreviewToggle.IsChecked == true;
        AppSettings.Current.Save();
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void Repo_Click(object sender, RoutedEventArgs e) => OpenUrl(Updater.RepoUrl);
    private void ReleasePage_Click(object sender, RoutedEventArgs e) => OpenUrl(_available?.PageUrl ?? Updater.RepoUrl + "/releases");

    private void RefreshUpdateRow(string? status = null)
    {
        UpdateTitle.Text = $"Reavo {Updater.CurrentVersionText}";
        bool hasNew = _available is not null;
        UpdateDot.Visibility = hasNew ? Visibility.Visible : Visibility.Collapsed;
        ThemeButton.ToolTip = hasNew ? $"Configurações · versão {_available!.Version.ToString(3)} disponível" : "Configurações";
        ReleasePageButton.Visibility = hasNew ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtonText.Text = hasNew ? "Baixar e instalar" : "Procurar atualizações";
        UpdateButtonGlyph.Text = hasNew ? "\uE896" : "\uE72C";
        if (hasNew)
        {
            UpdateButton.SetResourceReference(StyleProperty, "Button.Accent");
            UpdateButtonGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.OnAccent");
            UpdateButtonText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.OnAccent");
        }
        else
        {
            UpdateButton.ClearValue(StyleProperty);
            UpdateButtonGlyph.ClearValue(TextBlock.ForegroundProperty);
            UpdateButtonText.ClearValue(TextBlock.ForegroundProperty);
        }
        UpdateStatus.Text = status ?? (hasNew
            ? $"A versão {_available!.Version.ToString(3)} está disponível."
            : "Procure a versão mais nova publicada no GitHub.");
    }

    /// <summary>Ao abrir: procura em silêncio; com versão nova, só acende o ponto na engrenagem.</summary>
    private async Task CheckUpdatesOnStartAsync()
    {
        if (!AppSettings.Current.CheckUpdatesOnStart) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            var latest = await Updater.GetLatestAsync(CancellationToken.None);
            if (latest is not null && latest.Version > Updater.CurrentVersion)
            {
                _available = latest;
                RefreshUpdateRow();
            }
        }
        catch (Exception)
        {
            // Sem internet ou GitHub fora do ar: tenta de novo na próxima vez.
        }
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCts is not null) return;
        _updateCts = new CancellationTokenSource();
        UpdateButton.IsEnabled = false;
        try
        {
            if (_available is null)
            {
                UpdateStatus.Text = "Procurando atualizações…";
                var latest = await Updater.GetLatestAsync(_updateCts.Token);
                if (latest is not null && latest.Version > Updater.CurrentVersion) _available = latest;
                RefreshUpdateRow(_available is null ? $"Você já está com a versão mais recente. Verificado às {DateTime.Now:HH:mm}." : null);
                return;
            }

            if (_vm.IsBusy)
            {
                UpdateStatus.Text = "Espere a análise ou a recuperação terminar para atualizar.";
                return;
            }
            if (_vm.HasResultsOnScreen && !await ShowDialogAsync(new DialogRequest("Instalar a atualização?",
                    "O Reavo vai fechar para instalar a versão nova, e os arquivos encontrados nesta tela serão descartados.",
                    Tone.Warning, "Instalar", "Cancelar")))
                return;

            UpdateProgress.Value = 0;
            UpdateProgress.Visibility = Visibility.Visible;
            UpdateStatus.Text = $"Baixando a versão {_available.Version.ToString(3)}…";
            string installer = await Updater.DownloadAsync(_available,
                new Progress<double>(v => { UpdateProgress.Value = v; UpdateStatus.Text = $"Baixando a versão {_available.Version.ToString(3)}… {v:P0}"; }),
                _updateCts.Token);
            UpdateStatus.Text = "Abrindo o instalador…";
            try
            {
                Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                UpdateProgress.Visibility = Visibility.Collapsed;
                RefreshUpdateRow("A instalação foi cancelada. Clique de novo quando quiser instalar.");
                return;
            }
            _closeConfirmed = true;
            _previewCts?.Cancel();
            StopVideo();
            _vm.Shutdown();
            Close();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            UpdateProgress.Visibility = Visibility.Collapsed;
            RefreshUpdateRow("Não foi possível falar com o GitHub agora. Confira a internet e tente de novo.");
        }
        finally
        {
            _updateCts?.Dispose();
            _updateCts = null;
            UpdateButton.IsEnabled = true;
        }
    }
    // ------------------------------------------------------------------
    // Pré-visualização: lê o arquivo do disco de origem para a memória e decodifica.
    // Nada é gravado e nenhum arquivo fica aberto/travado.
    // ------------------------------------------------------------------

    private async void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _previewCts?.Cancel();
        PreviewImage.Source = null;
        StopVideo();
        PreviewText.Text = "";
        PreviewGlyph.Visibility = Visibility.Visible;

        if (_vm.SelectedItem is not { } item || _vm.Session is not { } session) return;
        if (item.CanPreviewVideo && AppSettings.Current.VideoPreview)
        {
            await PreviewVideoAsync(item, session);
            return;
        }
        if (!item.CanPreview) return;

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        try
        {
            await Task.Delay(120, cts.Token); // evita ler a cada seta pressionada
            byte[] data = await session.LoadForPreviewAsync(item.CreateJob(Path.GetTempPath()), cts.Token);
            BitmapSource? image = await Task.Run(() => Decode(data), cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_vm.SelectedItem, item)) return;
            if (image is null)
            {
                PreviewText.Text = "Não foi possível montar a imagem: o conteúdo pode estar corrompido ou sobrescrito.";
                PreviewGlyph.Visibility = Visibility.Collapsed;
                return;
            }
            PreviewImage.Source = image;
            PreviewGlyph.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (ReferenceEquals(_vm.SelectedItem, item))
            {
                PreviewText.Text = $"Sem pré-visualização: {ex.Message}";
                PreviewGlyph.Visibility = Visibility.Collapsed;
            }
        }
    }

    // ------------------------------------------------------------------
    // Prévia de vídeo curto: o conteúdo é montado na memória e gravado numa cópia temporária
    // (MediaElement só toca arquivos). A cópia só é feita se a pasta temporária estiver em OUTRA
    // partição que não a de origem, para nunca sobrescrever dados apagados. Sai muda e em loop.
    // ------------------------------------------------------------------

    private static readonly string PreviewFolder = Path.Combine(Path.GetTempPath(), "RecuperadorDisco_previa");
    private string? _videoFile;

    private async Task PreviewVideoAsync(ResultItem item, VolumeSession session)
    {
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        try
        {
            await Task.Delay(250, cts.Token);
            DestinationRisk risk = await Task.Run(() => DiskSafetyInspector.Evaluate(session.Letter, Path.GetTempPath()).Risk, cts.Token);
            if (risk is not (DestinationRisk.SameDisk or DestinationRisk.DifferentDisk))
            {
                ShowPreviewText("Prévia de vídeo desligada: a pasta temporária fica na própria unidade de origem.");
                return;
            }
            PreviewText.Text = "Carregando prévia…";
            byte[] data = await session.LoadForPreviewAsync(item.CreateJob(Path.GetTempPath()), cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_vm.SelectedItem, item)) return;
            string file = await Task.Run(() =>
            {
                Directory.CreateDirectory(PreviewFolder);
                string f = Path.Combine(PreviewFolder, Guid.NewGuid().ToString("N") + item.Extension.ToLowerInvariant());
                File.WriteAllBytes(f, data);
                return f;
            }, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_vm.SelectedItem, item)) { TryDelete(file); return; }
            _videoFile = file;
            PreviewText.Text = "";
            PreviewGlyph.Visibility = Visibility.Collapsed;
            PreviewVideo.Visibility = Visibility.Visible;
            PreviewVideo.Source = new Uri(file);
            PreviewVideo.Play();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or VolumeAccessException)
        {
            if (ReferenceEquals(_vm.SelectedItem, item)) ShowPreviewText($"Sem prévia: {ErrorText.Describe(ex)}");
        }
    }

    private void ShowPreviewText(string text)
    {
        PreviewText.Text = text;
        PreviewGlyph.Visibility = Visibility.Collapsed;
    }

    private void PreviewVideo_MediaEnded(object sender, RoutedEventArgs e)
    {
        PreviewVideo.Position = TimeSpan.Zero;
        PreviewVideo.Play();
    }

    private void PreviewVideo_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        StopVideo();
        ShowPreviewText("Não foi possível tocar este vídeo: o formato não é suportado pelo Windows ou o conteúdo está danificado.");
    }

    private void StopVideo()
    {
        if (PreviewVideo.Source is not null)
        {
            PreviewVideo.Stop();
            PreviewVideo.Close();
            PreviewVideo.Source = null;
        }
        PreviewVideo.Visibility = Visibility.Collapsed;
        if (_videoFile is { } old)
        {
            _videoFile = null;
            // O player solta o arquivo logo depois de fechar: apaga em segundo plano.
            _ = Task.Run(async () => { await Task.Delay(500); TryDelete(old); });
        }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Remove cópias de prévia que sobraram (fechamento abrupto da vez anterior).</summary>
    internal static void CleanPreviewFolder()
    {
        try { if (Directory.Exists(PreviewFolder)) Directory.Delete(PreviewFolder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static BitmapSource? Decode(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 640;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or InvalidOperationException
                                       or System.Runtime.InteropServices.COMException or FileFormatException or OverflowException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // Diálogo de confirmação no próprio tema
    // ------------------------------------------------------------------

    private Task<bool> ShowDialogAsync(DialogRequest r)
    {
        _dialog?.TrySetResult(false);
        _dialog = new TaskCompletionSource<bool>();
        _requiredPhrase = r.RequiredPhrase;

        DialogTitle.Text = r.Title;
        DialogMessage.Text = r.Message;
        DialogGlyph.Text = r.Tone switch { Tone.Danger => "\uEA39", Tone.Warning => "\uE7BA", _ => "\uE946" };
        DialogGlyph.Foreground = (Brush)new ToneToBrushConverter().Convert(r.Tone, typeof(Brush), null!, CultureInfo.CurrentCulture);
        DialogConfirm.Content = r.ConfirmText;
        DialogCancel.Content = r.CancelText ?? "";
        DialogCancel.Visibility = r.CancelText is null ? Visibility.Collapsed : Visibility.Visible;
        ((System.Windows.Controls.Primitives.UniformGrid)DialogConfirm.Parent).Columns = r.CancelText is null ? 1 : 2;
        PhrasePanel.Visibility = r.RequiredPhrase is null ? Visibility.Collapsed : Visibility.Visible;
        PhraseLabel.Text = $"Digite exatamente: {r.RequiredPhrase}";
        PhraseBox.Text = "";
        DialogConfirm.IsEnabled = r.RequiredPhrase is null;

        DialogLayer.Opacity = 0;
        DialogLayer.Visibility = Visibility.Visible;
        var time = new Duration(TimeSpan.FromMilliseconds(160));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        DialogLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time));
        DialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.05, 1, time) { EasingFunction = ease });
        DialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.05, 1, time) { EasingFunction = ease });
        if (r.RequiredPhrase is not null) PhraseBox.Focus();
        else DialogCancel.Focus();
        return _dialog.Task;
    }

    private void CloseDialog(bool result)
    {
        var fade = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(100)));
        fade.Completed += (_, _) => DialogLayer.Visibility = Visibility.Collapsed;
        DialogLayer.BeginAnimation(OpacityProperty, fade);
        _dialog?.TrySetResult(result);
        _dialog = null;
    }

    private void PhraseBox_TextChanged(object sender, TextChangedEventArgs e) =>
        DialogConfirm.IsEnabled = _requiredPhrase is null || PhraseBox.Text.Trim() == _requiredPhrase;

    private void DialogConfirm_Click(object sender, RoutedEventArgs e) => CloseDialog(true);
    private void DialogCancel_Click(object sender, RoutedEventArgs e) => CloseDialog(false);
}

/// <summary>Visível quando o valor não é nulo nem texto vazio (ou o inverso).</summary>
public sealed class NullToVisibility : IValueConverter
{
    public static readonly NullToVisibility Instance = new();
    public static readonly NullToVisibility InvertedInstance = new() { Invert = true };
    public bool Invert { get; init; }

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        bool has = value is not null && !(value is string s && s.Length == 0);
        return has ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visível quando a contagem é zero (mensagem de lista vazia).</summary>
public sealed class ZeroToVisibility : IValueConverter
{
    public static readonly ZeroToVisibility Instance = new();
    public static readonly ZeroToVisibility NonZero = new() { Invert = true };
    public bool Invert { get; init; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        (value is int n && n == 0) ^ Invert ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
