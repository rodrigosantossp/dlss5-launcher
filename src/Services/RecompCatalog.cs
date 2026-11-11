using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace RenoDXLauncher.Services;

/// <summary>
/// O catalogo de PC da RecompStore (recomplauncher.com): os ports e recompilacoes, com o nome do
/// port, o jogo original, a capa e o executavel de iniciar.
///
/// POR QUE: um port nao e um jogo de loja. Nao tem appid, e o nome dele ("Hookshot") nao diz o
/// jogo; a busca por nome na Steam achava outro jogo com o mesmo nome e trazia a capa dele. O
/// catalogo e o indice que existe para esses jogos, publico e sem chave, e e dele que o launcher
/// tira nome e capa — sem depender de quem instalou o port.
///
/// Sao ~4 MB, entao fica num cache de um dia; sem rede, vale o cache que houver, de qualquer idade.
/// </summary>
public static class RecompCatalog
{
    public const string Url = "https://recomplauncher.com/pc-catalog.json";

    private static readonly TimeSpan Validade = TimeSpan.FromDays(1);
    private static string CachePath => Path.Combine(AppPaths.CacheDir, "recomp-pc-catalog.json");

    public sealed record Port(string Id, string Nome, string? Jogo, string? Capa, string? Inicio)
    {
        /// <summary>"Nome do port (jogo original)": o nome do port sozinho nao diz o jogo, e o do
        /// jogo sozinho esconde que e um port.</summary>
        public string NomeCompleto => !string.IsNullOrWhiteSpace(Jogo) && !Nome.Contains(Jogo, StringComparison.OrdinalIgnoreCase)
            ? $"{Nome} ({Jogo})"
            : Nome;
    }

    private static readonly object Trava = new();
    private static Dictionary<string, Port>? _porId;
    private static Dictionary<string, Port>? _porExe;

    /// <summary>
    /// Nomes de executavel que nao dizem port nenhum: varios ports iniciam por eles, e qualquer
    /// jogo de PC tambem. Reconhecer por eles daria o nome de um port a qualquer pasta.
    /// </summary>
    private static readonly HashSet<string> ExesGenericos = new(StringComparer.OrdinalIgnoreCase)
    {
        "launcher.exe", "main.exe", "play.exe", "game.exe", "start.exe", "run.exe", "setup.exe",
        "app.exe", "client.exe", "bin.exe", "default.exe",
    };

    /// <summary>Atualiza o cache se ele passou de um dia. Nunca lanca: sem rede, fica o que havia.</summary>
    public static async Task AtualizarAsync(CancellationToken ct = default)
    {
        try
        {
            if (File.Exists(CachePath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(CachePath) < Validade) return;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RenoDXLauncher/1.0");
            var json = await http.GetStringAsync(Url, ct);
            // So grava o que se le: um HTML de erro no lugar do JSON nao pode virar o cache.
            using (var doc = JsonDocument.Parse(json))
                if (!doc.RootElement.TryGetProperty("apps", out var apps) || apps.ValueKind != JsonValueKind.Array)
                    return;
            Directory.CreateDirectory(AppPaths.CacheDir);
            var temp = CachePath + ".tmp";
            await File.WriteAllTextAsync(temp, json, ct);
            File.Move(temp, CachePath, overwrite: true);
            lock (Trava) { _porId = null; _porExe = null; }
        }
        catch (Exception ex) { Log.Warn($"catalogo de recomps: {ex.Message}"); }
    }

    /// <summary>O port pelo id do catalogo ("hookshot", "unleashedrecomp"), ou null.</summary>
    public static Port? PorId(string id)
    {
        Carregar();
        return _porId!.GetValueOrDefault(id);
    }

    /// <summary>O port que inicia por este executavel, ou null (nome generico, ou de port nenhum).</summary>
    public static Port? PorExe(string exe)
    {
        var nome = Path.GetFileName(exe);
        if (ExesGenericos.Contains(nome)) return null;
        Carregar();
        return _porExe!.GetValueOrDefault(nome);
    }

    private static void Carregar()
    {
        if (_porId is not null) return;
        lock (Trava)
        {
            if (_porId is not null) return;
            var porId = new Dictionary<string, Port>(StringComparer.OrdinalIgnoreCase);
            var porExe = new Dictionary<string, Port>(StringComparer.OrdinalIgnoreCase);
            var exeAmbiguo = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(CachePath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(CachePath));
                    foreach (var a in doc.RootElement.GetProperty("apps").EnumerateArray())
                    {
                        string? Texto(JsonElement e, string k) =>
                            e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                        var id = Texto(a, "id");
                        var nome = Texto(a, "name");
                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(nome)) continue;
                        // So https: a capa e baixada sem perguntar, e um catalogo de terceiro nao
                        // escolhe o protocolo.
                        var capa = Texto(a, "cover");
                        if (capa is not null && !capa.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) capa = null;
                        var inicio = a.TryGetProperty("boot", out var boot) && boot.ValueKind == JsonValueKind.Object
                            ? Texto(boot, "start") : null;
                        var port = new Port(id, nome, Texto(a, "game"), capa, inicio);
                        porId[id] = port;

                        if (inicio is null || !inicio.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                        var exe = Path.GetFileName(inicio);
                        if (porExe.TryGetValue(exe, out var outro))
                        {
                            // Dois ports do MESMO jogo pelo mesmo exe (forks) ainda dizem o jogo;
                            // de jogos diferentes, o exe nao diz nada.
                            if (!string.Equals(outro.Jogo, port.Jogo, StringComparison.OrdinalIgnoreCase)) exeAmbiguo.Add(exe);
                        }
                        else porExe[exe] = port;
                    }
                }
            }
            catch (Exception ex) { Log.Warn($"catalogo de recomps (cache): {ex.Message}"); }
            foreach (var e in exeAmbiguo) porExe.Remove(e);
            _porExe = porExe;
            _porId = porId;
        }
    }
}
