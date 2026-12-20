using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RecuperadorDisco.Gui;

/// <summary>Preferências do Reavo (o tema continua no config.json do ThemeManager).</summary>
public sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RecuperadorDisco", "preferencias.json");

    public bool CheckUpdatesOnStart { get; set; } = true;
    public bool KeepFolders { get; set; } = true;
    public int ConflictIndex { get; set; }
    public bool VideoPreview { get; set; } = true;

    public static AppSettings Current { get; } = Load();

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) is { } s)
            {
                s.ConflictIndex = Math.Clamp(s.ConflictIndex, 0, 1);
                return s;
            }
        }
        catch (Exception)
        {
            // Arquivo inválido: valores padrão.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // Sem permissão para salvar: vale só nesta sessão.
        }
    }
}

/// <summary>Nota de uma versão, para a lista de notas de atualização.</summary>
public sealed record VersionNote(string Version, string Date, IReadOnlyList<string> Items);

/// <summary>
/// Procura a versão mais nova nas releases do GitHub (KevinCaldini/reavo) e baixa o instalador.
/// Só leitura de dados públicos; nada do usuário é enviado.
/// </summary>
public static class Updater
{
    public const string Repo = "KevinCaldini/reavo";
    public const string RepoUrl = "https://github.com/" + Repo;

    public sealed record UpdateInfo(Version Version, string Tag, string InstallerUrl, string InstallerName, string PageUrl);

    public static Version CurrentVersion
    {
        get
        {
            Version v = typeof(Updater).Assembly.GetName().Version ?? new Version(0, 1, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentVersionText => CurrentVersion.ToString(3);

    private static HttpClient CreateClient(bool api = true)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Reavo/{CurrentVersionText}");
        if (api) http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>Última release publicada, ou null se não houver instalador nela.</summary>
    public static async Task<UpdateInfo?> GetLatestAsync(CancellationToken ct)
    {
        using HttpClient http = CreateClient();
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct));
        JsonElement root = doc.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out Version? version)) return null;
        string page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? RepoUrl : RepoUrl;

        foreach (JsonElement asset in root.GetProperty("assets").EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString() ?? "";
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                name.Contains("Setup", StringComparison.OrdinalIgnoreCase) &&
                url.StartsWith("https://github.com/" + Repo + "/", StringComparison.OrdinalIgnoreCase))
                return new UpdateInfo(version, tag, url, name, page);
        }
        return null;
    }

    /// <summary>Baixa o instalador para uma pasta temporária própria e devolve o caminho.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double> progress, CancellationToken ct)
    {
        string folder = Path.Combine(Path.GetTempPath(), "Reavo_atualizacao");
        Directory.CreateDirectory(folder);
        string target = Path.Combine(folder, Path.GetFileName(info.InstallerName));
        string partial = target + ".baixando";

        using HttpClient http = CreateClient(api: false);
        http.Timeout = TimeSpan.FromMinutes(10);
        using HttpResponseMessage response = await http.GetAsync(info.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;

        await using (Stream source = await response.Content.ReadAsStreamAsync(ct))
        await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total is > 0) progress.Report((double)done / total.Value);
            }
        }
        File.Move(partial, target, overwrite: true);
        return target;
    }
}

/// <summary>Histórico de versões, a mais nova primeiro. Mantenha igual às notas das releases no GitHub.</summary>
public static class ReleaseHistory
{
    public static IReadOnlyList<VersionNote> Notes { get; } = new[]
    {
        new VersionNote("0.1.2", "20/12/2026", new[]
        {
            "Nova tela de Configurações, com deslize como as outras telas.",
            "Procurar atualizações no GitHub e instalar a versão nova direto pelo Reavo.",
            "Opção de procurar atualizações ao abrir.",
            "Padrões da recuperação: recriar as pastas de origem e o que fazer quando o nome já existe.",
            "Opção para ligar ou desligar a prévia de vídeos curtos.",
        }),
        new VersionNote("0.1.1", "20/12/2026", new[]
        {
            "Corrigido: o pendrive ficava \"em uso\" e não ejetava depois de usar o Reavo. Agora a unidade é liberada dois segundos depois da última leitura, mesmo com o app aberto.",
            "Se a unidade for trocada no meio do caminho, o Reavo avisa e pede uma nova análise.",
            "Ao fechar, o Reavo encerra por completo.",
        }),
        new VersionNote("0.1.0", "20/12/2026", new[]
        {
            "Primeira versão: recuperação de arquivos apagados em FAT32 e NTFS, sempre só leitura na origem.",
            "Verificação do disco de destino, aviso de OneDrive, varredura profunda e prévia de fotos e vídeos.",
        }),
    };
}