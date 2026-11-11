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
///
/// Nome e capa de cada port vem do catalogo publico de recomps (<see cref="RecompCatalog"/>), e nao
/// do Tungsten: o mesmo port instalado por outro caminho tem de sair igual.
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
                var port = RecompCatalog.PorId(chave);
                games.Add(new GameInfo
                {
                    Name = port?.NomeCompleto ?? NomesConhecidos.GetValueOrDefault(chave) ?? chave,
                    InstallDir = Path.GetDirectoryName(exe)!,
                    Store = GameStore.Recomp,
                    AppId = chave,
                    ExeHint = exe,
                    ModSlug = ModsDosPorts.GetValueOrDefault(chave),
                    CoverUrl = port?.Capa,
                });
            }
            catch (Exception ex) { Log.Warn($"recomp {arquivo}: {ex.Message}"); }
        }
        return games;
    }

    /// <summary>
    /// O mod RenoDX de cada port: id do port no catalogo de recomps -> slug do mod no games-index.
    ///
    /// Os nomes nunca batem: o mod do Hookshot se chama "The Legend of Zelda: Ocarina of Time for
    /// Switch 2", e o port, "Hookshot". So entra aqui um mod feito PARA o port: o shader que ele
    /// troca e o do port, nao o do jogo original.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ModsDosPorts =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hookshot"] = "zelda-oot-oz",
            ["sacredforest"] = "zelda-oot-oz",   // launcher do Hookshot: o mesmo renderizador
            ["unleashedrecomp"] = "sonicunleashedrecomp",
        };

    /// <summary>O nome quando o catalogo de recomps ainda nao esta no disco (primeira abertura sem rede).</summary>
    private static readonly Dictionary<string, string> NomesConhecidos = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hookshot"] = "Hookshot (The Legend of Zelda: Ocarina of Time)",
        ["unleashedrecomp"] = "Unleashed Recompiled (Sonic Unleashed)",
    };

    /// <summary>
    /// Ports reconhecidos pelos arquivos que so eles tem, alem do exe de iniciar do catalogo.
    ///
    /// O Hookshot monta o jogo numa pasta propria, e quem quer uma segunda copia (um build com outro
    /// patch, outra configuracao) a copia ou monta em outro lugar. O exe que ele roda e o hookshot.exe
    /// da pasta montada, e nao o HookshotBuilder.exe que o catalogo diz para iniciar.
    /// </summary>
    private static readonly (string Id, string[] Arquivos)[] Assinaturas =
    {
        ("hookshot", new[] { "hookshot.exe", "hookshot_vk.dll" }),
    };

    /// <summary>
    /// Troca, nos achados da varredura de disco, as pastas que sao um port conhecido pelo port:
    /// nome, mod e capa certos, venha ele de onde vier (Tungsten, RecompLauncher, copia a mao).
    ///
    /// Sem isto, uma copia do Hookshot entrava como uma pasta qualquer chamada "Hookshot" (o
    /// ProductName do exe), sem mod, e com a capa de outro jogo da Steam com esse nome.
    /// </summary>
    public static List<GameInfo> ReconhecerPorts(IEnumerable<GameInfo> achados)
    {
        var saida = new List<GameInfo>();
        foreach (var g in achados)
        {
            if (g.Store is not (GameStore.Folder or GameStore.Manual) || g.EhSobra) { saida.Add(g); continue; }
            var achado = Reconhecer(g.InstallDir);
            if (achado is null) { saida.Add(g); continue; }
            var (id, pasta, exe) = achado.Value;
            var port = RecompCatalog.PorId(id);
            var nome = port?.NomeCompleto ?? NomesConhecidos.GetValueOrDefault(id) ?? id;
            // A pasta do port diz qual copia e qual: duas linhas "Hookshot (...)" iguais na grade nao.
            var raiz = Path.GetFileName(pasta).Equals("bin", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(pasta)! : pasta;
            var etiqueta = Path.GetFileName(raiz);
            saida.Add(new GameInfo
            {
                Name = etiqueta.Equals(port?.Nome ?? id, StringComparison.OrdinalIgnoreCase) ? nome : $"{nome} · {etiqueta}",
                InstallDir = pasta,
                Store = GameStore.Recomp,
                AppId = id,
                ExeHint = exe,
                ModSlug = ModsDosPorts.GetValueOrDefault(id),
                CoverUrl = port?.Capa,
            });
        }
        return saida;
    }

    /// <summary>A pasta (ou a `bin` dentro dela) e de um port conhecido? Pelos arquivos dele, ou
    /// pelo exe de iniciar que o catalogo de recomps da.</summary>
    private static (string Id, string Pasta, string Exe)? Reconhecer(string dir)
    {
        foreach (var pasta in new[] { dir, Path.Combine(dir, "bin") })
        {
            if (!Directory.Exists(pasta)) continue;
            foreach (var (id, arquivos) in Assinaturas)
                if (arquivos.All(a => File.Exists(Path.Combine(pasta, a))))
                    return (id, pasta, Path.Combine(pasta, arquivos[0]));
            foreach (var exe in SafeFiles(pasta, "*.exe"))
                if (RecompCatalog.PorExe(exe) is { } port)
                    return (port.Id, pasta, exe);
        }
        return null;
    }

    private static IEnumerable<string> SafeFiles(string dir, string padrao)
    {
        try { return Directory.GetFiles(dir, padrao); }
        catch { return Array.Empty<string>(); }
    }
}
