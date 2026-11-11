using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using RenoDXLauncher.Localization;

namespace RenoDXLauncher.Services;

/// <summary>
/// "So ligar o DLSS 4.5": para o jogo que NAO tem DLSS, sem a cadeia do DLSS 5 nem mod de HDR.
///
/// O cartao so existe onde ha um caminho de verdade para o DLSS chegar ao jogo, e sao dois:
///
///   tem FSR 2/3 ou XeSS, sem DLSS -> OptiScaler: redireciona o upscaler do jogo para o DLSS,
///                                    com o runtime 310.9 da NVIDIA e os modelos de segunda
///                                    geracao (o "DLSS 4.5": presets M e L) forcados.
///   Hookshot sem a pasta `ngx`    -> o proprio projeto tem DLSS, mas so em builds feitas com o
///                                    SDK da NVIDIA. O jogo e compilado de novo, na mesma pasta,
///                                    pelas ferramentas que o Hookshot Builder ja deixou no PC.
///
/// Jogo sem upscaler nenhum fica de fora: nao ha motion vectors para entregar ao DLSS, e
/// fabrica-los e o trabalho do Feeder, que pertence a cadeia do DLSS 5.
///
/// O runtime e o SDK sao da NVIDIA, sob a licenca dela. Quem liga o cartao aceita essa licenca;
/// o texto do cartao diz isso antes do clique.
///
/// O RUNTIME E SEMPRE O MAIS NOVO, como no RHI (DlssStreamlineService.EnsureNewestDlssCachedAsync
/// e MainViewModel.RunDlssAutoUpdateAsync): a lista `dlss` do indice dele diz qual e a versao
/// mais nova, ela vai para a biblioteca, e o jogo onde ESTE cartao pos o runtime e levado para
/// ela sozinho quando sai uma versao nova. So o que nos pusemos e trocado: o runtime de um jogo
/// que ja tinha DLSS segue pelo caminho de sempre (DlssRuntimeService). Sem o indice, vale o
/// repositorio oficial da NVIDIA (github.com/NVIDIA/DLSS) no commit fixado. Em qualquer dos
/// dois, o que decide se o arquivo entra e a assinatura da NVIDIA.
/// </summary>
public static class Dlss45Service
{
    public enum Rota { Nenhuma, OptiScaler, Hookshot }

    /// <param name="Applied">Fomos nos que ligamos, e esta ligado agora.</param>
    /// <param name="Upscaler">OptiScaler: o upscaler do jogo que sera redirecionado ("FSR", "XeSS").</param>
    /// <param name="Dlaa">Hookshot: a escolha gravada e DLAA (resolucao nativa), e nao DLSS.</param>
    /// <param name="Pronto">Hookshot: a build ja tem DLSS; ligar e desligar e so o arquivo de opcoes.</param>
    public record Detection(Rota Rota, bool Applied, string Upscaler, string? Blocker, bool Dlaa = false,
        bool Pronto = false, string Raiz = "")
    {
        public bool Offerable => Rota != Rota.Nenhuma;
    }

    /// <summary>O SDK 310.9.16: o mesmo commit que o Hookshot fixa em scripts/ngx_sdk.py.</summary>
    public const string SdkCommit = "9981c6350dc58c0ce21f024fd65e31e851c31689";
    public const string LicenseUrl = "https://github.com/NVIDIA/DLSS/blob/" + SdkCommit + "/LICENSE.txt";
    private const string RuntimeUrl = "https://raw.githubusercontent.com/NVIDIA/DLSS/" + SdkCommit
                                      + "/lib/Windows_x86_64/rel/nvngx_dlss.dll";
    private const string RuntimeName = "nvngx_dlss.dll";
    /// <summary>A lista do Super Resolution no indice do RHI (dlss_manifest.json).</summary>
    public const string KindDlss = "dlss";
    /// <summary>Os modelos de segunda geracao chegaram no 310.5; abaixo disso nao ha preset M.</summary>
    private static readonly Version MinimoDlss45 = new(310, 5, 0, 0);

    private const string OursSuffix = ".renodx-ours";
    /// <summary>Marca, na pasta do jogo, de que foi este cartao que ligou o DLSS ali.</summary>
    public const string Marca = "renodx-dlss45" + OursSuffix;

    // Presets do NGX como o OptiScaler os numera: 11 = K, 12 = L, 13 = M.
    private const string PresetM = "13";
    private const string PresetL = "12";

    public static string LibraryDir { get; } = Path.Combine(AppPaths.DataDir, "dlss45");
    private static string LibraryRuntime => Path.Combine(LibraryDir, RuntimeName);

    // ---------- deteccao ----------

    /// <summary>O jogo traz um runtime de DLSS que nao foi posto por este launcher?</summary>
    public static bool JogoTemDlss(string installDir)
    {
        try
        {
            return DlssRuntimeService.DetectInGame(installDir).Any(r =>
                r.FileName.Equals(RuntimeName, StringComparison.OrdinalIgnoreCase)
                && !File.Exists(r.Path + OursSuffix)
                && !AddonService.IsLauncherOwnedDir(r.Path));
        }
        catch (Exception ex) { Log.Warn($"dlss45 probe {installDir}: {ex.Message}"); return false; }
    }

    /// <summary>
    /// A pasta do Hookshot a que esta pasta pertence: a que tem `hookshot_version.txt`, sendo
    /// ela mesma ou a de cima (o jogo fica em `bin`).
    /// </summary>
    public static string? RaizHookshot(string targetDir)
    {
        foreach (var d in new[] { targetDir, Path.GetDirectoryName(targetDir.TrimEnd('\\', '/')) })
        {
            if (string.IsNullOrEmpty(d)) continue;
            if (File.Exists(Path.Combine(d, "hookshot_version.txt"))
                && (File.Exists(Path.Combine(d, "bin", "hookshot.exe")) || File.Exists(Path.Combine(d, "hookshot_vk.dll"))))
                return d;
        }
        return null;
    }

    /// <summary>As ferramentas que construiram esta pasta (a linha `builder=` de hookshot_version.txt).</summary>
    private static string? FerramentasHookshot(string raiz)
    {
        try
        {
            var linha = File.ReadLines(Path.Combine(raiz, "hookshot_version.txt"))
                .FirstOrDefault(l => l.StartsWith("builder=", StringComparison.OrdinalIgnoreCase));
            var builder = linha?["builder=".Length..].Trim();
            if (string.IsNullOrEmpty(builder)) return null;
            var tools = Path.Combine(Path.GetDirectoryName(builder)!, "tools");
            return File.Exists(Path.Combine(tools, "nx2", "make_game.py"))
                   && File.Exists(Path.Combine(tools, "python", "python.exe"))
                   && File.Exists(Path.Combine(tools, "scripts", "ngx_sdk.py")) ? tools : null;
        }
        catch (Exception ex) { Log.Warn($"dlss45 hookshot tools {raiz}: {ex.Message}"); return null; }
    }

    private static string OpcoesHookshot(string raiz) => Path.Combine(raiz, "hookshot_options.ini");

    /// <summary>Um valor do arquivo de opcoes do Hookshot (linhas `chave=valor`, sem secoes).</summary>
    public static string? LerOpcao(string arquivo, string chave)
    {
        if (!File.Exists(arquivo)) return null;
        foreach (var l in File.ReadLines(arquivo))
        {
            var i = l.IndexOf('=');
            if (i > 0 && l[..i].Trim().Equals(chave, StringComparison.OrdinalIgnoreCase)) return l[(i + 1)..].Trim();
        }
        return null;
    }

    /// <summary>Grava valores no arquivo de opcoes, mantendo as outras linhas como estao.</summary>
    public static void GravarOpcoes(string arquivo, params (string Chave, string Valor)[] valores)
    {
        var linhas = File.Exists(arquivo) ? File.ReadAllLines(arquivo).ToList() : new List<string>();
        foreach (var (chave, valor) in valores)
        {
            var n = linhas.FindIndex(l =>
            {
                var i = l.IndexOf('=');
                return i > 0 && l[..i].Trim().Equals(chave, StringComparison.OrdinalIgnoreCase);
            });
            if (n >= 0) linhas[n] = $"{chave}={valor}"; else linhas.Add($"{chave}={valor}");
        }
        File.WriteAllLines(arquivo, linhas, new UTF8Encoding(false));
    }

    private static bool HookshotAberto(string raiz)
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("hookshot"))
            {
                using (p)
                {
                    string? caminho = null;
                    try { caminho = p.MainModule?.FileName; } catch { }
                    if (caminho is null || caminho.StartsWith(raiz, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
        }
        catch (Exception ex) { Log.Warn($"dlss45 hookshot running: {ex.Message}"); }
        return false;
    }

    /// <param name="temNvidia">Ha uma placa NVIDIA neste PC (sem ela nao existe NGX).</param>
    public static Detection Detect(string installDir, string targetDir, bool temNvidia)
    {
        var semPlaca = temNvidia ? null : L.T("Dlss45_Blocked_NoNvidia");

        if (RaizHookshot(targetDir) is { } raiz)
        {
            var runtime = Path.Combine(raiz, "ngx", RuntimeName);
            var marca = Path.Combine(raiz, "ngx", Marca);
            var temBuild = File.Exists(runtime);
            // Uma build que ja veio com DLSS (marcada no Hookshot Builder, ou uma copia de
            // terceiros) e um jogo que TEM DLSS: o cartao nao e para ele.
            if (temBuild && !File.Exists(marca)) return new Detection(Rota.Nenhuma, false, "", null);
            var opcoes = OpcoesHookshot(raiz);
            var modo = LerOpcao(opcoes, "dlss");
            var ligado = temBuild && modo is "1" or "2";
            string? bloqueio = semPlaca;
            if (bloqueio is null && !temBuild && FerramentasHookshot(raiz) is null)
                bloqueio = L.T("Dlss45_Blocked_NoBuilder");
            if (bloqueio is null && HookshotAberto(raiz)) bloqueio = L.T("Dlss45_Blocked_Running");
            return new Detection(Rota.Hookshot, ligado, "", bloqueio, Dlaa: modo == "2", Pronto: temBuild, Raiz: raiz);
        }

        var nosso = File.Exists(Path.Combine(targetDir, Marca));
        if (JogoTemDlss(installDir) && !nosso) return new Detection(Rota.Nenhuma, false, "", null);
        var upscaler = OptiScalerService.AchaUpscaler(targetDir);
        if (upscaler is null && !nosso) return new Detection(Rota.Nenhuma, false, "", null);
        // Um OptiScaler que ja estava aqui e nao e nosso: o usuario cuida dele, e o cartao nao
        // tem como prometer nada sobre uma instalacao que nao fez.
        if (OptiScalerService.IsDeployed(targetDir) && !OptiScalerService.IsOursOrLegacy(targetDir) && !nosso)
            return new Detection(Rota.Nenhuma, false, upscaler ?? "", null);
        return new Detection(Rota.OptiScaler, nosso && OptiScalerService.IsDeployed(targetDir), upscaler ?? "", semPlaca);
    }

    // ---------- OptiScaler ----------

    /// <summary>As tres primeiras partes de uma versao: "310.9.16" e 310.9.16.0 sao a mesma.</summary>
    private static Version Tres(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    /// <summary>A versao do runtime que a biblioteca tem, ou null.</summary>
    public static Version? VersaoDaBiblioteca() =>
        File.Exists(LibraryRuntime) ? DlssRuntimeService.ReadVersion(LibraryRuntime) : null;

    /// <summary>
    /// Traz para a biblioteca o runtime mais novo que o indice do RHI lista, se for mais novo
    /// que o que ja esta la. Devolve se a biblioteca mudou. Falha de rede nao e erro aqui: a
    /// biblioteca fica como estava.
    /// </summary>
    public static async Task<bool> BuscarMaisNovoAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        try
        {
            var index = new DlssIndexService();
            await index.LoadAsync();
            var entrada = index.Newest(KindDlss);
            if (entrada is null || !Version.TryParse(entrada.Version, out var anunciada)) return false;
            var atual = VersaoDaBiblioteca();
            if (atual is not null && Tres(anunciada) <= Tres(atual)) return false;

            var pasta = await DlssIndexService.FetchAsync(entrada, progress, ct);
            var dll = Directory.EnumerateFiles(pasta, RuntimeName, SearchOption.AllDirectories).FirstOrDefault();
            if (dll is null) { Log.Warn($"dlss45: {entrada.Version} do indice veio sem {RuntimeName}"); return false; }
            if (!RuntimeServe(dll, out var motivo)) { Log.Warn($"dlss45: {entrada.Version} do indice recusado: {motivo}"); return false; }
            var baixada = DlssRuntimeService.ReadVersion(dll);
            if (atual is not null && baixada is not null && baixada <= atual) return false;
            Directory.CreateDirectory(LibraryDir);
            File.Copy(dll, LibraryRuntime, overwrite: true);
            Log.Info($"dlss45: runtime {baixada} na biblioteca (era {atual?.ToString() ?? "nenhum"})");
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Warn($"dlss45 newest: {ex.Message}"); return false; }
    }

    /// <summary>Os runtimes que ESTE cartao pos para este jogo (a pasta do OptiScaler, ou a `ngx` do Hookshot).</summary>
    private static IEnumerable<string> RuntimesNossos(string targetDir)
    {
        var doJogo = Path.Combine(targetDir, RuntimeName);
        if (File.Exists(doJogo) && File.Exists(doJogo + OursSuffix) && File.Exists(Path.Combine(targetDir, Marca)))
            yield return doJogo;
        if (RaizHookshot(targetDir) is { } raiz)
        {
            var ngx = Path.Combine(raiz, "ngx", RuntimeName);
            if (File.Exists(ngx) && File.Exists(Path.Combine(raiz, "ngx", Marca))) yield return ngx;
        }
    }

    /// <summary>
    /// Leva o runtime deste jogo para o da biblioteca, quando o da biblioteca e mais novo.
    /// Devolve a versao nova, ou null se nada mudou. Jogo aberto (arquivo em uso) fica para a
    /// proxima vez.
    /// </summary>
    public static Version? AtualizarNoJogo(string targetDir)
    {
        var nova = VersaoDaBiblioteca();
        if (nova is null) return null;
        Version? trocada = null;
        foreach (var caminho in RuntimesNossos(targetDir).ToList())
        {
            var atual = DlssRuntimeService.ReadVersion(caminho);
            if (atual is not null && atual >= nova) continue;
            try
            {
                File.Copy(LibraryRuntime, caminho, overwrite: true);
                trocada = nova;
                Log.Info($"dlss45: {caminho} {atual} -> {nova}");
            }
            catch (IOException ex) { Log.Warn($"dlss45 update {caminho}: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { Log.Warn($"dlss45 update {caminho}: {ex.Message}"); }
        }
        return trocada;
    }

    private static Task<bool>? _buscaDaSessao;

    /// <summary>
    /// O que a janela chama ao abrir um jogo com o cartao ligado: confere o indice uma vez por
    /// sessao e atualiza o runtime deste jogo. Devolve a versao nova, ou null.
    /// </summary>
    public static async Task<Version?> ManterAtualizadoAsync(string targetDir)
    {
        if (!RuntimesNossos(targetDir).Any()) return null;
        await (_buscaDaSessao ??= BuscarMaisNovoAsync());
        return AtualizarNoJogo(targetDir);
    }

    /// <summary>O runtime da NVIDIA na biblioteca: o mais novo do indice, conferido pela assinatura.</summary>
    private static async Task GarantirRuntimeAsync(IProgress<string>? progress, CancellationToken ct)
    {
        await BuscarMaisNovoAsync(progress, ct);
        if (File.Exists(LibraryRuntime) && RuntimeServe(LibraryRuntime, out _)) return;
        progress?.Report(L.T("Dlss45_FetchingRuntime"));
        Directory.CreateDirectory(LibraryDir);
        var parcial = LibraryRuntime + ".part";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            using (var resp = await http.GetAsync(RuntimeUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var origem = await resp.Content.ReadAsStreamAsync(ct);
                await using var arquivo = File.Create(parcial);
                await origem.CopyToAsync(arquivo, ct);
            }
            if (!RuntimeServe(parcial, out var motivo))
                throw new InvalidOperationException(L.T("Dlss45_BadRuntime", motivo));
            File.Move(parcial, LibraryRuntime, overwrite: true);
            Log.Info($"dlss45: runtime {DlssRuntimeService.ReadVersion(LibraryRuntime)} na biblioteca");
        }
        finally { try { File.Delete(parcial); } catch { } }
    }

    private static bool RuntimeServe(string caminho, out string motivo)
    {
        if (!DlssRuntimeService.IsGenuine(caminho, out motivo)) return false;
        var v = DlssRuntimeService.ReadVersion(caminho);
        if (v is null || v < MinimoDlss45) { motivo = $"versao {v}"; return false; }
        return true;
    }

    private static async Task AplicarOptiScalerAsync(string targetDir, IProgress<string>? progress, CancellationToken ct)
    {
        if (!OptiScalerService.InLibrary) await OptiScalerService.FetchAsync(progress, ct);
        if (!OptiScalerService.InLibrary) throw new InvalidOperationException(L.T("OptiScaler_NotInLibrary"));
        await GarantirRuntimeAsync(progress, ct);

        OptiScalerService.Deploy(targetDir, progress);

        // O runtime ao lado do OptiScaler, que o procura na propria pasta. Um que ja esteja aqui
        // e nao seja nosso fica: e do jogo ou do usuario.
        var runtime = Path.Combine(targetDir, RuntimeName);
        if (!File.Exists(runtime) || File.Exists(runtime + OursSuffix))
        {
            File.Copy(LibraryRuntime, runtime, overwrite: true);
            File.WriteAllText(runtime + OursSuffix, DateTime.UtcNow.ToString("o"));
        }

        // O DLSS como upscaler nas tres APIs, e os modelos de segunda geracao em todos os modos:
        // M e o que a NVIDIA escolhe para o DLSS 4.5, L o afinado para Ultra Performance.
        var ini = new IniFile(Path.Combine(targetDir, "OptiScaler.ini"));
        foreach (var api in new[] { "Dx11Upscaler", "Dx12Upscaler", "VulkanUpscaler" }) ini.Set("Upscalers", api, "dlss");
        ini.Set("DLSS", "Enabled", "true");
        ini.Set("DLSS", "RenderPresetOverride", "true");
        foreach (var modo in new[] { "DLAA", "UltraQuality", "Quality", "Balanced", "Performance" })
            ini.Set("DLSS", "RenderPreset" + modo, PresetM);
        ini.Set("DLSS", "RenderPresetUltraPerformance", PresetL);
        ini.Save();

        File.WriteAllText(Path.Combine(targetDir, Marca), DateTime.UtcNow.ToString("o"));
        Log.Info($"dlss45: OptiScaler + runtime em {targetDir}");
    }

    private static void RemoverOptiScaler(string targetDir)
    {
        if (OptiScalerService.IsDeployed(targetDir) && OptiScalerService.IsOursOrLegacy(targetDir))
            OptiScalerService.Remove(targetDir);
        var runtime = Path.Combine(targetDir, RuntimeName);
        if (File.Exists(runtime + OursSuffix))
        {
            try { File.Delete(runtime); } catch (Exception ex) { Log.Warn($"dlss45 remove runtime: {ex.Message}"); }
            File.Delete(runtime + OursSuffix);
        }
        var marca = Path.Combine(targetDir, Marca);
        if (File.Exists(marca)) File.Delete(marca);
    }

    // ---------- Hookshot ----------

    /// <summary>`@@progress 0.37` e `@@stage compile Compiling the game` viram uma frase so.</summary>
    public static string? FraseDaLinha(string linha, ref string etapa, ref double fracao)
    {
        if (linha.StartsWith("@@stage ", StringComparison.Ordinal))
        {
            var resto = linha["@@stage ".Length..];
            var i = resto.IndexOf(' ');
            etapa = i > 0 ? resto[(i + 1)..].Trim() : resto.Trim();
            fracao = 0;
        }
        else if (linha.StartsWith("@@progress ", StringComparison.Ordinal))
        {
            if (!double.TryParse(linha["@@progress ".Length..].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out fracao)) return null;
        }
        else return null;
        return fracao > 0 ? $"{etapa} ({fracao * 100:0}%)" : etapa;
    }

    /// <summary>
    /// Compila o Hookshot de novo, na mesma pasta, com o SDK de DLSS da NVIDIA.
    ///
    /// E a mesma chamada que o Hookshot Builder faz com a caixa "NVIDIA DLSS" marcada
    /// (builder/HookshotBuilder/Runner.cs): o Python e as ferramentas do proprio builder,
    /// `make_game.py --update`, e o SDK baixado por ele em HOOKSHOT_NGX_SDK. O modo `--cli` do
    /// builder nao serve aqui: ele tira essa variavel do ambiente.
    /// </summary>
    private static async Task CompilarHookshotAsync(string raiz, IProgress<string>? progress, CancellationToken ct)
    {
        var tools = FerramentasHookshot(raiz) ?? throw new InvalidOperationException(L.T("Dlss45_Blocked_NoBuilder"));
        var builderDir = Path.GetDirectoryName(tools)!;
        var si = new ProcessStartInfo(Path.Combine(tools, "python", "python.exe"))
        {
            WorkingDirectory = tools,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        si.Environment["PYTHONIOENCODING"] = "utf-8";
        si.Environment["HOOKSHOT_BUILDER_EXE"] = Path.Combine(builderDir, "HookshotBuilder.exe");
        si.Environment["HOOKSHOT_NGX_SDK"] = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HookshotBuilder", "ngx-sdk");
        foreach (var (nome, pasta) in new[] { ("EMSDK", "emsdk"), ("RX_CPM", "cpm"), ("WGPU_NATIVE", "wgpu-native") })
        {
            var p = Path.Combine(tools, pasta);
            if (Directory.Exists(p)) si.Environment[nome] = p;
        }
        foreach (var a in new[] { "-I", Path.Combine(tools, "nx2", "make_game.py"), "--update", raiz,
                     "--fetch-ngx-sdk", "--accept-nvidia-license" })
            si.ArgumentList.Add(a);

        var logDir = Path.Combine(LibraryDir, "logs");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, $"hookshot-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        await using var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };

        using var proc = Process.Start(si) ?? throw new InvalidOperationException(L.T("Dlss45_BuildNoStart"));
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        await using var _cancel = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { } });

        string? erro = null, ultima = null;
        var etapa = L.T("Dlss45_Building");
        double fracao = 0;
        var gate = new object();
        void Linha(string? l)
        {
            if (l is null) return;
            lock (gate)
            {
                log.WriteLine(l);
                if (l.StartsWith("@@error ", StringComparison.Ordinal)) erro = l["@@error ".Length..].Trim();
                else if (!l.StartsWith("@@", StringComparison.Ordinal) && l.Trim().Length > 0) ultima = l.Trim();
                if (FraseDaLinha(l, ref etapa, ref fracao) is { } frase) progress?.Report(L.T("Dlss45_BuildStep", frase));
            }
        }
        proc.OutputDataReceived += (_, e) => Linha(e.Data);
        proc.ErrorDataReceived += (_, e) => Linha(e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        progress?.Report(L.T("Dlss45_Building"));
        await proc.WaitForExitAsync(ct);
        proc.WaitForExit();   // (as duas leituras terminam de entregar as linhas)

        if (proc.ExitCode != 0)
            throw new InvalidOperationException(L.T("Dlss45_BuildFailed", erro ?? ultima ?? $"exit {proc.ExitCode}", logPath));
        if (!File.Exists(Path.Combine(raiz, "ngx", RuntimeName)))
            throw new InvalidOperationException(L.T("Dlss45_BuildNoDlss", logPath));
    }

    /// <summary>
    /// O que nao e do jogo dentro de `bin` (o ReShade.ini e os add-ons do mod de HDR): a
    /// atualizacao troca "o jogo em bin e os arquivos dele", e o mod nao pode sumir junto.
    /// </summary>
    private static Dictionary<string, byte[]> GuardarExtras(string raiz)
    {
        var guardados = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var bin = Path.Combine(raiz, "bin");
        if (!Directory.Exists(bin)) return guardados;
        foreach (var f in Directory.EnumerateFiles(bin))
        {
            var n = Path.GetFileName(f);
            var extra = n.Equals("ReShade.ini", StringComparison.OrdinalIgnoreCase)
                        || n.EndsWith(".addon64", StringComparison.OrdinalIgnoreCase)
                        || n.EndsWith(OursSuffix, StringComparison.OrdinalIgnoreCase)
                        || n.StartsWith("renodx", StringComparison.OrdinalIgnoreCase);
            if (!extra || new FileInfo(f).Length > 64 << 20) continue;
            try { guardados[f] = File.ReadAllBytes(f); } catch (Exception ex) { Log.Warn($"dlss45 keep {n}: {ex.Message}"); }
        }
        return guardados;
    }

    private static void DevolverExtras(Dictionary<string, byte[]> guardados)
    {
        foreach (var (caminho, dados) in guardados)
        {
            if (File.Exists(caminho)) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(caminho)!);
                File.WriteAllBytes(caminho, dados);
                Log.Info($"dlss45: {Path.GetFileName(caminho)} devolvido depois da compilacao");
            }
            catch (Exception ex) { Log.Warn($"dlss45 restore {caminho}: {ex.Message}"); }
        }
    }

    private static void GravarModoHookshot(string raiz, bool dlaa)
    {
        var opcoes = OpcoesHookshot(raiz);
        var copia = opcoes + ".antes-dlss45";
        if (File.Exists(opcoes) && !File.Exists(copia)) File.Copy(opcoes, copia);
        // dlss: 1 = DLSS, 2 = DLAA. dlss_model: 1 = Transformer 2 (preset M), o modelo do DLSS 4.5.
        GravarOpcoes(opcoes, ("dlss", dlaa ? "2" : "1"), ("dlss_model", "1"));
    }

    // ---------- ligar e desligar ----------

    public static async Task ApplyAsync(Detection det, string targetDir, bool dlaa,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        switch (det.Rota)
        {
            case Rota.OptiScaler:
                await AplicarOptiScalerAsync(targetDir, progress, ct);
                break;
            case Rota.Hookshot:
                if (!det.Pronto)
                {
                    if (HookshotAberto(det.Raiz)) throw new InvalidOperationException(L.T("Dlss45_Blocked_Running"));
                    var extras = GuardarExtras(det.Raiz);
                    try { await CompilarHookshotAsync(det.Raiz, progress, ct); }
                    finally { DevolverExtras(extras); }
                    File.WriteAllText(Path.Combine(det.Raiz, "ngx", Marca), DateTime.UtcNow.ToString("o"));
                }
                // O SDK traz o runtime da versao dele; o do indice pode ser mais novo, e o
                // Hookshot usa o mais novo que achar na pasta `ngx`.
                await BuscarMaisNovoAsync(progress, ct);
                AtualizarNoJogo(targetDir);
                GravarModoHookshot(det.Raiz, dlaa);
                break;
            default:
                throw new InvalidOperationException(L.T("Dlss45_NotOfferable"));
        }
    }

    /// <summary>Hookshot ja ligado: troca entre DLSS e DLAA sem compilar nada.</summary>
    public static void SetMode(Detection det, bool dlaa)
    {
        if (det.Rota == Rota.Hookshot && det.Pronto) GravarModoHookshot(det.Raiz, dlaa);
    }

    public static void Remove(Detection det, string targetDir)
    {
        switch (det.Rota)
        {
            case Rota.OptiScaler:
                RemoverOptiScaler(targetDir);
                break;
            case Rota.Hookshot:
                // A build com DLSS fica: desligar e a opcao do jogo, e ligar de novo e na hora.
                GravarOpcoes(OpcoesHookshot(det.Raiz), ("dlss", "0"));
                break;
        }
    }

    /// <summary>SHA-256 de um arquivo, para os testes conferirem que nada mudou.</summary>
    public static string Sha256(string caminho)
    {
        using var fs = File.OpenRead(caminho);
        return Convert.ToHexString(SHA256.HashData(fs));
    }
}
