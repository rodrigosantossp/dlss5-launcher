using System.IO;
using System.Text.Json;
using RenoDXLauncher.Models;

namespace RenoDXLauncher.Services;

/// <summary>
/// Jogos que o Tungsten (antes Vitrine) instalou, e recomps.
///
/// POR QUE UM SCANNER PROPRIO: tudo o que o Tungsten baixa fica dentro do perfil do usuario
/// (`%LOCALAPPDATA%\Vitrine\Jogos` por padrao, e o Hookshot em `%USERPROFILE%\Games\Hookshot`), e a
/// varredura de disco pula `C:\Users` de proposito, porque ali dentro so ha lixo para ela. Sem este
/// scanner, um jogo baixado pelo Tungsten nunca aparecia aqui.
///
/// O que ele le, sem abrir o Tungsten:
/// - `baixar.txt` (linha `pasta=`), a pasta de downloads escolhida; sem ela, a padrao;
/// - `recomp\estado\*.json`, um por port instalado, com o executavel de jogar (`jogar`);
/// - `recomp\recomplauncher.json`, o catalogo de ports, so para dar o nome do port.
/// </summary>
public static class TungstenScanner
{
    /// <summary>A pasta de dados do Tungsten. O nome ficou "Vitrine" por compatibilidade.</summary>
    public static string Raiz { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vitrine");

    /// <summary>Onde o Tungsten grava os jogos: a pasta escolhida em baixar.txt, ou a padrao.</summary>
    public static string PastaDeDownloads()
    {
        foreach (var arquivo in new[] { Path.Combine(Raiz, "baixar.txt"), Path.Combine(Raiz, "fontes", "baixar.txt") })
        {
            try
            {
                if (!File.Exists(arquivo)) continue;
                foreach (var linha in File.ReadLines(arquivo))
                {
                    var t = linha.Trim();
                    if (!t.StartsWith("pasta=", StringComparison.OrdinalIgnoreCase)) continue;
                    var pasta = t["pasta=".Length..].Trim();
                    if (pasta.Length > 0 && Directory.Exists(pasta)) return pasta;
                }
            }
            catch (Exception ex) { Log.Warn($"tungsten {arquivo}: {ex.Message}"); }
        }
        return Path.Combine(Raiz, "Jogos");
    }

    /// <summary>
    /// Os jogos da pasta de downloads do Tungsten: cada subpasta com um executavel de jogo.
    /// "Recomp" fica de fora: e a pasta dos ports, lida por <see cref="ScanRecomps"/>.
    /// </summary>
    public static List<GameInfo> ScanJogos(IReadOnlyList<CatalogEntry>? catalog)
    {
        var games = new List<GameInfo>();
        var pasta = PastaDeDownloads();
        if (!Directory.Exists(pasta)) return games;
        string[] filhos;
        try { filhos = Directory.GetDirectories(pasta); }
        catch (Exception ex) { Log.Warn($"tungsten {pasta}: {ex.Message}"); return games; }
        foreach (var dir in filhos)
        {
            try
            {
                var nome = Path.GetFileName(dir);
                if (nome.Equals("Recomp", StringComparison.OrdinalIgnoreCase) || nome.StartsWith('.')) continue;
                if (!StoreScanners.TemExeDeJogo(dir)) continue;
                var resolvido = FolderGameResolver.Resolve(dir, catalog ?? Array.Empty<CatalogEntry>());
                games.Add(new GameInfo { Name = resolvido.Name, InstallDir = dir, Store = GameStore.Tungsten });
            }
            catch (Exception ex) { Log.Warn($"tungsten {dir}: {ex.Message}"); }
        }
        return games;
    }

    /// <summary>
    /// Os ports e recompilacoes que o Tungsten instalou (aba Recomp). Cada um tem um estado com o
    /// executavel de jogar; a pasta do jogo e a do executavel, que e onde DLSS e ReShade vao.
    /// </summary>
    public static List<GameInfo> ScanRecomps()
    {
        var games = new List<GameInfo>();
        var estados = Path.Combine(Raiz, "recomp", "estado");
        if (!Directory.Exists(estados)) return games;
        var nomes = NomesDosPorts();
        foreach (var arquivo in SafeFiles(estados, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(arquivo));
                if (!doc.RootElement.TryGetProperty("jogar", out var jogar) || jogar.ValueKind != JsonValueKind.Array) continue;
                // `jogar` e uma lista de caminhos (o formato atual) ou de pares [nome, caminho] (o antigo).
                string? exe = null;
                foreach (var item in jogar.EnumerateArray())
                {
                    exe = item.ValueKind switch
                    {
                        JsonValueKind.String => item.GetString(),
                        JsonValueKind.Array when item.GetArrayLength() >= 2 => item[1].GetString(),
                        _ => null,
                    };
                    if (exe != null && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe)) break;
                    exe = null;
                }
                if (exe is null) continue;
                var chave = Path.GetFileNameWithoutExtension(arquivo);
                var nome = nomes.TryGetValue(chave, out var n) ? n : chave;
                games.Add(new GameInfo
                {
                    Name = nome,
                    InstallDir = Path.GetDirectoryName(exe)!,
                    Store = GameStore.Recomp,
                    AppId = chave,
                    ExeHint = exe,
                });
            }
            catch (Exception ex) { Log.Warn($"recomp {arquivo}: {ex.Message}"); }
        }
        return games;
    }

    /// <summary>id do port -> "Nome do port (jogo original)", do catalogo guardado pelo Tungsten.</summary>
    private static Dictionary<string, string> NomesDosPorts()
    {
        var nomes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var arquivo = Path.Combine(Raiz, "recomp", "recomplauncher.json");
            if (!File.Exists(arquivo)) return nomes;
            using var doc = JsonDocument.Parse(File.ReadAllText(arquivo));
            if (!doc.RootElement.TryGetProperty("ports", out var ports) || ports.ValueKind != JsonValueKind.Array) return nomes;
            foreach (var p in ports.EnumerateArray())
            {
                var id = p.TryGetProperty("id", out var v) ? v.GetString() : null;
                var nome = p.TryGetProperty("nome", out var w) ? w.GetString() : null;
                var jogo = p.TryGetProperty("jogo", out var j) ? j.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(nome)) continue;
                // O nome do port sozinho ("Hookshot") nao diz o jogo; o do jogo sozinho esconde que e um port.
                nomes[id] = !string.IsNullOrWhiteSpace(jogo) && !nome.Contains(jogo, StringComparison.OrdinalIgnoreCase)
                    ? $"{nome} ({jogo})"
                    : nome;
            }
        }
        catch (Exception ex) { Log.Warn($"recomp catalogo: {ex.Message}"); }
        return nomes;
    }

    private static IEnumerable<string> SafeFiles(string dir, string padrao)
    {
        try { return Directory.GetFiles(dir, padrao); }
        catch { return Array.Empty<string>(); }
    }
}
