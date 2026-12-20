using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace RecuperadorDisco.Gui;

/// <summary>Aplicação WPF criada em código (o ponto de entrada fica em <see cref="EntryPoint"/>).</summary>
public sealed class App : Application
{
    public App()
    {
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/RecuperadorDisco;component/Gui/Styles.xaml", UriKind.Absolute)
        });
        ThemeManager.Initialize();

        DispatcherUnhandledException += (_, e) =>
        {
            MessageBox.Show($"Ocorreu um erro inesperado: {e.Exception.Message}", "Reavo",
                MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
    }
}

/// <summary>Propriedades anexadas simples usadas nos estilos.</summary>
public static class Ui
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(""));

    public static string GetPlaceholder(DependencyObject o) => (string)o.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject o, string value) => o.SetValue(PlaceholderProperty, value);
}

/// <summary>
/// Rolagem suave e amortecida: a roda do mouse define um alvo e o deslocamento desliza até ele, com
/// amortecimento por tempo (igual em 60 ou 144 Hz). Funciona em qualquer ScrollViewer sem precisar clicar
/// antes e mantém a virtualização das listas (só muda o deslocamento; os itens continuam reciclados).
/// A animação para sozinha quando o usuário pega a barra (clique/arraste), usa o teclado, quando o alvo
/// deixa de existir (lista encolheu) ou quando o deslocamento não avança mais.
/// </summary>
public static class SmoothScroll
{
    /// <summary>Quanto cada "dente" da roda (120) anda, em pixels.</summary>
    private const double PixelsPerNotch = 96;

    /// <summary>Constante de amortecimento (1/s): ~150 ms para chegar perto do alvo.</summary>
    private const double Damping = 20;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false, OnChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(State), typeof(SmoothScroll));

    public static bool GetIsEnabled(DependencyObject o) => (bool)o.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject o, bool value) => o.SetValue(IsEnabledProperty, value);

    private sealed class State
    {
        public double Target;
        public bool Running;
        public TimeSpan LastFrame;
        public double LastOffset;
        public int StalledFrames;
        public EventHandler? Tick;
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;
        if ((bool)e.NewValue)
        {
            sv.PreviewMouseWheel += OnWheel;
            sv.PreviewMouseLeftButtonDown += OnUserTakesOver;
            sv.PreviewKeyDown += OnUserTakesOver;
            sv.Unloaded += OnUnloaded;
        }
        else
        {
            sv.PreviewMouseWheel -= OnWheel;
            sv.PreviewMouseLeftButtonDown -= OnUserTakesOver;
            sv.PreviewKeyDown -= OnUserTakesOver;
            sv.Unloaded -= OnUnloaded;
            Stop(sv);
        }
    }

    // Clique na barra (polegar ou trilho) ou teclado: o usuário assume, a animação não pode puxar de volta.
    private static void OnUserTakesOver(object sender, EventArgs e) => Stop((ScrollViewer)sender);
    private static void OnUnloaded(object sender, RoutedEventArgs e) => Stop((ScrollViewer)sender);

    private static void Stop(ScrollViewer sv)
    {
        if (sv.GetValue(StateProperty) is not State { Running: true } state) return;
        CompositionTarget.Rendering -= state.Tick;
        state.Running = false;
    }

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        if (sv.ScrollableHeight <= 0 || Keyboard.Modifiers != ModifierKeys.None) return;

        // Rolagem item a item (sem ScrollUnit=Pixel) não dá para animar: deixa o WPF tratar.
        if (sv.CanContentScroll && sv.TemplatedParent is ItemsControl ic && VirtualizingPanel.GetScrollUnit(ic) != ScrollUnit.Pixel)
            return;

        if (sv.GetValue(StateProperty) is not State state)
        {
            state = new State();
            sv.SetValue(StateProperty, state);
        }
        if (!state.Running) state.Target = sv.VerticalOffset;

        state.Target = Math.Clamp(state.Target - e.Delta / 120.0 * PixelsPerNotch, 0, sv.ScrollableHeight);
        e.Handled = true;
        if (state.Running) return;

        state.Running = true;
        state.LastFrame = TimeSpan.Zero;
        state.LastOffset = double.NaN;
        state.StalledFrames = 0;
        state.Tick = (_, args) => Step(sv, state, ((RenderingEventArgs)args).RenderingTime);
        CompositionTarget.Rendering += state.Tick;
    }

    private static void Step(ScrollViewer sv, State state, TimeSpan now)
    {
        if (!sv.IsLoaded) { Stop(sv); return; }
        if (now == state.LastFrame) return; // o WPF pode chamar Rendering duas vezes no mesmo quadro
        double dt = state.LastFrame == TimeSpan.Zero ? 1.0 / 60 : Math.Min((now - state.LastFrame).TotalSeconds, 0.1);
        state.LastFrame = now;

        // A lista virtualizada recalcula a altura total ao rolar: o alvo é sempre limitado ao que existe agora.
        state.Target = Math.Clamp(state.Target, 0, sv.ScrollableHeight);
        double current = sv.VerticalOffset;
        double diff = state.Target - current;
        if (Math.Abs(diff) < 0.5)
        {
            sv.ScrollToVerticalOffset(state.Target);
            Stop(sv);
            return;
        }

        // Se o deslocamento não sai do lugar por alguns quadros, desiste em vez de ficar "segurando" a lista.
        if (!double.IsNaN(state.LastOffset) && Math.Abs(current - state.LastOffset) < 0.01)
        {
            if (++state.StalledFrames > 6) { Stop(sv); return; }
        }
        else
        {
            state.StalledFrames = 0;
        }
        state.LastOffset = current;

        double alpha = 1 - Math.Exp(-Damping * dt);
        sv.ScrollToVerticalOffset(current + diff * alpha);
    }
}

/// <summary>Navegação com deslizamento: avançar empurra a tela para a esquerda; voltar, para a direita.</summary>
public static class PageTransition
{
    private static readonly Duration Time = new(TimeSpan.FromMilliseconds(220));

    public static void Show(FrameworkElement? from, FrameworkElement to, bool forward)
    {
        if (ReferenceEquals(from, to)) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        double offset = forward ? 48 : -48;

        if (from is not null)
        {
            var outMove = new TranslateTransform();
            from.RenderTransform = outMove;
            var fade = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(120)));
            fade.Completed += (_, _) =>
            {
                from.Visibility = Visibility.Collapsed;
                from.BeginAnimation(UIElement.OpacityProperty, null);
                from.Opacity = 1;
            };
            outMove.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, -offset, Time) { EasingFunction = ease });
            from.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        var inMove = new TranslateTransform(offset, 0);
        to.RenderTransform = inMove;
        to.Opacity = 0;
        to.Visibility = Visibility.Visible;
        inMove.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(offset, 0, Time) { EasingFunction = ease });
        to.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Time));
    }
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool v = value is bool b && b;
        if (Invert) v = !v;
        return v ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Converte o "tom" de um item (sucesso, aviso, erro...) no pincel do tema.</summary>
public sealed class ToneToBrushConverter : IValueConverter
{
    public bool Background { get; set; }

    /// <summary>Selo da lista: fundo pastel translúcido (com Background) ou o texto suave que combina.</summary>
    public bool Tint { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        Tone tone = value as Tone? ?? Tone.Neutral;
        if (Tint)
        {
            string name = tone switch { Tone.Success => "Success", Tone.Warning => "Warning", Tone.Danger => "Danger", Tone.Accent => "Accent", _ => "Neutral" };
            string tintKey = Background ? "Brush.Tint." + name : (name == "Neutral" ? "Brush.TextSecondary" : "Brush.TintText." + name);
            return Application.Current.TryFindResource(tintKey) ?? Brushes.Gray;
        }
        string key = tone switch
        {
            Tone.Success => Background ? "Brush.SuccessBg" : "Brush.Success",
            Tone.Warning => Background ? "Brush.WarningBg" : "Brush.Warning",
            Tone.Danger => Background ? "Brush.DangerBg" : "Brush.Danger",
            Tone.Accent => Background ? "Brush.AccentSubtle" : "Brush.Accent",
            Tone.Muted => Background ? "Brush.InfoBg" : "Brush.TextTertiary",
            _ => Background ? "Brush.InfoBg" : "Brush.TextSecondary"
        };
        return Application.Current.TryFindResource(key) ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public enum Tone
{
    Neutral,
    Success,
    Warning,
    Danger,
    Accent,
    Muted
}
