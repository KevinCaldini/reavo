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
        _vm.PropertyChanged += OnViewModelChanged;
        Loaded += async (_, _) => { CleanPreviewFolder(); await _vm.LoadDrivesAsync(); };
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

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (MenuItem item in ThemeMenu.Items.OfType<MenuItem>())
            item.IsChecked = item.Tag is string tag && tag == ThemeManager.Mode.ToString();
        ThemeMenu.PlacementTarget = ThemeButton;
        ThemeMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ThemeMenu.IsOpen = true;
    }

    /// <summary>Histórico de versões (a mais nova primeiro). Mantenha igual às notas das releases no GitHub.</summary>
    private const string WhatsNewText =
        "0.1.1\n" +
        "• Corrigido: o pendrive ficava \"em uso\" e não ejetava depois de usar o Reavo. Agora a unidade é liberada " +
        "dois segundos depois da última leitura, mesmo com o app aberto, e reaberta sozinha quando precisar.\n" +
        "• Se a unidade for trocada no meio do caminho, o Reavo avisa e pede uma nova análise.\n" +
        "• Ao fechar, o Reavo encerra por completo.\n\n" +
        "0.1.0\n" +
        "• Primeira versão: recuperação de arquivos apagados em FAT32 e NTFS, sempre só leitura na origem, " +
        "com verificação do disco de destino, varredura profunda e prévia de fotos e vídeos.";

    private void WhatsNew_Click(object sender, RoutedEventArgs e) =>
        _ = _vm.ShowDialog(new DialogRequest("Novidades do Reavo", WhatsNewText, Tone.Neutral, "Fechar", null));
    private void ThemeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse(tag, out ThemeMode mode))
            ThemeManager.SetMode(mode);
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
        if (item.CanPreviewVideo)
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
