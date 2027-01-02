using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Zapret;
using Xunit;
using Xunit.Abstractions;

namespace NetZapret.Core.Tests;

/// <summary>
/// Волна 3: кросс-аудит Волн 1–2 и матричная проверка совместимости с реальными
/// бинарниками <c>winws2.exe --dry-run --debug=1</c> и <c>sing-box check / run</c>.
/// </summary>
public sealed class AuditWave3BinariesCrossTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempRoot;

    public AuditWave3BinariesCrossTests(ITestOutputHelper output)
    {
        _output = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), "nz-w3-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        TryDeleteDirectory(_tempRoot);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 4)
                    Thread.Sleep(150);
            }
        }
    }

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "presets"))
                && Directory.Exists(Path.Combine(dir.FullName, "config", "lists"))
                && Directory.Exists(Path.Combine(dir.FullName, "vendor", "zapret-gui")))
            {
                return dir.FullName;
            }
        }

        return null;
    }

    private static string? FindSingBoxExe()
    {
        var env = Environment.GetEnvironmentVariable("NETZAPRET_TEST_SINGBOX");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;

        return SingBoxCheck.Find();
    }

    private static string? FindWinws2Exe()
    {
        // winws2.exe — бинарник Windows PE, на Linux/macOS его запускать нельзя.
        if (!OperatingSystem.IsWindows())
            return null;

        var env = Environment.GetEnvironmentVariable("NETZAPRET_TEST_WINWS2");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var toolsDir = Path.Combine(dir.FullName, "tools");
            if (Directory.Exists(toolsDir))
            {
                var found = Directory.EnumerateFiles(toolsDir, "winws2.exe", SearchOption.AllDirectories)
                    .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (found is not null)
                    return found;
            }
        }

        return null;
    }

    private string StageZapretRoot(string repoRoot)
    {
        var staged = Path.Combine(_tempRoot, "zapret-root-" + Guid.NewGuid().ToString("N")[..8]);
        var vendor = Path.Combine(repoRoot, "vendor", "zapret-gui");

        foreach (var sub in new[] { "bin", "lists", "lua", "windivert.filter" })
            CopyDirectory(Path.Combine(vendor, sub), Path.Combine(staged, sub));

        // Повторяем раскладку build.cmd: config/{lists,blobs,lua} -> {lists,bin,lua}/nz-*
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "config", "lists"), "*.txt"))
            File.Copy(file, Path.Combine(staged, "lists", "nz-" + Path.GetFileName(file)), overwrite: true);

        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "config", "blobs"), "*.bin"))
            File.Copy(file, Path.Combine(staged, "bin", "nz-" + Path.GetFileName(file)), overwrite: true);

        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "config", "lua"), "*.lua"))
            File.Copy(file, Path.Combine(staged, "lua", "nz-" + Path.GetFileName(file)), overwrite: true);

        return staged;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);

        foreach (var dir in Directory.EnumerateDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    private static (int ExitCode, string Output) RunWinws2DryRun(
        string winws2Exe,
        string winDivertDir,
        string zapretRoot,
        IReadOnlyList<string> args)
    {
        WinwsCommandLine.PrepareWritable(args, zapretRoot);

        var psi = new ProcessStartInfo(winws2Exe)
        {
            WorkingDirectory = zapretRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        // Запускаем без UAC и без установки драйвера WinDivert.
        psi.Environment["__COMPAT_LAYER"] = "RunAsInvoker";
        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        psi.Environment["PATH"] = winDivertDir + Path.PathSeparator + existingPath;

        psi.ArgumentList.Add("--dry-run");
        psi.ArgumentList.Add("--debug=1");
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить winws2.exe");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(20_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("winws2.exe --dry-run не завершился за 20 с");
        }

        var combined = stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult();
        return (proc.ExitCode, combined);
    }

    private static readonly Regex WarningPattern = new(
        @"(?i)\b(error|failed|cannot access|not accessible|not found|duplicate|invalid|unrecognized|unknown option|warning|bad ip|bad file|bad port|bad range)\b",
        RegexOptions.Compiled);

    private static readonly Regex ProfileCountPattern = new(
        @"we have (\d+) user defined desync profile\(s\)",
        RegexOptions.Compiled);

    private static void AssertCleanWinws2Output(string context, int exitCode, string output, IReadOnlyList<string> args)
    {
        int estimatedLen = WinwsOptimizer.EstimateCommandLineLength(args);
        Assert.True(estimatedLen <= 32_767, $"{context}: длина командной строки {estimatedLen} > 32767");
        Assert.True(exitCode == 0, $"{context}: winws2 --dry-run вернул код {exitCode}\n{output}");
        Assert.Contains("command line parameters verified", output, StringComparison.OrdinalIgnoreCase);

        var countMatch = ProfileCountPattern.Match(output);
        Assert.True(countMatch.Success && int.Parse(countMatch.Groups[1].Value) > 0,
            $"{context}: не найдено ни одного пользовательского профиля в выводе winws2:\n{output}");

        var suspicious = new List<string>();
        bool inFilter = false;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                inFilter = false;
                continue;
            }

            if (line.StartsWith("windivert filter:", StringComparison.OrdinalIgnoreCase))
            {
                inFilter = true;
                continue;
            }

            if (inFilter)
                continue;

            // Имена профилей и описания lua-вызовов могут содержать слова вроде "invalid" из параметров,
            // но сама строка диагностики winws2 вне profile-дампа не должна содержать ошибок/предупреждений.
            if (line.StartsWith("profile ", StringComparison.OrdinalIgnoreCase))
                continue;

            if (WarningPattern.IsMatch(line))
                suspicious.Add(line);
        }

        Assert.True(suspicious.Count == 0,
            $"{context}: предупреждения/ошибки парсера winws2:\n  " + string.Join("\n  ", suspicious) + "\nПолный вывод:\n" + output);
    }

    private static string? ExtractWinDivertFilter(string output)
    {
        const string marker = "windivert filter:";
        int idx = output.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;

        int start = idx + marker.Length;
        int end = output.IndexOf("command line parameters verified", start, StringComparison.OrdinalIgnoreCase);
        var text = (end >= 0 ? output[start..end] : output[start..]).Trim();
        return text.Length > 0 ? text : null;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate bool WinDivertCompileFilterDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        int layer,
        IntPtr obj,
        uint objLen,
        out IntPtr errorStr,
        out uint errorPos);

    private static void AssertWinDivertFilterCompiles(string winDivertDllPath, string context, string filter)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(winDivertDllPath))
            return;

        IntPtr lib = NativeLibrary.Load(winDivertDllPath);
        try
        {
            var proc = NativeLibrary.GetExport(lib, "WinDivertHelperCompileFilter");
            var compile = Marshal.GetDelegateForFunctionPointer<WinDivertCompileFilterDelegate>(proc);
            bool ok = compile(filter, 0 /* WINDIVERT_LAYER_NETWORK */, IntPtr.Zero, 0, out IntPtr errPtr, out uint errPos);
            string err = errPtr != IntPtr.Zero ? Marshal.PtrToStringAnsi(errPtr) ?? string.Empty : string.Empty;
            Assert.True(ok, $"{context}: WinDivertHelperCompileFilter отказал на позиции {errPos}: {err}\nФильтр:\n{filter}");
        }
        finally
        {
            NativeLibrary.Free(lib);
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static (bool Ok, string Output) RunSingBoxCheck(string singBoxExe, string configPath)
    {
        using var proc = Process.Start(new ProcessStartInfo(singBoxExe)
        {
            ArgumentList = { "check", "-c", configPath },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        })!;

        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(20_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (false, "sing-box check превысил таймаут 20 с");
        }

        return (proc.ExitCode == 0, errTask.GetAwaiter().GetResult() + outTask.GetAwaiter().GetResult());
    }

    private static (bool Ok, string Output) RunSingBoxBriefStart(string singBoxExe, string configPath, string workDir)
    {
        using var proc = Process.Start(new ProcessStartInfo(singBoxExe)
        {
            WorkingDirectory = workDir,
            ArgumentList = { "run", "-c", configPath, "-D", workDir },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        })!;

        var sb = new StringBuilder();
        var sync = new object();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnLine(string? line)
        {
            if (line is null) return;
            lock (sync)
                sb.AppendLine(line);
            if (line.Contains("sing-box started", StringComparison.OrdinalIgnoreCase))
                started.TrySetResult();
        }

        proc.OutputDataReceived += (_, e) => OnLine(e.Data);
        proc.ErrorDataReceived += (_, e) => OnLine(e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            var exitTask = proc.WaitForExitAsync();
            var completed = Task.WhenAny(started.Task, exitTask, Task.Delay(3000)).GetAwaiter().GetResult();

            if (completed == started.Task)
            {
                // Даём немного поработать после старта, чтобы поймать отложенные ошибки сервисов.
                Thread.Sleep(250);
                bool stillAlive = !proc.HasExited;
                string log;
                lock (sync) log = sb.ToString();
                return (stillAlive, log);
            }

            if (proc.HasExited)
            {
                Thread.Sleep(150);
                string log;
                lock (sync) log = sb.ToString();
                return (false, $"exit={proc.ExitCode}\n{log}");
            }

            // Процесс не упал за 3 с (при уровне логов warn строка "sing-box started" может не печататься).
            string text;
            lock (sync) text = sb.ToString();
            bool hasFatal = text.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                || text.Contains("ERROR", StringComparison.OrdinalIgnoreCase);
            return (!hasFatal, text);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
            catch
            {
            }
        }
    }

    // =========================================================================
    // 1. Живой прогон winws2.exe --dry-run --debug=1 по ВСЕМ пресетам
    // =========================================================================

    [Fact]
    public void Winws2_DryRun_AllPresets_FullPipeline_GameFilter_OffAndOn_Optimizer_OffAndOn()
    {
        var winws2Exe = FindWinws2Exe();
        var repoRoot = FindRepoRoot();
        if (winws2Exe is null || repoRoot is null)
        {
            _output.WriteLine("winws2.exe или корень репозитория не найдены — живой прогон пропущен.");
            return;
        }

        var winDivertDir = Path.Combine(repoRoot, "vendor", "zapret-gui", "exe");
        var winDivertDll = Path.Combine(winDivertDir, "WinDivert.dll");
        var zapretRoot = StageZapretRoot(repoRoot);
        var workListsDir = Path.Combine(_tempRoot, "winws-work-lists");
        Directory.CreateDirectory(workListsDir);

        var reader = new PresetReader();
        var presets = reader.List(Path.Combine(repoRoot, "presets"));
        Assert.True(presets.Count >= 21, $"Ожидалось >= 21 пресетов, найдено {presets.Count}");

        var luaProviders = LuaModules.Providers(LuaModules.Scan(Path.Combine(zapretRoot, "lua")));

        // Создаём реалистичные пользовательские списки: щит, дыры, свои домены, процессы, ipset, серверы VPN.
        var excludePath = WinwsCommandLine.WriteExcludeList(
            ["vk.ru", "sberbank.ru", "gosuslugi.ru", "avito.ru", "ya.ru"],
            Path.Combine(workListsDir, "desync-exclude.txt"))!;
        var keepPath = WinwsCommandLine.WriteKeepList(
            ["rutracker.ru", "blocked-example.ru"],
            Path.Combine(workListsDir, "desync-keep.txt"))!;

        var processConfig = WinwsCommandLine.WriteProcessLists(
            directPrograms: ["GameLauncher.exe", "steam.exe"],
            byRecipe:
            [
                ("Разрез по имени", RecipeCatalog.Find("multidisorder")!.Steps, ["browser.exe"]),
                ("Не трогать (pass)", [RecipeCatalog.Pass], ["mixedgame.exe"]),
            ],
            directory: Path.Combine(workListsDir, "apps"),
            byUdpRecipe:
            [
                (UdpRecipeCatalog.Find("game-filter")!, true, ["mixedgame.exe", "shooter.exe"], false),
                (UdpRecipeCatalog.Find("game-udp-ru-quic-ttl")!, false, ["fortnite.exe"], false),
                (UdpRecipeCatalog.Find("udp-quic")!, false, ["chrome.exe"], true),
                (UdpRecipeCatalog.Find("pass")!, false, ["voip.exe"], false),
            ]);

        var ipSetConfig = WinwsCommandLine.WriteIpSetLists(
            byRecipe:
            [
                ("Разрез по имени", RecipeCatalog.Find("multidisorder")!.Steps, ["203.0.113.0/24", "2001:db8:1::/48"], ["custom-tcp.txt"]),
                ("Не трогать (pass)", [RecipeCatalog.Pass], ["198.51.100.0/24"], ["custom-pass.txt"]),
            ],
            directory: Path.Combine(workListsDir, "ipsets"),
            byUdpRecipe:
            [
                (UdpRecipeCatalog.Find("game-filter")!, true, ["203.0.113.128/25"], ["custom-game.txt"], false),
                (UdpRecipeCatalog.Find("udp-quic")!, false, ["198.51.100.128/25"], ["custom-quic.txt"], false),
                (UdpRecipeCatalog.Find("pass")!, false, ["192.0.2.0/24"], ["custom-udp-pass.txt"], false),
            ]);

        var tunnelServers = new IPAddress[]
        {
            IPAddress.Parse("198.51.100.10"),
            IPAddress.Parse("203.0.113.20"),
            IPAddress.Parse("2001:db8:abcd::1"),
        };
        var tunAddresses = new IPAddress[]
        {
            IPAddress.Parse("172.19.0.1"),
            IPAddress.Parse("fdfe:dcba:9876::1"),
        };
        var udpOff = new[] { "162.249.72.0/21", "192.207.0.0/16" };
        var lans = LocalNetworks.VirtualLans;

        var failures = new List<string>();
        int totalRuns = 0;

        foreach (var preset in presets)
        {
            var presetFileName = Path.GetFileNameWithoutExtension(preset.FilePath);

            // Подбираем только совместимые с этим пресетом рецепты (как делает SupervisorHost).
            var ownInput = new List<(string Name, IReadOnlyList<string> Steps, IReadOnlyList<string> Domains, string? Ports)>
            {
                ("Не трогать (pass)", [RecipeCatalog.Pass], ["pass-site.example"], null),
            };

            foreach (var recipeId in new[] { "multidisorder", "fake-multidisorder", "seqovl-4pda", "clone-fake-multidisorder" })
            {
                var recipe = RecipeCatalog.Find(recipeId)!;
                if (RecipeCatalog.Check(recipe, preset, luaProviders).Runnable)
                {
                    ownInput.Add((recipe.Title, recipe.Steps, [$"{recipeId}.example"], "80,443,2053,2083"));
                }
            }

            // Плюс авто-десинк прямого DoH/DoT (порт 853).
            var dohProfile = DohDesync.WriteProfile(
                preset,
                [
                    new DohEndpoint("dns.google", "https"),
                    new DohEndpoint("cloudflare-dns.com", "tls", Port: 853),
                ],
                enabled: true,
                providers: luaProviders,
                listPath: Path.Combine(workListsDir, "desync-doh.txt"));

            var ownProfiles = WinwsCommandLine.WriteOwnLists(ownInput, Path.Combine(workListsDir, "own")).ToList();
            if (dohProfile is not null)
                ownProfiles.Add(dohProfile);

            // Проверяем совместимость с опциональным quic_upgrade у конкретного пресета.
            bool hasQuicUpgrade = UdpRecipeCatalog.HasQuicUpgrade(preset);
            var presetProcessConfig = hasQuicUpgrade
                ? processConfig
                : WinwsCommandLine.WriteProcessLists(
                    directPrograms: ["GameLauncher.exe", "steam.exe"],
                    byRecipe:
                    [
                        ("Разрез по имени", RecipeCatalog.Find("multidisorder")!.Steps, ["browser.exe"]),
                        ("Не трогать (pass)", [RecipeCatalog.Pass], ["mixedgame.exe"]),
                    ],
                    directory: Path.Combine(workListsDir, "apps-noqu"),
                    byUdpRecipe:
                    [
                        (UdpRecipeCatalog.Find("game-filter")!, true, ["mixedgame.exe", "shooter.exe"], false),
                        (UdpRecipeCatalog.Find("game-udp-ru-quic-ttl")!, false, ["fortnite.exe"], false),
                        (UdpRecipeCatalog.Find("udp-quic")!, false, ["chrome.exe"], false),
                        (UdpRecipeCatalog.Find("pass")!, false, ["voip.exe"], false),
                    ]);

            // Десинк TCP-серверов VPN (если рецепт совместим).
            var (vpnRecipe, _) = TunnelServerDesync.ResolveForPreset("multidisorder", preset, luaProviders);
            var (vpnIpSet, vpnAppList) = TunnelServerDesync.WriteLists(
                [IPAddress.Parse("198.51.100.99")],
                Path.Combine(workListsDir, "vpn-servers.txt"),
                Path.Combine(workListsDir, "vpn-singbox.txt"));
            var tunnelDesync = new TunnelServerDesyncProfile
            {
                RecipeId = vpnRecipe.Id,
                RecipeTitle = vpnRecipe.Title,
                Steps = vpnRecipe.Steps,
                Addresses = [IPAddress.Parse("198.51.100.99")],
                Ports = [443, 8443],
                IpSetPath = vpnIpSet,
                SingBoxAppListPath = vpnAppList,
            };

            foreach (bool gameFilter in new[] { false, true })
            {
                foreach (var capture in new[] { CaptureWidth.Preset, CaptureWidth.Sites })
                {
                    var built = WinwsCommandLine.Build(
                        preset,
                        excludeList: excludePath,
                        own: ownProfiles,
                        gameFilter: gameFilter,
                        tunnelServers: tunnelServers,
                        tunnelFakeRange: "198.18.0.0/15",
                        udpOff: udpOff,
                        tunAddresses: tunAddresses,
                        capture: capture,
                        keepList: keepPath,
                        lans: lans,
                        zapretRoot: zapretRoot,
                        processDesync: presetProcessConfig,
                        tunnelServerDesync: tunnelDesync,
                        ipSetDesync: ipSetConfig).ToList();

                    // Подмена подделки на GameFilter (когда включён) + на первой секции пресета (если есть слот).
                    var swaps = new List<FakeSwap>();
                    if (gameFilter)
                        swaps.Add(new FakeSwap(FakeChoice.GameFilterKey, GameFilter.UdpName, 0, "stun2.bin"));

                    var firstSlot = FakeChoice.Slots(preset).FirstOrDefault();
                    if (firstSlot is not null)
                    {
                        swaps.Add(new FakeSwap(
                            presetFileName,
                            firstSlot.Section,
                            firstSlot.Slot,
                            firstSlot.Udp ? "nz-quic_initial_www_google_com_2.bin" : "nz-tls_clienthello_www_google_com_2.bin"));
                    }

                    FakeChoice.Apply(built, presetFileName, swaps, zapretRoot);

                    // 1) Без оптимизатора — на базовой комбинации Preset + GF off/on.
                    //    Для пресетов с объёмной шапкой (V13 YT FIX / V14) без оптимизатора строка с длинным
                    //    набором всех правил может превысить лимит CreateProcessW (32767) — проверяем без
                    //    оптимизатора, если строка укладывается в лимит, а с оптимизатором — ОБЯЗАТЕЛЬНО все 21 пресет.
                    if (capture == CaptureWidth.Preset)
                    {
                        var rawLen = WinwsOptimizer.EstimateCommandLineLength(built);
                        var ctxRaw = $"{presetFileName} [GF={gameFilter}, Cap={capture}, Opt=false, estLen={rawLen}]";
                        if (rawLen <= 32_000)
                        {
                            var (rcRaw, outRaw) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, built);
                            AssertCleanWinws2Output(ctxRaw, rcRaw, outRaw, built);
                            if (ExtractWinDivertFilter(outRaw) is { } filterRaw)
                                AssertWinDivertFilterCompiles(winDivertDll, ctxRaw, filterRaw);
                            totalRuns++;
                        }
                        else
                        {
                            // Проверяем тот же пресет без оптимизатора со стандартным набором (щит + GameFilter),
                            // чтобы убедиться, что сам пресет валиден в winws2 и без оптимизатора.
                            var baseline = WinwsCommandLine.Build(
                                preset,
                                excludeList: excludePath,
                                gameFilter: gameFilter,
                                tunnelServers: tunnelServers,
                                tunnelFakeRange: "198.18.0.0/15",
                                udpOff: udpOff,
                                tunAddresses: tunAddresses,
                                capture: capture,
                                keepList: keepPath,
                                lans: lans,
                                zapretRoot: zapretRoot).ToList();
                            FakeChoice.Apply(baseline, presetFileName, swaps, zapretRoot);
                            var (rcBase, outBase) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, baseline);
                            AssertCleanWinws2Output(ctxRaw + " (baseline)", rcBase, outBase, baseline);
                            if (ExtractWinDivertFilter(outBase) is { } filterBase)
                                AssertWinDivertFilterCompiles(winDivertDll, ctxRaw + " (baseline)", filterBase);
                            totalRuns++;
                        }
                    }

                    // 2) С оптимизатором — на ВСЕХ комбинациях GF × Capture строка обязана укладываться в 32767.
                    var optArgs = built.ToList();
                    var optSummary = WinwsOptimizer.Apply(optArgs, zapretRoot, [excludePath, keepPath, vpnIpSet]);
                    var ctxOpt = $"{presetFileName} [GF={gameFilter}, Cap={capture}, Opt=true, len={optSummary.CommandLineLengthBefore}->{optSummary.CommandLineLengthAfter}]";
                    if (optSummary.CommandLineLengthAfter > 32_767)
                    {
                        failures.Add($"{ctxOpt}: длина ПОСЛЕ оптимизатора превышает 32767!");
                    }
                    else
                    {
                        var (rcOpt, outOpt) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, optArgs);
                        AssertCleanWinws2Output(ctxOpt, rcOpt, outOpt, optArgs);
                        if (ExtractWinDivertFilter(outOpt) is { } filterOpt)
                            AssertWinDivertFilterCompiles(winDivertDll, ctxOpt, filterOpt);
                        totalRuns++;
                    }
                }
            }
        }

        _output.WriteLine($"winws2 --dry-run --debug=1: пройдено {totalRuns} прогонов по {presets.Count} пресетам.");
        if (failures.Count > 0)
            _output.WriteLine("OVERFLOWS:\n" + string.Join("\n", failures));
        Assert.Empty(failures);
    }

    [Fact]
    public async Task Winws2_DryRun_AllPresets_ResponseFileBudget_ViaAtFile()
    {
        var winws2Exe = FindWinws2Exe();
        var repoRoot = FindRepoRoot();
        if (winws2Exe is null || repoRoot is null)
        {
            _output.WriteLine("winws2.exe или корень репозитория не найдены — живой прогон @file пропущен.");
            return;
        }

        var winDivertDir = Path.Combine(repoRoot, "vendor", "zapret-gui", "exe");
        var winDivertDll = Path.Combine(winDivertDir, "WinDivert.dll");
        var zapretRoot = StageZapretRoot(repoRoot);
        var workListsDir = Path.Combine(_tempRoot, "winws-atfile-lists");
        Directory.CreateDirectory(workListsDir);

        var excludePath = WinwsCommandLine.WriteExcludeList(["vk.ru", "sberbank.ru"], Path.Combine(workListsDir, "desync-exclude.txt"))!;
        var keepPath = WinwsCommandLine.WriteKeepList(["rutracker.ru"], Path.Combine(workListsDir, "desync-keep.txt"))!;
        var presets = new PresetReader().List(Path.Combine(repoRoot, "presets"));

        int runs = 0;
        foreach (var preset in presets)
        {
            var presetName = Path.GetFileNameWithoutExtension(preset.FilePath);
            var built = WinwsCommandLine.Build(
                preset,
                excludeList: excludePath,
                gameFilter: true,
                tunnelServers: [IPAddress.Parse("198.51.100.10")],
                tunnelFakeRange: "198.18.0.0/15",
                udpOff: ["162.249.72.0/21"],
                tunAddresses: [IPAddress.Parse("172.19.0.1")],
                capture: CaptureWidth.Preset,
                keepList: keepPath,
                lans: LocalNetworks.VirtualLans,
                zapretRoot: zapretRoot).ToList();

            var summary = WinwsOptimizer.Apply(
                built,
                zapretRoot,
                [excludePath, keepPath],
                WinwsOptimizer.ResponseFileMaxCommandLineLength);

            Assert.DoesNotContain(summary.RemainingFiles, f => f.Reason == "бюджет строки");
            Assert.True(
                summary.CommandLineLengthAfter <= WinwsOptimizer.ResponseFileMaxCommandLineLength,
                $"{presetName}: строка {summary.CommandLineLengthAfter} > {WinwsOptimizer.ResponseFileMaxCommandLineLength}");

            WinwsCommandLine.PrepareWritable(built, zapretRoot);

            // Передаём аргументы через @file (в точности как WinwsService при >31 000 знаков),
            // кладя --dry-run и --debug=1 внутрь файла ответов (winws2 требует @file единственным аргументом).
            var responseArgs = new List<string>(built.Count + 2) { "--dry-run", "--debug=1" };
            responseArgs.AddRange(built);
            var responsePath = Path.Combine(workListsDir, $"preset-{runs}.args");
            File.WriteAllText(responsePath, NetZapret.Supervisor.WinwsService.FormatResponseFile(responseArgs), new UTF8Encoding(false));

            var psi = new ProcessStartInfo(winws2Exe)
            {
                WorkingDirectory = zapretRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            psi.Environment["__COMPAT_LAYER"] = "RunAsInvoker";
            var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            psi.Environment["PATH"] = winDivertDir + Path.PathSeparator + existingPath;
            psi.ArgumentList.Add("@" + responsePath);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить winws2.exe");
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await proc.WaitForExitAsync(cts.Token);
            var output = (await outTask) + "\n" + (await errTask);

            var ctx = $"{presetName} [@file, len={summary.CommandLineLengthAfter}, remFiles={summary.FileListsAfter}, pruned={summary.PrunedShadowedProfiles}]";
            Assert.True(proc.ExitCode == 0, $"{ctx}: код выхода {proc.ExitCode}\n{output}");
            Assert.Contains("command line parameters verified", output, StringComparison.OrdinalIgnoreCase);

            var countMatch = ProfileCountPattern.Match(output);
            Assert.True(countMatch.Success && int.Parse(countMatch.Groups[1].Value) > 0, $"{ctx}: нет профилей в выводе winws2");

            if (ExtractWinDivertFilter(output) is { } filter)
                AssertWinDivertFilterCompiles(winDivertDll, ctx, filter);

            runs++;
        }

        _output.WriteLine($"winws2 @file --dry-run: успешно проверены все {runs} пресетов с бюджетом {WinwsOptimizer.ResponseFileMaxCommandLineLength}.");
    }

    [Fact]
    public void Winws2_DryRun_Addons_Youtube_Discord_AddressSectionsOff_And_ProbeLines()
    {
        var winws2Exe = FindWinws2Exe();
        var repoRoot = FindRepoRoot();
        if (winws2Exe is null || repoRoot is null)
            return;

        var winDivertDir = Path.Combine(repoRoot, "vendor", "zapret-gui", "exe");
        var winDivertDll = Path.Combine(winDivertDir, "WinDivert.dll");
        var zapretRoot = StageZapretRoot(repoRoot);
        var luaProviders = LuaModules.Providers(LuaModules.Scan(Path.Combine(zapretRoot, "lua")));
        var reader = new PresetReader();

        var workDir = Path.Combine(_tempRoot, "winws-addons");
        Directory.CreateDirectory(workDir);
        var excludePath = WinwsCommandLine.WriteExcludeList(["vk.ru", "ya.ru"], Path.Combine(workDir, "desync-exclude.txt"))!;
        var probeListPath = Path.Combine(workDir, "probe.txt");
        File.WriteAllLines(probeListPath, ["example.com"]);

        var targetPresets = new[]
        {
            "Universal V15.txt",
            "Universal V15 Lite.txt",
            "Universal V15 Max.txt",
            "Universal V14.txt",
            "Universal V14 Lite.txt",
            "Universal V13 Lite.txt",
            "Universal V13 YT FIX.txt",
            "Default v1 (game filter).txt",
            "Flowseal ALT11.txt",
        };

        int runs = 0;

        foreach (var file in targetPresets)
        {
            var raw = reader.Load(Path.Combine(repoRoot, "presets", file));
            var stripped = AddressSectionsOff.Strip(raw, ["discord-voice-net.txt", "ipset-telegram.txt"], out _);

            var ytTune = new YoutubeTune
            {
                Nodes = true,
                Doubled = true,
                FarMs = 40,
                OverrideFarMs = 45,
                ResetAfterSeconds = 2.5,
                ExtraWindowCidrs = ["142.250.0.0/16"],
                SiteRecipeId = "multidisorder",
                ThumbnailsRecipeId = "fake-multidisorder",
                VideoRecipeId = "multidisorder",
                QuicFakeBlob = "nz-quic_initial_www_google_com_3.bin",
                QuicUpgrade = true,
            };

            var dcTune = new DiscordTune
            {
                MainRecipeId = "multidisorder",
                UpdatesRecipeId = "multidisorder",
                UpdatesIncludeDownload = true,
                ImagesRecipeId = "fake-multidisorder",
                ImagesIncludeCdn = true,
                VoiceControlRecipeId = "fake-multidisorder",
                QuicMode = DiscordQuicMode.EnsureFake,
                IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare,
                VoiceIpFallback = true,
                VoiceFakeBlob = "stun2.bin",
            };

            var withAddons = YoutubeAddon.Apply(stripped, ytTune, zapretRoot, luaProviders);
            withAddons = DiscordAddon.Apply(withAddons, dcTune, zapretRoot, luaProviders);

            var built = WinwsCommandLine.Build(
                withAddons,
                excludeList: excludePath,
                gameFilter: true,
                tunnelServers: [IPAddress.Parse("198.51.100.10")],
                tunnelFakeRange: "198.18.0.0/15",
                udpOff: ["162.249.72.0/21"],
                tunAddresses: [IPAddress.Parse("172.19.0.1")],
                lans: LocalNetworks.VirtualLans,
                zapretRoot: zapretRoot).ToList();

            WinwsOptimizer.Apply(built, zapretRoot, [excludePath]);
            var ctx = $"{file} [YT+DC addons + Opt]";
            var (rc, output) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, built);
            AssertCleanWinws2Output(ctx, rc, output, built);
            if (ExtractWinDivertFilter(output) is { } wf)
                AssertWinDivertFilterCompiles(winDivertDll, ctx, wf);
            runs++;

            // Проверяем вариант с DisableDoubled + DropQuic
            var ytDrop = new YoutubeTune { DisableDoubled = true, DropQuic = true, DropCacheQuicIp = "203.0.113.55" };
            var dcDrop = new DiscordTune { QuicMode = DiscordQuicMode.Drop };
            var dropped = DiscordAddon.Apply(YoutubeAddon.Apply(stripped, ytDrop, zapretRoot, luaProviders), dcDrop, zapretRoot, luaProviders);
            var builtDrop = WinwsCommandLine.Build(dropped, excludeList: excludePath, zapretRoot: zapretRoot).ToList();
            WinwsOptimizer.Apply(builtDrop, zapretRoot, [excludePath]);
            var (rcDrop, outDrop) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, builtDrop);
            AssertCleanWinws2Output($"{file} [DisableDoubled+DropQuic]", rcDrop, outDrop, builtDrop);
            runs++;

            // ProbeLine (без рецепта и с рецептом)
            var probePreset = WinwsCommandLine.ProbeLine(raw, null, zapretRoot);
            Assert.NotNull(probePreset);
            var (rcP1, outP1) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, probePreset!);
            AssertCleanWinws2Output($"{file} [ProbeLine preset]", rcP1, outP1, probePreset!);
            runs++;

            var probeRecipe = WinwsCommandLine.ProbeLine(raw, new OwnDesyncProfile
            {
                Name = "Разрез по имени",
                Steps = RecipeCatalog.Find("multidisorder")!.Steps,
                HostListPath = probeListPath,
            }, zapretRoot);
            Assert.NotNull(probeRecipe);
            var (rcP2, outP2) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, probeRecipe!);
            AssertCleanWinws2Output($"{file} [ProbeLine recipe]", rcP2, outP2, probeRecipe!);
            runs++;
        }

        // TunnelServerDesync: BuildTunnelOnlyLine и BuildProbeLine
        var v14 = reader.Load(Path.Combine(repoRoot, "presets", "Universal V14.txt"));
        var (vpnIpSet, vpnAppList) = TunnelServerDesync.WriteLists(
            [IPAddress.Parse("198.51.100.50"), IPAddress.Parse("2001:db8::50")],
            Path.Combine(workDir, "ts-ips.txt"),
            Path.Combine(workDir, "ts-apps.txt"));
        var tsProfile = new TunnelServerDesyncProfile
        {
            RecipeId = "fake-multidisorder",
            RecipeTitle = "Подделка и разрез по имени",
            Steps = RecipeCatalog.Find("fake-multidisorder")!.Steps,
            Addresses = [IPAddress.Parse("198.51.100.50"), IPAddress.Parse("2001:db8::50")],
            Ports = [443, 8443],
            IpSetPath = vpnIpSet,
            SingBoxAppListPath = vpnAppList,
        };
        var tunnelOnly = TunnelServerDesync.BuildTunnelOnlyLine(v14, tsProfile)!;
        var (rcTs, outTs) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, tunnelOnly);
        AssertCleanWinws2Output("TunnelServerDesync.BuildTunnelOnlyLine", rcTs, outTs, tunnelOnly);
        runs++;

        var tsProbe = TunnelServerDesync.BuildProbeLine(v14, IPAddress.Parse("198.51.100.50"), 443, RecipeCatalog.Find("fake-multidisorder")!);
        var (rcTsp, outTsp) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, tsProbe);
        AssertCleanWinws2Output("TunnelServerDesync.BuildProbeLine", rcTsp, outTsp, tsProbe);
        runs++;

        _output.WriteLine($"winws2 addons + probe + tunnel-server-desync: пройдено {runs} прогонов.");
    }

    // =========================================================================
    // 2. Живой прогон sing-box check и короткий sing-box run по полной матрице
    // =========================================================================

    private static List<ProxyServer> AllProtocolSampleServers() =>
    [
        new ProxyServer
        {
            Tag = "DE-VLESS-Reality",
            Protocol = ProxyProtocol.Vless,
            Host = "198.51.100.11",
            Port = 443,
            Credential = "11111111-2222-3333-4444-555555555555",
            Flow = "xtls-rprx-vision",
            Security = "reality",
            Sni = "www.microsoft.com",
            Fingerprint = "firefox",
            RealityPublicKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            RealityShortId = "01234567",
        },
        new ProxyServer
        {
            Tag = "NL-VLESS-XHTTP",
            Protocol = ProxyProtocol.Vless,
            Host = "node-nl.example.net",
            Port = 8443,
            Credential = "22222222-3333-4444-5555-666666666666",
            Security = "tls",
            Sni = "node-nl.example.net",
            Transport = "xhttp",
            Path = "/xhttp-path",
            HostHeader = "node-nl.example.net",
        },
        new ProxyServer
        {
            Tag = "FI-VLESS-WS",
            Protocol = ProxyProtocol.Vless,
            Host = "198.51.100.12",
            Port = 443,
            Credential = "33333333-4444-5555-6666-777777777777",
            Security = "tls",
            Sni = "ws.example.net",
            Transport = "ws",
            Path = "/ws?ed=2048",
            HostHeader = "ws.example.net",
        },
        new ProxyServer
        {
            Tag = "US-VMess-gRPC",
            Protocol = ProxyProtocol.Vmess,
            Host = "198.51.100.13",
            Port = 443,
            Credential = "44444444-5555-6666-7777-888888888888",
            Security = "tls",
            Sni = "vmess.example.net",
            Transport = "grpc",
            ServiceName = "grpc-svc",
        },
        new ProxyServer
        {
            Tag = "JP-Trojan-HttpUpgrade",
            Protocol = ProxyProtocol.Trojan,
            Host = "198.51.100.14",
            Port = 443,
            Credential = "sample-trojan-pass-only-test",
            Security = "tls",
            Sni = "trojan.example.net",
            Transport = "httpupgrade",
            Path = "/upgrade",
            HostHeader = "trojan.example.net",
        },
        new ProxyServer
        {
            Tag = "SG-SS",
            Protocol = ProxyProtocol.Shadowsocks,
            Host = "198.51.100.15",
            Port = 8388,
            Method = "chacha20-ietf-poly1305",
            Credential = "sample-ss-pass-only-test",
        },
        new ProxyServer
        {
            Tag = "UK-Hysteria2",
            Protocol = ProxyProtocol.Hysteria2,
            Host = "198.51.100.16",
            Port = 443,
            Credential = "sample-hy2-pass-only-test",
            Sni = "hy2.example.net",
            ObfsType = "salamander",
            ObfsPassword = "sample-obfs-only-test",
            HopPorts = "20000:20050,30000:30000",
        },
        new ProxyServer
        {
            Tag = "CA-TUIC",
            Protocol = ProxyProtocol.Tuic,
            Host = "198.51.100.17",
            Port = 443,
            Credential = "55555555-6666-7777-8888-999999999999",
            Password = "sample-tuic-pass-only-test",
            Sni = "tuic.example.net",
            CongestionControl = "bbr",
            UdpRelayMode = "native",
        },
        new ProxyServer
        {
            Tag = "FR-AnyTLS",
            Protocol = ProxyProtocol.AnyTls,
            Host = "198.51.100.18",
            Port = 443,
            Credential = "sample-anytls-pass-only-test",
            Sni = "anytls.example.net",
        },
        new ProxyServer
        {
            Tag = "PL-SOCKS5",
            Protocol = ProxyProtocol.Socks,
            Host = "198.51.100.19",
            Port = 1080,
            Credential = string.Empty,
            SocksVersion = "5",
        },
        new ProxyServer
        {
            Tag = "CZ-HTTP",
            Protocol = ProxyProtocol.Http,
            Host = "198.51.100.20",
            Port = 8080,
            Credential = string.Empty,
        },
    ];

    private static ProxyServer SampleWireGuard(string tag = "WG-EU", string host = "wg.example.net", bool withAmnezia = false) => new()
    {
        Tag = tag,
        Protocol = ProxyProtocol.Wireguard,
        Host = host,
        Port = 51820,
        Credential = "cGVyc29uYWwtcHJpdmF0ZS1rZXktMzItYnl0ZXM9PT0=",
        PeerPublicKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtMDAwMDA=",
        LocalAddresses = ["172.16.0.2/32", "fd00:1234::2/128"],
        Mtu = 1280,
        AmneziaOptions = withAmnezia ? """{"jc":4,"jmin":40,"jmax":70,"s1":0,"s2":0,"h1":1,"h2":2,"h3":3,"h4":4}""" : null,
    };

    private static ProxyServer SampleWarpMasque() => new()
    {
        Tag = "WARP",
        Protocol = ProxyProtocol.Masque,
        Host = "engage.cloudflareclient.com",
        Port = 443,
        Credential = string.Empty,
    };

    private static RuleSet BuildRichRuleSet(OperatingMode mode, IReadOnlyList<string>? bigListDomains = null)
    {
        var rules = new List<RoutingRule>();

        var bigHostList = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = "config/lists/russia-blacklist.txt",
            Mode = mode == OperatingMode.Selective ? RoutingMode.Proxy : RoutingMode.Desync,
        };
        bigHostList.LoadHostList(bigListDomains ?? Enumerable.Range(1, 300).Select(i => $"blocked{i}.example.ru").ToList());
        rules.Add(bigHostList);

        var mixedHostList = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = "config/lists/mixed.txt",
            Mode = RoutingMode.Proxy,
            Server = "pool:eu",
            Dns = "tunnel",
        };
        mixedHostList.LoadHostList(["*.sub.example.org", ".leadingdot.org", "*cdn*.glob.org", "host?1.glob.org", "plain.org"]);
        mixedHostList.LoadHostListAddresses(["198.51.100.128/25", "2001:db8:2::/48"]);
        rules.Add(mixedHostList);

        var ipSetRule = new RoutingRule
        {
            Match = MatchKind.IpSet,
            Value = "config/lists/ipset-telegram.txt",
            Mode = RoutingMode.Proxy,
            Server = "pool:us",
        };
        ipSetRule.LoadIpSet(["149.154.160.0/20", "2001:67c:4e8::/48"]);
        rules.Add(ipSetRule);

        rules.AddRange(
        [
            new RoutingRule { Match = MatchKind.Process, Value = @"C:\Program Files (x86)\My App (Test)\Мой Клиент.exe", Mode = RoutingMode.Direct },
            new RoutingRule { Match = MatchKind.Process, Value = "game.exe", Mode = RoutingMode.Desync },
            new RoutingRule { Match = MatchKind.Process, Value = "vpn-app.exe", Mode = RoutingMode.Proxy, Server = "pool:eu" },
            new RoutingRule { Match = MatchKind.Domain, Value = "exact.example.com", Mode = RoutingMode.Proxy, Server = "pool:eu", Dns = "prof-dot" },
            new RoutingRule { Match = MatchKind.Domain, Value = "*.suffix.example.com", Mode = RoutingMode.Direct, Dns = "direct" },
            new RoutingRule { Match = MatchKind.Domain, Value = "*shard?*.example.net", Mode = RoutingMode.Proxy, Dns = "direct:1.1.1.1" },
            new RoutingRule { Match = MatchKind.Domain, Value = "has#hash.example.net", Mode = RoutingMode.Proxy },
            new RoutingRule { Match = MatchKind.Domain, Value = "router-only.example.com", Mode = RoutingMode.Direct, Dns = "router" },
            new RoutingRule { Match = MatchKind.Domain, Value = "custom-tun.example.com", Mode = RoutingMode.Proxy, Dns = "tunnel:dns.google" },
            new RoutingRule { Match = MatchKind.Domain, Value = "doh-prof.example.com", Mode = RoutingMode.Direct, Dns = "prof-doh-dom" },
            new RoutingRule { Match = MatchKind.Domain, Value = "udp-prof.example.com", Mode = RoutingMode.Direct, Dns = "prof-udp" },
            new RoutingRule { Match = MatchKind.Domain, Value = "tcp-prof.example.com", Mode = RoutingMode.Direct, Dns = "prof-tcp" },
            new RoutingRule { Match = MatchKind.Domain, Value = "empty-pool.example.com", Mode = RoutingMode.Proxy, Server = "pool:missing" },
            new RoutingRule { Match = MatchKind.Ip, Value = "203.0.113.7", Mode = RoutingMode.Proxy, Server = "pool:us" },
            new RoutingRule { Match = MatchKind.Ip, Value = "2001:db8:99::1", Mode = RoutingMode.Direct },
            new RoutingRule { Match = MatchKind.Domain, Value = "*.ru", Mode = RoutingMode.Direct },
            new RoutingRule { Match = MatchKind.Domain, Value = "disabled.example.com", Mode = RoutingMode.Proxy, Enabled = false },
            new RoutingRule { Match = MatchKind.Domain, Value = "off.example.com", Mode = RoutingMode.Proxy, Off = true },
        ]);

        return new RuleSet
        {
            Operating = mode,
            DefaultMode = mode is OperatingMode.ProxyAll or OperatingMode.ProxyStrict ? RoutingMode.Proxy : RoutingMode.Desync,
            Rules = rules,
        };
    }

    private static List<ServerPool> SamplePools() =>
    [
        new ServerPool("eu", "Европа", ["DE-VLESS-Reality", "NL-VLESS-XHTTP", "FI-VLESS-WS"], Preferred: "de-vless-reality"),
        new ServerPool("us", "США", ["US-VMess-gRPC", "CA-TUIC"]),
        new ServerPool("empty", "Пустой", ["NoSuchServer"]),
    ];

    private static List<DnsProfile> SampleDnsProfiles() =>
    [
        new DnsProfile { Id = "prof-dot", Name = "Quad9 DoT", Server = "9.9.9.9", Type = "tls", ServerName = "dns.quad9.net", ViaTunnel = true },
        new DnsProfile { Id = "prof-doh-dom", Name = "Google DoH Domain", Server = "dns.google", Type = "https", Path = "/dns-query", ViaTunnel = false },
        new DnsProfile { Id = "prof-udp", Name = "Cloudflare UDP", Server = "1.1.1.1", Type = "udp", Port = 53, ViaTunnel = false },
        new DnsProfile { Id = "prof-tcp", Name = "Google TCP", Server = "8.8.4.4", Type = "tcp", Port = 53, ViaTunnel = true },
    ];

    private static string ApplySampleAdBlockHook(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var route = root["route"]!.AsObject();
        var dns = root["dns"]!.AsObject();

        var ruleSets = route["rule_set"] as JsonArray ?? new JsonArray();
        route["rule_set"] = ruleSets;
        ruleSets.Add(new JsonObject
        {
            ["tag"] = "adblock-test",
            ["type"] = "inline",
            ["rules"] = new JsonArray
            {
                new JsonObject { ["domain_suffix"] = new JsonArray { "ads.example.test", "tracker.example.test" } },
            },
        });

        var dnsRules = dns["rules"]!.AsArray();
        dnsRules.Insert(0, new JsonObject
        {
            ["rule_set"] = new JsonArray { "adblock-test" },
            ["action"] = "predefined",
            ["rcode"] = "NXDOMAIN",
        });

        var routeRules = route["rules"]!.AsArray();
        routeRules.Add(new JsonObject
        {
            ["rule_set"] = new JsonArray { "adblock-test" },
            ["action"] = "reject",
        });

        return root.ToJsonString();
    }

    [Fact]
    public void SingBox_Check_And_Run_FullMatrix_AllModes_DnsProtocols_Pools_Ipv6_AdBlock_WireGuard_Warp()
    {
        var singBoxExe = FindSingBoxExe();
        if (singBoxExe is null)
        {
            _output.WriteLine("sing-box.exe не найден — матричный прогон пропущен.");
            return;
        }

        var compiler = new SingBoxConfigCompiler();
        var allServers = AllProtocolSampleServers();
        var pools = SamplePools();
        var dnsProfiles = SampleDnsProfiles();
        var keys = new EngineKeys("test-clash-secret-only", "test-health-user", "test-health-pass");

        var scenarios = new List<(string Name, Func<bool, string> BuildJson, bool AlsoRun)>
        {
            // 1. Desync (DNS-only engine, no servers)
            ("Desync_DnsEngine_DoH_PerRuleDns", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.DesyncOnly), [], new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Direct,
                    DnsServer = "8.8.4.4",
                    DnsServerType = "https",
                    DnsServerName = "dns.google",
                    DnsServerAddresses = ["192.168.1.1/32", "8.8.8.8/32"],
                    AllowPlaintextTcpFallback = true,
                    DnsSpare = DnsSpare.For("8.8.4.4"),
                    HandleLocalZones = true,
                    RouteLocalZonesToRouter = false,
                    DnsProfiles = dnsProfiles,
                    AddressOverrides = new Dictionary<string, string> { ["override.example"] = "203.0.113.42" },
                    Keys = keys,
                }).Json, true),

            // 2. Hybrid (Selective) + Split DNS + Pools + IPv6 ON + AdBlock + all protocols
            ("Hybrid_SplitDns_Pools_Ipv6_AdBlock_AllProtocols", useTun =>
                ApplySampleAdBlockHook(compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), allServers, new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    Ipv6 = true,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    HealthInbound = true,
                    HealthPort = GetFreeLoopbackPort(),
                    LocalProxyPort = GetFreeLoopbackPort(),
                    LocalProxyServer = "pool:eu",
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Split,
                    DirectDnsServer = "77.88.8.8",
                    DirectDnsServerType = "https",
                    DirectDnsServerName = "common.dot.dns.yandex.net",
                    TunnelDnsServer = "1.1.1.1",
                    TunnelDnsServerType = "https",
                    TunnelDnsServerName = "cloudflare-dns.com",
                    DesyncDnsViaTunnel = false,
                    AllowPlaintextTcpFallback = true,
                    DnsSpare = DnsSpare.For("77.88.8.8"),
                    DnsServerAddresses = ["8.8.8.8/32", "2001:4860:4860::8888/128"],
                    HandleLocalZones = true,
                    RouteLocalZonesToRouter = false,
                    DnsProfiles = dnsProfiles,
                    Pools = pools,
                    PanelHosts = ["panel.example.net"],
                    PinnedProxyAddresses = ["198.51.100.77/32"],
                    PinnedProxyNames = ["exact.example.com", "unlisted-pin.example.com"],
                    HybridProcessCaptureDomains = ["captured.example.org"],
                    HybridProcessCaptureAddresses = ["203.0.113.200/32"],
                    DirectProcessNames = ["transport-mod.exe"],
                    DirectBypassIps = ["198.51.100.250/32"],
                    DirectBypassDomains = ["relay.mod.example"],
                    TelegramProxy = true,
                    TlsFragment = TlsFragment.Records,
                    RealityMlkem = true,
                    StoreFakeIp = true,
                    LatencyTestInterval = "60m",
                    Keys = keys,
                }).Json), true),

            // 3. HybridProxyOnlyActive (no TUN, LocalProxyPort only)
            ("Hybrid_ProxyOnlyActive_NoTun", _ =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), allServers, new SingBoxOptions
                {
                    UseTun = false,
                    Scope = TunnelScope.ProxyOnly,
                    Ipv6 = false,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    HealthInbound = true,
                    HealthPort = GetFreeLoopbackPort(),
                    LocalProxyPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Split,
                    DesyncDnsViaTunnel = true,
                    Pools = pools,
                    Keys = keys,
                }).Json, true),

            // 4. ProxyAll + FakeIP ON + Split DNS + IPv6 OFF
            ("ProxyAll_FakeIpOn_SplitDns_Ipv4Only", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.ProxyAll), allServers, new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.Everything,
                    Ipv6 = false,
                    FakeIpInFullTunnel = true,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    HealthInbound = true,
                    HealthPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Split,
                    DirectDnsServer = "1.1.1.1",
                    DirectDnsServerName = "cloudflare-dns.com",
                    TunnelDnsServer = "8.8.4.4",
                    TunnelDnsServerName = "dns.google",
                    DnsProfiles = dnsProfiles,
                    Pools = pools,
                    PanelHosts = ["sub-panel.example.org"],
                    TlsFragment = TlsFragment.Packets,
                    Keys = keys,
                }).Json, true),

            // 5. ProxyAll + FakeIP OFF + Direct DNS
            ("ProxyAll_FakeIpOff_DirectDns", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.ProxyAll), allServers, new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.Everything,
                    Ipv6 = false,
                    FakeIpInFullTunnel = false,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Direct,
                    DnsServer = "dns.google",
                    DnsServerType = "https",
                    DnsServerName = "dns.google",
                    DnsProfiles = dnsProfiles,
                    Pools = pools,
                    Keys = keys,
                }).Json, true),

            // 6. ProxyStrict + FakeIP ON + Split DNS (must collapse to Tunnel & drop pool-*!)
            ("ProxyStrict_FakeIpOn_SplitToTunnel_NoDanglingPools", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.ProxyStrict), allServers, new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.Everything,
                    Ipv6 = true,
                    FakeIpInFullTunnel = true,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Split,
                    DirectDnsServer = "1.1.1.1",
                    TunnelDnsServer = "dns.google",
                    TunnelDnsServerType = "https",
                    TunnelDnsServerName = "dns.google",
                    Pools = pools,
                    PinnedProxyAddresses = ["198.51.100.77/32"],
                    PinnedProxyNames = ["exact.example.com"],
                    Keys = keys,
                }).Json, true),

            // 7. ProxyStrict + FakeIP OFF + Tunnel DNS
            ("ProxyStrict_FakeIpOff_TunnelDns", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.ProxyStrict), allServers, new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.Everything,
                    Ipv6 = false,
                    FakeIpInFullTunnel = false,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Tunnel,
                    TunnelDnsServer = "1.1.1.1",
                    TunnelDnsServerType = "https",
                    TunnelDnsServerName = "cloudflare-dns.com",
                    Pools = pools,
                    Keys = keys,
                }).Json, true),

            // 8. DNS protocols: DoT (tls), DoQ (quic), H3 (h3)
            ("DnsProtocol_DoT_Tls_Direct", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), allServers.Take(2).ToList(), new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Direct,
                    DirectDnsServer = "9.9.9.9",
                    DirectDnsServerType = "tls",
                    DirectDnsServerName = "dns.quad9.net",
                    DirectDnsServerPort = 853,
                    Keys = keys,
                }).Json, true),

            ("DnsProtocol_DoQ_Quic_Split", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), allServers.Take(2).ToList(), new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Split,
                    DirectDnsServer = "94.140.14.14",
                    DirectDnsServerType = "quic",
                    DirectDnsServerName = "dns.adguard-dns.com",
                    DirectDnsServerPort = 853,
                    TunnelDnsServer = "dns.adguard-dns.com",
                    TunnelDnsServerType = "quic",
                    TunnelDnsServerName = "dns.adguard-dns.com",
                    Keys = keys,
                }).Json, true),

            ("DnsProtocol_H3_DirectAndTunnel", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), allServers.Take(2).ToList(), new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Split,
                    DirectDnsServer = "1.1.1.1",
                    DirectDnsServerType = "h3",
                    DirectDnsServerName = "cloudflare-dns.com",
                    TunnelDnsServer = "dns.google",
                    TunnelDnsServerType = "h3",
                    TunnelDnsServerName = "dns.google",
                    TunnelDnsServerPath = "/dns-query",
                    Keys = keys,
                }).Json, true),

            // 9. LocalDnsProxy (localhost -> 127.0.0.1) & DnsCrypt & RouterDns & Legacy DnsViaAuto
            ("Dns_LocalDnsProxy_Localhost", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), allServers.Take(2).ToList(), new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    LocalDnsProxy = true,
                    DnsServer = "localhost",
                    DnsServerType = "udp",
                    DnsServerPort = 5353,
                    Keys = keys,
                }).Json, true),

            ("Dns_DnsCrypt", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), allServers.Take(2).ToList(), new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsCrypt = true,
                    DnsServer = DnsCrypt.Address,
                    DnsServerType = "udp",
                    DnsServerPort = DnsCrypt.Port,
                    Keys = keys,
                }).Json, true),

            ("Dns_RouterDns_CheckOnly", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.ProxyAll), allServers.Take(2).ToList(), new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.Everything,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    RouterDns = true,
                    RouterDnsInterface = "Ethernet",
                    DnsServer = "192.168.1.1",
                    DnsServerType = "udp",
                    Keys = keys,
                }).Json, false),

            ("Dns_LegacyViaAuto_TcpAndSpare", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), allServers.Take(2).ToList(), new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsViaAuto = true,
                    DnsTcpFallback = true,
                    DnsServer = "8.8.4.4",
                    DnsServerType = "https",
                    DnsServerName = "dns.google",
                    DnsSpare = DnsSpare.For("8.8.4.4"),
                    Keys = keys,
                }).Json, true),

            // 10. WireGuard (domain + AmneziaWG) + IPv4 & IPv6 + WARP (MASQUE)
            ("WireGuard_AmneziaWG_DomainEndpoint_Ipv6On", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), [SampleWireGuard("AWG-1", "wg.example.net", withAmnezia: true)], new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    Ipv6 = true,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Split,
                    Keys = keys,
                }).Json, true),

            ("WireGuard_Ipv4Only_ResolveStrategy", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.ProxyAll), [SampleWireGuard("WG-IP", "198.51.100.70")], new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.Everything,
                    Ipv6 = false,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Direct,
                    Keys = keys,
                }).Json, true),

            ("Warp_Masque_Http2", useTun =>
                compiler.Compile(BuildRichRuleSet(OperatingMode.Selective), [SampleWarpMasque()], new SingBoxOptions
                {
                    UseTun = useTun,
                    Scope = TunnelScope.ProxyOnly,
                    Ipv6 = true,
                    ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                    LocalListenPort = GetFreeLoopbackPort(),
                    CachePath = Path.Combine(_tempRoot, $"cache-{Guid.NewGuid():N}.db"),
                    DnsMode = DnsMode.Split,
                    Keys = keys,
                }).Json, false), // MASQUE пытается регистрироваться в сети при run — проверяем через check
        };

        int checkedCount = 0;
        int ranCount = 0;

        foreach (var (name, buildJson, alsoRun) in scenarios)
        {
            var caseDir = Path.Combine(_tempRoot, "sb-" + name + "-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(caseDir);

            try
            {
                // 1) sing-box check с боевым TUN-конфигом (UseTun = true)
                var tunJson = buildJson(true);
                var tunPath = Path.Combine(caseDir, "tun.json");
                SingBoxConfigCompiler.WriteToFile(tunPath, tunJson);
                var (okCheck, checkOut) = RunSingBoxCheck(singBoxExe, tunPath);
                Assert.True(okCheck, $"sing-box check FAILED [{name}]:\n{checkOut}");
                checkedCount++;

                // 2) короткий живой sing-box run без TUN со сдвинутыми локальными портами
                if (alsoRun)
                {
                    var noTunJson = buildJson(false);
                    var noTunPath = Path.Combine(caseDir, "run.json");
                    SingBoxConfigCompiler.WriteToFile(noTunPath, noTunJson);

                    var (okCheckRun, checkRunOut) = RunSingBoxCheck(singBoxExe, noTunPath);
                    Assert.True(okCheckRun, $"sing-box check (no-tun) FAILED [{name}]:\n{checkRunOut}");

                    var (okRun, runOut) = RunSingBoxBriefStart(singBoxExe, noTunPath, caseDir);
                    Assert.True(okRun, $"sing-box run FAILED [{name}]:\n{runOut}");
                    ranCount++;
                }
            }
            finally
            {
                TryDeleteDirectory(caseDir);
            }
        }

        // Также прогоняем реальный config/rules.yaml (+ russia-blacklist.txt) в Hybrid и ProxyAll!
        var repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            var baseRules = RuleSetLoader.LoadFromFile(Path.Combine(repoRoot, "config", "rules.yaml")).RuleSet;
            var expandProblems = RuleSetExpander.Expand(baseRules, repoRoot);
            Assert.Empty(expandProblems);

            foreach (var mode in new[] { OperatingMode.Selective, OperatingMode.ProxyAll })
            {
                var modeRules = baseRules with
                {
                    Operating = mode,
                    DefaultMode = mode == OperatingMode.ProxyAll ? RoutingMode.Proxy : baseRules.DefaultMode,
                };

                var caseDir = Path.Combine(_tempRoot, $"sb-real-rules-{mode}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(caseDir);

                try
                {
                    var jsonTun = compiler.Compile(modeRules, allServers.Take(4).ToList(), new SingBoxOptions
                    {
                        UseTun = true,
                        Scope = mode == OperatingMode.Selective ? TunnelScope.ProxyOnly : TunnelScope.Everything,
                        ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                        CachePath = Path.Combine(caseDir, "cache.db"),
                        DnsMode = DnsMode.Split,
                        DnsServerAddresses = ["8.8.8.8/32"],
                        Keys = keys,
                    }).Json;

                    var tunPath = Path.Combine(caseDir, "tun.json");
                    SingBoxConfigCompiler.WriteToFile(tunPath, jsonTun);
                    var (okC, outC) = RunSingBoxCheck(singBoxExe, tunPath);
                    Assert.True(okC, $"sing-box check (real rules.yaml, {mode}) FAILED:\n{outC}");
                    checkedCount++;

                    var jsonRun = compiler.Compile(modeRules, allServers.Take(4).ToList(), new SingBoxOptions
                    {
                        UseTun = false,
                        Scope = mode == OperatingMode.Selective ? TunnelScope.ProxyOnly : TunnelScope.Everything,
                        ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
                        LocalListenPort = GetFreeLoopbackPort(),
                        CachePath = Path.Combine(caseDir, "cache-run.db"),
                        DnsMode = DnsMode.Split,
                        Keys = keys,
                    }).Json;

                    var runPath = Path.Combine(caseDir, "run.json");
                    SingBoxConfigCompiler.WriteToFile(runPath, jsonRun);
                    var (okR, outR) = RunSingBoxBriefStart(singBoxExe, runPath, caseDir);
                    Assert.True(okR, $"sing-box run (real rules.yaml, {mode}) FAILED:\n{outR}");
                    ranCount++;
                }
                finally
                {
                    TryDeleteDirectory(caseDir);
                }
            }
        }

        _output.WriteLine($"sing-box: check={checkedCount}, live run (no TUN)={ranCount} — все пройдены.");
    }

    // =========================================================================
    // 3. Регрессионные тесты багов, найденных при кросс-аудите Волны 3
    // =========================================================================

    [Fact]
    public void FakeChoice_DoesNotEmitDuplicateBlob_WhenSameOrHexBlobAlreadyDeclared_AndPassesWinws2DryRun()
    {
        var args = new List<string>
        {
            "--wf-tcp-out=443",
            "--wf-udp-out=443",
            "--lua-init=@lua/zapret-lib.lua",
            "--lua-init=@lua/zapret-antidpi.lua",
            "--blob=nz_fake_stun2:@bin/stun2.bin",
            "--blob=nz_fake_stun:0x00112233",
            "--name=Voice",
            "--filter-udp=443",
            "--lua-desync=fake:blob=fake_default_udp:repeats=2",
            "--lua-desync=fake:blob=fake_default_udp:repeats=3",
        };

        int replaced = FakeChoice.Apply(args, "TestPreset",
        [
            new FakeSwap("TestPreset", "Voice", 0, "stun2.bin"),
            new FakeSwap("TestPreset", "Voice", 1, "stun.bin"),
        ]);

        Assert.Equal(2, replaced);
        // nz_fake_stun2 уже объявлен для того же stun2.bin — дубля быть не должно!
        Assert.Equal(1, args.Count(a => a.StartsWith("--blob=nz_fake_stun2:", StringComparison.OrdinalIgnoreCase)));
        // nz_fake_stun занят hex-блобом — для stun.bin должен выделиться суффикс nz_fake_stun_2.
        Assert.Contains("--blob=nz_fake_stun_2:@bin/stun.bin", args);
        Assert.Contains("--lua-desync=fake:blob=nz_fake_stun2:repeats=2", args);
        Assert.Contains("--lua-desync=fake:blob=nz_fake_stun_2:repeats=3", args);

        var winws2Exe = FindWinws2Exe();
        var repoRoot = FindRepoRoot();
        if (winws2Exe is not null && repoRoot is not null)
        {
            var winDivertDir = Path.Combine(repoRoot, "vendor", "zapret-gui", "exe");
            var zapretRoot = StageZapretRoot(repoRoot);
            var (rc, output) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, args);
            AssertCleanWinws2Output("FakeChoice duplicate/hex blob guard", rc, output, args);
        }
    }

    [Fact]
    public void YoutubeAndDiscordAddons_UpsertBlobAlias_WithoutDuplicateBlobCrash()
    {
        var basePreset = new ZapretPreset
        {
            Name = "Custom",
            FilePath = "custom.txt",
            GlobalArguments =
            [
                "--wf-tcp-out=443",
                "--wf-udp-out=443",
                "--lua-init=@lua/zapret-lib.lua",
                "--lua-init=@lua/zapret-antidpi.lua",
                "--blob=nz_yt_quic:@bin/quic_initial_www_google_com.bin",
                "--blob=nz_dt_voice:@bin/stun.bin",
            ],
            Sections =
            [
                new ZapretSection
                {
                    Name = "youtube.com (QUIC)",
                    HostListPaths = ["lists/googlevideo.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["fake:blob=nz_yt_quic:repeats=4"],
                    RawArguments =
                    [
                        "--name=youtube.com (QUIC)",
                        "--filter-udp=443",
                        "--hostlist=lists/googlevideo.txt",
                        "--lua-desync=fake:blob=nz_yt_quic:repeats=4",
                    ],
                },
                new ZapretSection
                {
                    Name = "Голосовые звонки/чаты",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["fake:blob=nz_dt_voice:repeats=4"],
                    RawArguments =
                    [
                        "--name=Голосовые звонки/чаты",
                        "--filter-l7=stun,discord",
                        "--lua-desync=fake:blob=nz_dt_voice:repeats=4",
                    ],
                },
            ],
        };

        var updated = YoutubeAddon.Apply(basePreset, new YoutubeTune { QuicFakeBlob = "quic_initial_vk_com.bin" });
        updated = DiscordAddon.Apply(updated, new DiscordTune { VoiceFakeBlob = "stun2.bin" });

        Assert.Single(updated.GlobalArguments, a => a.StartsWith("--blob=nz_yt_quic:", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("--blob=nz_yt_quic:@bin/quic_initial_vk_com.bin", updated.GlobalArguments);
        Assert.Single(updated.GlobalArguments, a => a.StartsWith("--blob=nz_dt_voice:", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("--blob=nz_dt_voice:@bin/stun2.bin", updated.GlobalArguments);

        var winws2Exe = FindWinws2Exe();
        var repoRoot = FindRepoRoot();
        if (winws2Exe is not null && repoRoot is not null)
        {
            var winDivertDir = Path.Combine(repoRoot, "vendor", "zapret-gui", "exe");
            var zapretRoot = StageZapretRoot(repoRoot);
            // У basePreset нет первого профиля в GlobalArguments — собираем со щитом, чтобы не было пустого профиля #0.
            var shield = WinwsCommandLine.WriteExcludeList(["vk.ru"], Path.Combine(_tempRoot, "addon-shield.txt"));
            var built = WinwsCommandLine.Build(updated, excludeList: shield, zapretRoot: zapretRoot).ToList();
            var (rc, output) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, built);
            AssertCleanWinws2Output("Addons blob upsert guard", rc, output, built);
        }
    }

    [Fact]
    public void WinwsOptimizer_AddressListReader_And_TunnelCapture_RejectShorthandIpv4AndScopeIds()
    {
        var ipDir = Path.Combine(_tempRoot, "lists");
        Directory.CreateDirectory(ipDir);

        // Файл с сокращённым IPv4 «42» и «1.2.3» не должен инлайниться в --ipset-ip=,
        // иначе winws2 отвергает запись «bad ip or subnet : 42» и оставляет ipset пустым.
        var badIpset = Path.Combine(ipDir, "bad-short.txt");
        File.WriteAllLines(badIpset, ["42", "1.2.3", "198.51.100.1"]);

        var args = new List<string>
        {
            "--wf-tcp-out=443",
            "--new",
            "--name=test",
            "--filter-tcp=443",
            "--ipset=lists/bad-short.txt",
            "--lua-desync=pass",
        };

        WinwsOptimizer.Apply(args, _tempRoot);
        Assert.Contains("--ipset=lists/bad-short.txt", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--ipset-ip=", StringComparison.OrdinalIgnoreCase));

        // AddressListReader: отсекает сокращённые IPv4, IPv6 scope ID (%12) и нестрогие префиксы (/+24).
        var expanded = AddressListReader.Expand(
            ["42", "1.2.3", "fe80::1%12", "198.51.100.0/+24", "198.51.100.10", "203.0.113.0/24"],
            null,
            out var problems);
        Assert.Equal(["198.51.100.10/32", "203.0.113.0/24"], expanded);
        Assert.Equal(4, problems.Count);

        // TunnelCapture: Bounds и Span не принимают сокращённые IPv4.
        Assert.Null(TunnelCapture.Bounds("1/16"));
        Assert.Null(TunnelCapture.Bounds("1.2.3/24"));
        Assert.Empty(TunnelCapture.Ranges(["42", "1.2", "1.2.3/24"]));
        Assert.Single(TunnelCapture.Ranges(["198.51.100.0/24"]));
    }

    [Fact]
    public void SingBoxCompiler_NormalizesHysteria2HopPorts_And_HandlesDomainDnsSpare()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Desync,
            Rules = [new RoutingRule { Match = MatchKind.Domain, Value = "blocked.example", Mode = RoutingMode.Proxy }],
        };

        var hy2Raw = new ProxyServer
        {
            Tag = "HY2-RawHop",
            Protocol = ProxyProtocol.Hysteria2,
            Host = "198.51.100.30",
            Port = 443,
            Credential = "sample-hy2-pass",
            Sni = "hy2.example.net",
            HopPorts = "20000-20050, 30000",
        };
        var hy2Garbage = new ProxyServer
        {
            Tag = "HY2-BadHop",
            Protocol = ProxyProtocol.Hysteria2,
            Host = "198.51.100.31",
            Port = 443,
            Credential = "sample-hy2-pass",
            Sni = "hy2b.example.net",
            HopPorts = "not-a-port-range",
        };

        var domainSpare = new DnsProvider("CustomDomainSpare", [], TlsAddress: "dns.quad9.net", TlsName: "dns.quad9.net", DohPath: "/dns-query");

        var compiled = compiler.Compile(ruleSet, [hy2Raw, hy2Garbage], new SingBoxOptions
        {
            UseTun = false,
            Scope = TunnelScope.ProxyOnly,
            ClashApiListen = $"127.0.0.1:{GetFreeLoopbackPort()}",
            LocalListenPort = GetFreeLoopbackPort(),
            CachePath = Path.Combine(_tempRoot, "hop-cache.db"),
            DnsMode = DnsMode.Direct,
            DnsServer = "1.1.1.1",
            DnsServerType = "https",
            DnsServerName = "cloudflare-dns.com",
            DnsSpare = domainSpare,
        });

        var doc = JsonNode.Parse(compiled.Json)!;
        var outbounds = doc["outbounds"]!.AsArray();
        var firstHy2 = outbounds.OfType<JsonObject>().Single(o => (string?)o["tag"] == "HY2-RawHop");
        var ports = firstHy2["server_ports"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["20000:20050", "30000:30000"], ports);

        var secondHy2 = outbounds.OfType<JsonObject>().Single(o => (string?)o["tag"] == "HY2-BadHop");
        Assert.Null(secondHy2["server_ports"]);

        var dnsServers = doc["dns"]!["servers"]!.AsArray().OfType<JsonObject>().ToList();
        var spareNode = dnsServers.Single(s => (string?)s["tag"] == SingBoxOptions.DnsSpareTag);
        Assert.Equal("bootstrap", (string?)spareNode["domain_resolver"]);
        Assert.Contains(dnsServers, s => (string?)s["tag"] == "bootstrap");

        var singBoxExe = FindSingBoxExe();
        if (singBoxExe is not null)
        {
            var cfgPath = Path.Combine(_tempRoot, "hop-and-spare.json");
            SingBoxConfigCompiler.WriteToFile(cfgPath, compiled.Json);
            var (ok, outText) = RunSingBoxCheck(singBoxExe, cfgPath);
            Assert.True(ok, "sing-box check failed: " + outText);
        }
    }

    [Fact]
    public void DnsPath_LiveRouterDns_ClassifiesAsRouter_And_DnsSurvey_ByAddress_TrimsInput()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Desync,
            Rules = [new RoutingRule { Match = MatchKind.Domain, Value = "ya.ru", Mode = RoutingMode.Direct }],
        };

        var json = compiler.Compile(ruleSet, AllProtocolSampleServers().Take(1).ToList(), new SingBoxOptions
        {
            UseTun = true,
            Scope = TunnelScope.ProxyOnly,
            RouterDns = true,
            RouterDnsInterface = "Wi-Fi",
            DnsServer = "192.168.1.1",
            DnsServerType = "udp",
            DnsServerAddresses = ["192.168.1.1/32"],
        }).Json;

        var settings = new AppSettings { UseRouterDns = true, RouterDnsAddress = "192.168.1.1" };
        var live = DnsPath.Analyze(
            "ya.ru",
            settings,
            new RuleDecision { Mode = RoutingMode.Direct, Rule = ruleSet.Rules[0] },
            engineConfig: JsonNode.Parse(json),
            tunnelRunning: true,
            systemResolvers: ["192.168.1.1/32"]);

        Assert.Equal(DnsResolutionKind.Router, live.Kind);
        Assert.True(live.FromLiveConfig);
        Assert.Contains("192.168.1.1", live.ResolverLabel);

        // DnsSurvey.ByAddress должен принимать пробелы и скобки вокруг адреса, как DnsPath.ProviderName.
        Assert.Equal("Cloudflare", DnsSurvey.ByAddress(" 1.1.1.1 ")?.Name);
        Assert.Equal("Google", DnsSurvey.ByAddress("[8.8.4.4]")?.Name);
    }

    [Fact]
    public void ShippedPresets_Lists_And_RulesYaml_PassIntegrityChecks()
    {
        var repoRoot = FindRepoRoot();
        if (repoRoot is null)
            return;

        // 1. Все 21 пресет в presets/ без UTF-8 BOM, без битых ссылок на списки/блобы/lua.
        var staged = StageZapretRoot(repoRoot);
        var reader = new PresetReader();
        var presetFiles = Directory.GetFiles(Path.Combine(repoRoot, "presets"), "*.txt");
        Assert.True(presetFiles.Length >= 21);

        foreach (var file in presetFiles)
        {
            var raw = File.ReadAllBytes(file);
            Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF,
                $"{Path.GetFileName(file)} содержит UTF-8 BOM");

            var preset = reader.Load(file);
            var missing = WinwsCommandLine.FindMissingFiles(preset, staged);
            Assert.True(missing.Count == 0, $"{preset.Name}: отсутствуют списки {string.Join(", ", missing)}");
        }

        // 2. config/rules.yaml без UTF-8 BOM и полностью разворачивается без ошибок.
        var rulesPath = Path.Combine(repoRoot, "config", "rules.yaml");
        var rulesBytes = File.ReadAllBytes(rulesPath);
        Assert.False(rulesBytes.Length >= 3 && rulesBytes[0] == 0xEF && rulesBytes[1] == 0xBB && rulesBytes[2] == 0xBF);
        var loaded = RuleSetLoader.LoadFromFile(rulesPath);
        Assert.Empty(RuleSetExpander.Expand(loaded.RuleSet, repoRoot));

        // 3. Все списки config/lists/*.txt без UTF-8 BOM и без невалидных IP/CIDR в адресных списках.
        foreach (var listFile in Directory.GetFiles(Path.Combine(repoRoot, "config", "lists"), "*.txt"))
        {
            var bytes = File.ReadAllBytes(listFile);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                $"{Path.GetFileName(listFile)} содержит UTF-8 BOM");

            var fn = Path.GetFileName(listFile);
            bool isIpList = fn.StartsWith("ipset-", StringComparison.OrdinalIgnoreCase)
                || fn.EndsWith("-net.txt", StringComparison.OrdinalIgnoreCase)
                || fn.EndsWith("-network.txt", StringComparison.OrdinalIgnoreCase)
                || fn.EndsWith("-ip.txt", StringComparison.OrdinalIgnoreCase);

            if (isIpList)
            {
                var expanded = AddressListReader.Expand([listFile], null, out var problems);
                Assert.True(problems.Count == 0, $"{fn}: проблемы разбора {string.Join("; ", problems)}");
                Assert.NotEmpty(expanded);
            }
        }
    }

    [Fact]
    public void SmallWindowProbeLine_PassesWinws2DryRunAndWinDivertCompile()
    {
        var repoRoot = FindRepoRoot();
        var winws2Exe = FindWinws2Exe();
        if (repoRoot is null || winws2Exe is null)
            return;

        var staged = StageZapretRoot(repoRoot);
        var winDivertDir = Path.Combine(repoRoot, "vendor", "zapret-gui", "exe");
        var winDivertDll = Path.Combine(winDivertDir, "WinDivert.dll");
        var presetPath = Path.Combine(repoRoot, "presets", "Universal V15.txt");
        if (!File.Exists(presetPath))
            presetPath = Directory.GetFiles(Path.Combine(repoRoot, "presets"), "*.txt").First();

        var preset = new PresetReader().Load(presetPath);
        var args = WinwsCommandLine.SmallWindowProbeLine(preset, IPAddress.Parse("173.194.164.241"), staged);
        Assert.NotNull(args);

        var (exitCode, output) = RunWinws2DryRun(winws2Exe, winDivertDir, staged, args!);
        AssertCleanWinws2Output("SmallWindowProbeLine", exitCode, output, args!);

        var filter = ExtractWinDivertFilter(output);
        Assert.False(string.IsNullOrWhiteSpace(filter), "SmallWindowProbeLine: не найден windivert filter в выводе --dry-run");
        Assert.Contains("39100", filter!, StringComparison.Ordinal);
        AssertWinDivertFilterCompiles(winDivertDll, "SmallWindowProbeLine", filter!);
        _output.WriteLine($"SmallWindowProbeLine --dry-run OK ({args!.Count} args, filter {filter!.Length} chars)");
    }
}
