using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace RecuperadorDisco.Gui;

public enum ThemeMode
{
    Automatico,
    Claro,
    Escuro
}

/// <summary>
/// Tema claro/escuro (seguindo o Windows ou escolhido pelo usuário), cor de destaque do sistema e
/// fundo Mica. Tudo que depende do Windows 11 é tentado com fallback silencioso para cores sólidas.
/// </summary>
public static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int BackdropMica = 2;
    private const int CornerRound = 2;
    private const int BackdropNone = 1;
    private const int GwlStyle = -16;
    private const long WsSysMenu = 0x00080000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled(out bool enabled);

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RecuperadorDisco", "config.json");

    private static readonly List<Window> Windows = new();
    private static ResourceDictionary? _palette;

    public static ThemeMode Mode { get; private set; } = ThemeMode.Automatico;
    public static bool IsDark { get; private set; }

    public static event EventHandler? ThemeChanged;

    public static void Initialize()
    {
        Mode = LoadMode();
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
                Application.Current?.Dispatcher.BeginInvoke(Apply);
        };
        // Conectar/desconectar por área de trabalho remota ou ligar o alto contraste: reavalia o Mica.
        SystemEvents.SessionSwitch += (_, _) => Application.Current?.Dispatcher.BeginInvoke(Apply);
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast))
                Application.Current?.Dispatcher.BeginInvoke(Apply);
        };
        Apply();
    }

    public static void SetMode(ThemeMode mode)
    {
        Mode = mode;
        SaveMode(mode);
        Apply();
    }

    /// <summary>Registra a janela para receber Mica, modo escuro da barra de título e cantos arredondados.</summary>
    public static void Attach(Window window)
    {
        Windows.Add(window);
        window.SourceInitialized += (_, _) =>
        {
            HideSystemCaptionButtons(window);
            ApplyWindowEffects(window);
        };
        window.Closed += (_, _) => Windows.Remove(window);
    }

    private static void Apply()
    {
        IsDark = Mode switch
        {
            ThemeMode.Claro => false,
            ThemeMode.Escuro => true,
            _ => SystemUsesDarkTheme()
        };

        var palette = BuildPalette(IsDark, ReadAccentColor());
        var resources = Application.Current.Resources.MergedDictionaries;
        if (_palette is not null) resources.Remove(_palette);
        resources.Insert(0, palette);
        _palette = palette;

        foreach (Window w in Windows) ApplyWindowEffects(w);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    private static bool SystemUsesDarkTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Color? ReadAccentColor()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int abgr)
            {
                uint v = unchecked((uint)abgr);
                return Color.FromRgb((byte)(v & 0xFF), (byte)((v >> 8) & 0xFF), (byte)((v >> 16) & 0xFF));
            }
        }
        catch (Exception)
        {
            // Sem acesso ao registro: usa o azul padrão do Windows 11.
        }
        return null;
    }

    /// <summary>Escurece a cor de acento até o texto branco ter contraste confortável (≥ 4,5:1).</summary>
    private static Color EnsureWhiteContrast(Color c)
    {
        static double Lin(byte v) { double x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        for (int i = 0; i < 20; i++)
        {
            double l = 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
            if (1.05 / (l + 0.05) >= 4.5) break;
            c = Color.FromRgb((byte)(c.R * 0.88), (byte)(c.G * 0.88), (byte)(c.B * 0.88));
        }
        return c;
    }

    private static Color Lighten(Color c, double amount) => Color.FromRgb(
        (byte)(c.R + (255 - c.R) * amount), (byte)(c.G + (255 - c.G) * amount), (byte)(c.B + (255 - c.B) * amount));

    private static ResourceDictionary BuildPalette(bool dark, Color? systemAccent)
    {
        Color accent = systemAccent is { } a
            ? (dark ? Lighten(a, 0.45) : a)
            : (dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8));

        var d = new ResourceDictionary();
        void Set(string key, Color c) => d[key] = Frozen(new SolidColorBrush(c));
        void SetA(string key, byte alpha, byte r, byte g, byte b) => Set(key, Color.FromArgb(alpha, r, g, b));

        d["Color.Accent"] = accent;
        Set("Brush.Accent", accent);
        Set("Brush.AccentHover", dark ? Lighten(accent, 0.15) : Color.FromArgb(0xE6, accent.R, accent.G, accent.B));
        // Preenchimento de botões/caixas marcadas: sempre escuro o bastante para texto branco (também no tema escuro).
        Color fill = EnsureWhiteContrast(systemAccent ?? Color.FromRgb(0x00, 0x67, 0xC0));
        Set("Brush.AccentFill", fill);
        Set("Brush.AccentFillHover", Color.FromArgb(0xE6, fill.R, fill.G, fill.B));
        Set("Brush.OnAccent", Colors.White);
        SetA("Brush.AccentSubtle", (byte)(dark ? 0x33 : 0x22), accent.R, accent.G, accent.B);

        if (dark)
        {
            Set("Brush.Window", Color.FromRgb(0x20, 0x20, 0x20));
            SetA("Brush.Surface", 0x0D, 0xFF, 0xFF, 0xFF);
            SetA("Brush.SurfaceStrong", 0x15, 0xFF, 0xFF, 0xFF);
            SetA("Brush.Hover", 0x0F, 0xFF, 0xFF, 0xFF);
            SetA("Brush.Pressed", 0x0A, 0xFF, 0xFF, 0xFF);
            SetA("Brush.Border", 0x18, 0xFF, 0xFF, 0xFF);
            SetA("Brush.BorderStrong", 0x2E, 0xFF, 0xFF, 0xFF);
            Set("Brush.Text", Colors.White);
            SetA("Brush.TextSecondary", 0xC5, 0xFF, 0xFF, 0xFF);
            SetA("Brush.TextTertiary", 0x87, 0xFF, 0xFF, 0xFF);
            Set("Brush.Input", Color.FromRgb(0x2D, 0x2D, 0x2D));
            Set("Brush.Flyout", Color.FromRgb(0x2C, 0x2C, 0x2C));
            SetA("Brush.ScrollThumb", 0x70, 0xFF, 0xFF, 0xFF);
            SetA("Brush.Overlay", 0x99, 0x00, 0x00, 0x00);
            Set("Brush.Success", Color.FromRgb(0x6C, 0xCB, 0x5F));
            Set("Brush.Warning", Color.FromRgb(0xFC, 0xE1, 0x00));
            Set("Brush.Danger", Color.FromRgb(0xFF, 0x99, 0xA4));
            Set("Brush.SuccessBg", Color.FromRgb(0x39, 0x3D, 0x1B));
            Set("Brush.WarningBg", Color.FromRgb(0x43, 0x35, 0x19));
            Set("Brush.DangerBg", Color.FromRgb(0x44, 0x27, 0x26));
            Set("Brush.InfoBg", Color.FromRgb(0x2B, 0x2B, 0x2B));
            // Tons pastel de baixa opacidade para os selos da lista.
            SetA("Brush.Tint.Success", 0x24, 0x6C, 0xCB, 0x5F);
            SetA("Brush.Tint.Warning", 0x22, 0xFC, 0xE1, 0x00);
            SetA("Brush.Tint.Danger", 0x26, 0xFF, 0x99, 0xA4);
            SetA("Brush.Tint.Accent", 0x26, 0x60, 0xCD, 0xFF);
            SetA("Brush.Tint.Neutral", 0x14, 0xFF, 0xFF, 0xFF);
            Set("Brush.TintText.Success", Color.FromRgb(0x9F, 0xDE, 0x96));
            Set("Brush.TintText.Warning", Color.FromRgb(0xF2, 0xDC, 0x8A));
            Set("Brush.TintText.Danger", Color.FromRgb(0xFF, 0xB3, 0xBB));
            Set("Brush.TintText.Accent", Color.FromRgb(0x9C, 0xD8, 0xFF));
        }
        else
        {
            Set("Brush.Window", Color.FromRgb(0xF3, 0xF3, 0xF3));
            SetA("Brush.Surface", 0xB3, 0xFF, 0xFF, 0xFF);
            SetA("Brush.SurfaceStrong", 0xE6, 0xFF, 0xFF, 0xFF);
            SetA("Brush.Hover", 0x0A, 0x00, 0x00, 0x00);
            SetA("Brush.Pressed", 0x06, 0x00, 0x00, 0x00);
            SetA("Brush.Border", 0x14, 0x00, 0x00, 0x00);
            SetA("Brush.BorderStrong", 0x29, 0x00, 0x00, 0x00);
            SetA("Brush.Text", 0xE4, 0x00, 0x00, 0x00);
            SetA("Brush.TextSecondary", 0x9E, 0x00, 0x00, 0x00);
            SetA("Brush.TextTertiary", 0x72, 0x00, 0x00, 0x00);
            Set("Brush.Input", Color.FromRgb(0xFF, 0xFF, 0xFF));
            Set("Brush.Flyout", Color.FromRgb(0xF9, 0xF9, 0xF9));
            SetA("Brush.ScrollThumb", 0x72, 0x00, 0x00, 0x00);
            SetA("Brush.Overlay", 0x4D, 0x00, 0x00, 0x00);
            Set("Brush.Success", Color.FromRgb(0x0F, 0x7B, 0x0F));
            Set("Brush.Warning", Color.FromRgb(0x9D, 0x5D, 0x00));
            Set("Brush.Danger", Color.FromRgb(0xC4, 0x2B, 0x1C));
            Set("Brush.SuccessBg", Color.FromRgb(0xDF, 0xF6, 0xDD));
            Set("Brush.WarningBg", Color.FromRgb(0xFF, 0xF4, 0xCE));
            Set("Brush.DangerBg", Color.FromRgb(0xFD, 0xE7, 0xE9));
            Set("Brush.InfoBg", Color.FromRgb(0xF6, 0xF6, 0xF6));
            SetA("Brush.Tint.Success", 0x1F, 0x2E, 0xA0, 0x43);
            SetA("Brush.Tint.Warning", 0x29, 0xF2, 0xB7, 0x05);
            SetA("Brush.Tint.Danger", 0x1A, 0xD1, 0x34, 0x38);
            SetA("Brush.Tint.Accent", 0x1C, 0x00, 0x78, 0xD4);
            SetA("Brush.Tint.Neutral", 0x0D, 0x00, 0x00, 0x00);
            Set("Brush.TintText.Success", Color.FromRgb(0x10, 0x6B, 0x2A));
            Set("Brush.TintText.Warning", Color.FromRgb(0x7A, 0x52, 0x00));
            Set("Brush.TintText.Danger", Color.FromRgb(0xA4, 0x26, 0x2C));
            Set("Brush.TintText.Accent", Color.FromRgb(0x00, 0x5A, 0x9E));
        }
        return d;
    }

    private static SolidColorBrush Frozen(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    /// <summary>
    /// Barra de título escura/clara, cantos arredondados e Mica. Mica só entra no Windows 11 22H2+, fora de
    /// área de trabalho remota e de alto contraste; qualquer falha (ou mudança, como conectar por RDP) volta
    /// ao fundo sólido do tema, sem deixar a janela transparente.
    /// </summary>
    private static void ApplyWindowEffects(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        bool mica = false;
        if (hwnd != IntPtr.Zero)
        {
            try
            {
                int dark = IsDark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
                int corner = CornerRound;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));

                bool composition = DwmIsCompositionEnabled(out bool enabled) == 0 && enabled;
                bool allowed = composition && !SystemParameters.IsRemoteSession && !SystemParameters.HighContrast &&
                               Environment.OSVersion.Version.Build >= 22621;
                int backdrop = allowed ? BackdropMica : BackdropNone;
                int hr = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
                mica = allowed && hr == 0;
            }
            catch (Exception)
            {
                mica = false; // dwmapi ausente ou atributo não suportado
            }
        }

        if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: { } target })
        {
            if (mica)
            {
                target.BackgroundColor = Colors.Transparent;
                window.Background = Brushes.Transparent;
                return;
            }
            target.BackgroundColor = ((window.TryFindResource("Brush.Window") as SolidColorBrush)?.Color) ?? Colors.Black;
        }
        window.SetResourceReference(Control.BackgroundProperty, "Brush.Window");
    }

    /// <summary>
    /// Tira o menu de sistema do estilo da janela: sem ele o Windows não desenha os botões de título por baixo
    /// do conteúdo (eles apareciam sobrepostos aos nossos quando havia Mica e sumiam no fundo sólido).
    /// </summary>
    private static void HideSystemCaptionButtons(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            long style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
            SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(style & ~WsSysMenu));
        }
        catch (Exception)
        {
            // Sem efeito visual crítico: a janela continua funcionando com os botões próprios.
        }
    }

    private sealed record Settings(string Tema);

    private static ThemeMode LoadMode()
    {
        try
        {
            if (File.Exists(SettingsPath) &&
                JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) is { } s &&
                Enum.TryParse(s.Tema, out ThemeMode mode))
                return mode;
        }
        catch (Exception)
        {
            // Arquivo de configuração inválido: volta ao automático.
        }
        return ThemeMode.Automatico;
    }

    private static void SaveMode(ThemeMode mode)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(mode.ToString())));
        }
        catch (Exception)
        {
            // Sem permissão para salvar: o tema vale só nesta sessão.
        }
    }
}
