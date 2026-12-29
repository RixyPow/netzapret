using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Core.Updates;
using NetZapret.ModApi;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Mods;

internal sealed partial class ModAutomationHost
{
    private static readonly Regex HostsBackupNamePattern = new(
        @"^hosts\.netzapret-\d{8}-\d{6}(-\d+)?\.bak$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SupportReportNamePattern = new(
        @"^netzapret-report-[A-Za-z0-9._-]+\.zip$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Переопределение URL приёмника отчётов для модульных тестов.</summary>
    internal string? ReportEndpointOverride { get; set; }

    /// <summary>Переопределение каталога отчётов для модульных тестов.</summary>
    internal string? ReportsDirectoryOverride { get; set; }

    // -------------------------------------------------------------------------
    // Свои DNS-резолверы и DoH-посредники
    // -------------------------------------------------------------------------

    public IReadOnlyList<ModCustomDnsInfo> ListCustomDns() =>
        CustomDns.Load()
            .Select(p => new ModCustomDnsInfo(
                p.Name,
                p.Udp.Count > 0 ? p.Udp[0] : (p.TlsAddress ?? string.Empty),
                p.Udp.Count > 1 ? p.Udp[1] : null,
                p.TlsName,
                p.DohPath,
                p.Intermediary,
                p.Note))
            .ToList();

    public async Task<ModActionResult> SaveCustomDnsAsync(
        string? name,
        string? address,
        string? secondary = null,
        string? dohName = null,
        string? dohPath = null,
        bool intermediary = false,
        CancellationToken cancellationToken = default)
    {
        DnsProvider? provider;
        string? problem;

        if (intermediary && string.IsNullOrWhiteSpace(address))
        {
            (provider, problem) = await CustomDns
                .BuildIntermediaryAsync(name, dohName, address: null, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            (provider, problem) = CustomDns.Build(name, address, dohName, dohPath, secondary, intermediary);
        }

        if (provider is null)
            return new ModActionResult(false, problem ?? "Не удалось разобрать параметры DNS-резолвера.");

        CustomDns.Save(provider);
        _log($"сохранён свой DNS «{provider.Name}» ({provider.Udp[0]}, intermediary={provider.Intermediary})");
        return new ModActionResult(
            true,
            $"Свой DNS «{provider.Name}» ({provider.Udp[0]}"
            + (provider.TlsName is not null ? $", DoH {provider.TlsName}{provider.DohPath}" : string.Empty)
            + (provider.Intermediary ? ", посредник для пинов" : string.Empty)
            + ") сохранён.",
            NeedsRestart: false);
    }

    public ModActionResult RemoveCustomDns(string address)
    {
        var trimmed = address?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return new ModActionResult(false, "Не указан первичный IP-адрес удаляемого DNS-резолвера.");

        if (!CustomDns.Remove(trimmed))
            return new ModActionResult(false, $"Свой DNS с адресом «{trimmed}» не найден в config/dns.user.json.");

        _log($"удалён свой DNS ({trimmed})");
        return new ModActionResult(true, $"Свой DNS «{trimmed}» удалён.", NeedsRestart: false);
    }

    // -------------------------------------------------------------------------
    // Бекапы hosts
    // -------------------------------------------------------------------------

    public IReadOnlyList<ModHostsBackupInfo> ListHostsBackups()
    {
        var dir = Path.GetDirectoryName(HostsFile.DefaultPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return [];

        try
        {
            return Directory.EnumerateFiles(dir, "hosts.netzapret-*.bak", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .Where(fi => HostsBackupNamePattern.IsMatch(fi.Name))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .Take(50)
                .Select(fi => new ModHostsBackupInfo(fi.Name, fi.Length, fi.LastWriteTimeUtc))
                .ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    public async Task<ModActionResult> RestoreHostsBackupAsync(
        string fileName,
        CancellationToken cancellationToken = default)
    {
        var cleanName = fileName?.Trim() ?? string.Empty;
        if (!HostsBackupNamePattern.IsMatch(cleanName))
            return new ModActionResult(false, "Некорректное имя файла резервной копии hosts. Ожидается формат hosts.netzapret-ГГГГММДД-ЧЧММСС.bak.");

        var hostsPath = HostsFile.DefaultPath;
        var dir = Path.GetDirectoryName(hostsPath);
        if (string.IsNullOrEmpty(dir))
            return new ModActionResult(false, "Не удалось определить каталог системного файла hosts.");

        var sourcePath = Path.Combine(dir, cleanName);
        if (!File.Exists(sourcePath))
            return new ModActionResult(false, $"Резервная копия «{cleanName}» не найдена.");

        try
        {
            string? safetyBackup = null;
            if (File.Exists(hostsPath))
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                safetyBackup = $"hosts.netzapret-{stamp}.bak";
                var backupPath = Path.Combine(dir, safetyBackup);
                for (int i = 2; File.Exists(backupPath); i++)
                {
                    safetyBackup = $"hosts.netzapret-{stamp}-{i}.bak";
                    backupPath = Path.Combine(dir, safetyBackup);
                }

                File.Copy(hostsPath, backupPath, overwrite: false);
            }

            File.Copy(sourcePath, hostsPath, overwrite: true);
            await HostsEditor.FlushDnsAsync().ConfigureAwait(false);
            _log($"hosts восстановлен из {cleanName} (страховочная копия: {safetyBackup ?? "нет"})");
            return new ModActionResult(
                true,
                $"Файл hosts восстановлен из «{cleanName}»"
                + (safetyBackup is not null ? $" (предыдущее состояние сохранено в «{safetyBackup}»)." : ".")
                + " Кэш DNS сброшен.",
                NeedsRestart: true);
        }
        catch (Exception ex)
        {
            return new ModActionResult(false, "Не удалось восстановить hosts: " + ex.GetBaseException().Message);
        }
    }

    // -------------------------------------------------------------------------
    // Особые маршруты сервисов и расширенный SiteFixer
    // -------------------------------------------------------------------------

    public ModActionResult SetServicePartSpecialRoute(
        string serviceOrList,
        string? partName,
        string special,
        string? pin = null,
        string? recipe = null)
    {
        if (string.IsNullOrWhiteSpace(serviceOrList))
            return new ModActionResult(false, "Не указан сервис или список.");

        var parsedSpecial = RouteSpecials.Parse(special);
        if (parsedSpecial == RouteSpecial.None)
            return new ModActionResult(false, $"Неизвестный особый маршрут «{special}». Доступно: service-pin, relay-pin, tg-proxy.");

        var found = FindServicePart(serviceOrList, partName);
        if (found is null)
            return new ModActionResult(false, $"Сервис/часть «{serviceOrList}» {(partName is null ? "" : $"/ «{partName}» ")}не найдена в каталоге.");

        var match = found.Value.Part.ByAddress ? MatchKind.IpSet : MatchKind.HostList;
        return SetUserRule(new ModSetRuleRequest
        {
            Match = FormatMatchKind(match),
            Value = found.Value.Part.List,
            Mode = FormatRoutingMode(RouteSpecials.ModeOf(parsedSpecial)),
            Special = RouteSpecials.Word(parsedSpecial),
            Pin = pin,
            Recipe = recipe,
            Before = found.Value.Part.Within,
        });
    }

    public async Task<ModSiteFixResult> FixSiteExtendedAsync(
        string? hostOrUrl,
        string? serviceOrList = null,
        bool telegram = false,
        bool apply = false,
        CancellationToken cancellationToken = default)
    {
        if (telegram)
        {
            var tg = await SiteFixer.PickTelegramAsync(null, cancellationToken).ConfigureAwait(false);
            return MapSiteFixResult(tg, applied: false);
        }

        if (string.IsNullOrWhiteSpace(serviceOrList))
            return await FixSiteAsync(hostOrUrl ?? string.Empty, apply, cancellationToken).ConfigureAwait(false);

        var found = FindServicePart(serviceOrList, partName: null);
        if (found is null)
        {
            return new ModSiteFixResult(
                hostOrUrl,
                false,
                null,
                null,
                null,
                null,
                null,
                null,
                false,
                $"Сервис/список «{serviceOrList}» не найден в каталоге.",
                null,
                []);
        }

        var part = found.Value.Part;
        var host = !string.IsNullOrWhiteSpace(hostOrUrl) ? hostOrUrl.Trim() : part.Probe;
        if (string.IsNullOrWhiteSpace(host) && !part.ByAddress)
        {
            var zapretRoot = ZapretPaths.Discover()?.Root;
            host = HostListReader.Read(part.List, zapretRoot, out _)
                .FirstOrDefault(h => !string.IsNullOrWhiteSpace(h) && !h.Contains('*') && h.Contains('.'));
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            return new ModSiteFixResult(
                null,
                false,
                null,
                null,
                null,
                null,
                null,
                null,
                false,
                $"Для части «{found.Value.ServiceName} / {part.Name}» нет домена для пробы — передайте host явно.",
                null,
                []);
        }

        var pick = await SiteFixer
            .PickAsync(host, recipes: !part.ByAddress, null, cancellationToken, list: part.List)
            .ConfigureAwait(false);

        bool applied = false;
        string? appliedMode = null;
        bool needsRestart = pick.NeedsRestart;

        if (apply)
        {
            if (pick.Special != RouteSpecial.None && RouteSpecials.Word(pick.Special) is { } specialWord)
            {
                var r = SetServicePartSpecialRoute(
                    part.List,
                    null,
                    specialWord,
                    pin: pick.PinSource,
                    recipe: pick.RecipeId);
                applied = r.Ok;
                appliedMode = specialWord;
                needsRestart = needsRestart || r.NeedsRestart;
            }
            else if (pick.Found is { } foundMode)
            {
                var r = SetServicePartRoute(part.List, null, FormatRoutingMode(foundMode), recipe: pick.RecipeId);
                applied = r.Ok;
                appliedMode = FormatRoutingMode(foundMode);
                needsRestart = needsRestart || r.NeedsRestart;
            }
        }

        return new ModSiteFixResult(
            pick.Host,
            applied,
            appliedMode,
            pick.Found is { } fm ? FormatRoutingMode(fm) : null,
            pick.Recipe,
            pick.RecipeId,
            pick.Pinned,
            pick.Ours,
            needsRestart,
            pick.Summary,
            pick.Advice,
            pick.Steps.Select(s => new ModSiteFixStepInfo(s.Path, s.Works, s.Detail, s.Recipe)).ToList());
    }

    // -------------------------------------------------------------------------
    // Инспекция пресетов, winws2 --dry-run и управление файлами пресетов
    // -------------------------------------------------------------------------

    public ModPresetInspectResult InspectPreset(string? presetName = null, string? matchHost = null)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var name = string.IsNullOrWhiteSpace(presetName)
            ? (settings.PresetName ?? AppSettings.DefaultPresetName)
            : presetName.Trim();

        var path = ZapretPaths.FindPreset(name);
        if (path is null)
            return new ModPresetInspectResult(false, $"Пресет «{name}» не найден.", name, null, false, [], [], null, null);

        try
        {
            var preset = new PresetReader().Load(path);
            var zapretRoot = ZapretPaths.Discover()?.Root;
            var missing = zapretRoot is not null ? WinwsCommandLine.FindMissingFiles(preset, zapretRoot) : [];
            bool shipped = PresetFiles.Shipped(path);

            var sections = preset.Sections
                .Select((s, i) => new ModPresetSectionInfo(
                    i + 1,
                    string.IsNullOrWhiteSpace(s.Name) ? $"Секция #{i + 1}" : s.Name,
                    s.HostListPaths,
                    s.IpSetPaths,
                    s.DesyncRecipes,
                    s.IsPassThrough))
                .ToList();

            string? normalizedHost = null;
            string? matchedSection = null;
            if (!string.IsNullOrWhiteSpace(matchHost))
            {
                normalizedHost = SiteFixer.HostOf(matchHost) ?? matchHost.Trim().ToLowerInvariant();
                if (normalizedHost.Length > 0)
                {
                    var match = PresetZones.Build(preset, zapretRoot).MatchFor(normalizedHost);
                    matchedSection = match is null
                        ? "ни одна секция пресета не ловит этот домен"
                        : $"#{match.Ordinal} {match.Name}" + (match.IsPassThrough ? " (pass)" : match.Recipes.Count > 0 ? $" [{string.Join(", ", match.Recipes)}]" : string.Empty);
                }
            }

            return new ModPresetInspectResult(
                true,
                $"Пресет «{preset.Name}»: секций {sections.Count}, отсутствующих списков {missing.Count}.",
                preset.Name,
                Path.GetFileName(path),
                shipped,
                missing,
                sections,
                normalizedHost,
                matchedSection);
        }
        catch (Exception ex)
        {
            return new ModPresetInspectResult(false, "Ошибка разбора пресета: " + ex.GetBaseException().Message, name, Path.GetFileName(path), false, [], [], null, null);
        }
    }

    public async Task<ModWinwsDryRunResult> DryRunWinwsAsync(
        string? presetName = null,
        CancellationToken cancellationToken = default)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var name = string.IsNullOrWhiteSpace(presetName)
            ? (settings.PresetName ?? AppSettings.DefaultPresetName)
            : presetName.Trim();

        var presetPath = ZapretPaths.FindPreset(name);
        if (presetPath is null)
            return new ModWinwsDryRunResult(false, -1, name, 0, $"Пресет «{name}» не найден.");

        var zapret = ZapretPaths.Discover();
        if (zapret is null || !File.Exists(zapret.ExecutablePath))
            return new ModWinwsDryRunResult(false, -1, name, 0, "winws2.exe не найден — сухая проверка невозможна.");

        if (ZapretPaths.IsFromMod(presetPath) && ModDiscovery.FindDangerousWinwsFlag(presetPath) is { } badFlag)
            return new ModWinwsDryRunResult(false, -1, name, 0, $"Пресет мода отклонён: содержит запрещённый ключ {badFlag}.");

        try
        {
            IReadOnlyDictionary<string, string>? luaProviders = null;
            if (settings.Youtube is { Active: true } || settings.Discord is { Active: true })
            {
                try { luaProviders = LuaModules.Providers(LuaModules.Scan(zapret.LuaDirectory)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            var preset = AddressSectionsOff.Strip(new PresetReader().Load(presetPath), AddressSectionsOff.Read(), out _);
            preset = YoutubeAddon.Apply(preset, settings.Youtube, zapret.Root, luaProviders);
            preset = DiscordAddon.Apply(preset, settings.Discord, zapret.Root, luaProviders);

            var exclude = File.Exists(WinwsCommandLine.DefaultExcludeListPath)
                ? Path.GetFullPath(WinwsCommandLine.DefaultExcludeListPath)
                : null;
            var keep = File.Exists(WinwsCommandLine.DefaultKeepListPath)
                ? Path.GetFullPath(WinwsCommandLine.DefaultKeepListPath)
                : null;
            var own = OwnDesyncLists.Read();
            var udpOff = UdpOffDesync.Read();
            var lans = LocalNetworks.VirtualLans;

            var built = WinwsCommandLine
                .Build(preset, exclude, own, settings.GameFilter, null, null, udpOff, null, settings.Capture, keep, lans)
                .ToList();
            FakeChoice.Apply(built, Path.GetFileNameWithoutExtension(presetPath), settings.FakeSwaps);

            var psi = new ProcessStartInfo
            {
                FileName = zapret.ExecutablePath,
                WorkingDirectory = zapret.Root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            psi.ArgumentList.Add("--dry-run");
            foreach (var arg in built)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new ModWinwsDryRunResult(false, -1, name, built.Count, "Не удалось запустить winws2.exe.");

            int registeredPid = 0;
            try
            {
                registeredPid = proc.Id;
                NetZapret.Core.Diagnostics.EphemeralProcesses.Register(registeredPid);
            }
            catch (InvalidOperationException)
            {
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch (Exception) { }
                    return new ModWinwsDryRunResult(false, -1, name, built.Count, "Таймаут winws2 --dry-run (12 с).");
                }

                var combined = (await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false));
                var scrubbed = LogSecrets.Scrub(combined.Trim());
                if (scrubbed.Length > 12_000)
                    scrubbed = scrubbed[..12_000] + "\n… (вывод обрезан)";

                return new ModWinwsDryRunResult(proc.ExitCode == 0, proc.ExitCode, name, built.Count, scrubbed);
            }
            finally
            {
                if (registeredPid > 0)
                    NetZapret.Core.Diagnostics.EphemeralProcesses.Unregister(registeredPid);
            }
        }
        catch (Exception ex)
        {
            return new ModWinwsDryRunResult(false, -1, name, 0, "Ошибка запуска winws2 --dry-run: " + LogSecrets.Scrub(ex.GetBaseException().Message));
        }
    }

    public ModActionResult ManagePresetFile(string action, string presetName, string? newName = null)
    {
        if (string.IsNullOrWhiteSpace(presetName))
            return new ModActionResult(false, "Не указано имя исходного пресета.");

        var sourcePath = ZapretPaths.FindPreset(presetName.Trim());
        if (sourcePath is null)
            return new ModActionResult(false, $"Пресет «{presetName}» не найден.");

        var presetDir = ZapretPaths.PresetDirectory;
        var key = (action ?? string.Empty).Trim().ToLowerInvariant();

        try
        {
            switch (key)
            {
                case "duplicate" or "copy":
                {
                    var targetName = string.IsNullOrWhiteSpace(newName)
                        ? PresetFiles.CopyName(presetDir, Path.GetFileNameWithoutExtension(sourcePath))
                        : newName.Trim();

                    var file = PresetFiles.DuplicateFromPath(sourcePath, presetDir, targetName);
                    _log($"пресет «{presetName}» скопирован в «{file}»");
                    return new ModActionResult(true, $"Создана копия пресета: «{Path.GetFileNameWithoutExtension(file)}» ({file}).", NeedsRestart: false);
                }
                case "rename":
                {
                    if (string.IsNullOrWhiteSpace(newName))
                        return new ModActionResult(false, "Для переименования пресета укажите newName.");

                    if (ZapretPaths.IsFromMod(sourcePath))
                        return new ModActionResult(false, "Пресет из папки мода нельзя переименовать — сделайте копию (duplicate).");

                    var oldName = Path.GetFileNameWithoutExtension(sourcePath);
                    var dir = Path.GetDirectoryName(sourcePath)!;
                    var file = PresetFiles.Rename(dir, Path.GetFileName(sourcePath), newName.Trim());
                    var finalName = Path.GetFileNameWithoutExtension(file);

                    var settings = AppSettings.Load(AppSettings.DefaultPath);
                    var renamedSettings = PresetFiles.Renamed(settings, oldName, finalName);
                    if (!Equals(renamedSettings, settings))
                        renamedSettings.Save(AppSettings.DefaultPath);

                    _log($"пресет «{oldName}» переименован в «{finalName}»");
                    return new ModActionResult(true, $"Пресет «{oldName}» переименован в «{finalName}».", NeedsRestart: false);
                }
                default:
                    return new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: duplicate, rename.");
            }
        }
        catch (Exception ex)
        {
            return new ModActionResult(false, ex.GetBaseException().Message);
        }
    }

    // -------------------------------------------------------------------------
    // Живой туннель через Clash API (без залпов к продавцам)
    // -------------------------------------------------------------------------

    public async Task<ModLiveTunnelState> GetLiveTunnelStateAsync(CancellationToken cancellationToken = default)
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        if (state is null || !state.IsSupervisorAlive())
            return new ModLiveTunnelState(false, null, 0, 0, [], "Движки не запущены — Clash API недоступен.");

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        using var clash = new ClashApi();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));

        bool alive = await clash.AliveAsync(cts.Token).ConfigureAwait(false);
        if (!alive)
            return new ModLiveTunnelState(false, null, 0, 0, [], "sing-box не отвечает на Clash API (возможно, туннель выключен).");

        var mode = await clash.ModeAsync(cts.Token).ConfigureAwait(false);
        var totals = await clash.TotalsAsync(cts.Token).ConfigureAwait(false);
        var history = await clash.HistoryAsync(cts.Token).ConfigureAwait(false)
            ?? new Dictionary<string, (double Ms, DateTimeOffset At)>();

        var groupNames = new List<string> { "proxy", "auto" };
        foreach (var pool in settings.Pools)
            groupNames.Add(ServerPools.RuleServer(pool.Id));

        var groups = new List<ModLiveGroupInfo>();
        foreach (var group in groupNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var selected = await clash.SelectedAsync(group, cts.Token).ConfigureAwait(false);
            var members = await clash.MembersAsync(group, cts.Token).ConfigureAwait(false);
            if (selected is null && members is null)
                continue;

            var memberList = members ?? [];
            var delays = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var member in memberList)
            {
                if (history.TryGetValue(member, out var entry))
                    delays[member] = Math.Round(entry.Ms, 1);
            }

            groups.Add(new ModLiveGroupInfo(
                group,
                selected,
                memberList.Count,
                memberList.Take(40).ToList(),
                delays));
        }

        return new ModLiveTunnelState(
            true,
            mode,
            totals?.Up ?? 0,
            totals?.Down ?? 0,
            groups,
            null);
    }

    public async Task<ModActionResult> SelectLiveServerAsync(
        string group,
        string serverTag,
        CancellationToken cancellationToken = default)
    {
        var grp = string.IsNullOrWhiteSpace(group) ? "proxy" : group.Trim();
        var tag = serverTag?.Trim() ?? string.Empty;
        if (tag.Length == 0)
            return new ModActionResult(false, "Не указан тег сервера для переключения.");

        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        if (state is null || !state.IsSupervisorAlive())
            return new ModActionResult(false, "Движки не запущены — живое переключение через Clash API недоступно.");

        using var clash = new ClashApi();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));

        var members = await clash.MembersAsync(grp, cts.Token).ConfigureAwait(false);
        if (members is null)
            return new ModActionResult(false, $"Группа «{grp}» не найдена в работающем sing-box.");

        if (!members.Contains(tag, StringComparer.Ordinal))
            return new ModActionResult(false, $"Сервер «{tag}» не входит в группу «{grp}».");

        bool ok = await clash.SelectAsync(grp, tag, cts.Token).ConfigureAwait(false);
        if (!ok)
            return new ModActionResult(false, $"sing-box отклонил переключение группы «{grp}» на «{tag}».");

        _log($"Clash API: группа «{grp}» переключена на «{tag}» на лету");
        return new ModActionResult(
            true,
            $"Группа «{grp}» переключена на «{tag}» без перезапуска движков (действует до перезапуска, если не закреплять в настройках).",
            NeedsRestart: false);
    }

    // -------------------------------------------------------------------------
    // Отчёт поддержки, пакеты маршрутов, обновления и каталог модов
    // -------------------------------------------------------------------------

    public Task<ModSupportReportResult> CreateSupportReportAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var created = SupportReport.Create(UpdateCheck.Current, machine: true);
                long size = File.Exists(created.Path) ? new FileInfo(created.Path).Length : 0;
                _log($"собран отчёт поддержки: {Path.GetFileName(created.Path)} ({created.Files.Count} файлов)");
                return new ModSupportReportResult(
                    true,
                    created.Path,
                    size,
                    created.Files,
                    $"Архив поддержки собран (без секретов и ссылок подписок): {created.Path}");
            }
            catch (Exception ex)
            {
                return new ModSupportReportResult(false, null, 0, [], "Не удалось собрать отчёт поддержки: " + LogSecrets.Scrub(ex.GetBaseException().Message));
            }
        }, cancellationToken);

    public ModRouteBundleResult ExportRouteBundle(string serviceOrFolder, string? fileName = null)
    {
        var query = serviceOrFolder?.Trim() ?? string.Empty;
        if (query.Length == 0)
            return new ModRouteBundleResult(false, "Укажите название сервиса, папки маршрутов, программы (*.exe) или своего списка.", null, null, [], null);

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var rules = UserRulesFile.Load(UserRulesFile.DefaultPath);

        var routes = new List<(MatchKind Match, string Value)>();
        string? folder = null;

        // 1. Сервис каталога.
        var catalogService = ServiceCatalog.All.FirstOrDefault(s => string.Equals(s.Name, query, StringComparison.OrdinalIgnoreCase));
        if (catalogService is not null)
        {
            folder = catalogService.Name;
            routes.AddRange(catalogService.Parts.Select(p => (p.ByAddress ? MatchKind.IpSet : MatchKind.HostList, p.List)));
        }

        // 2. Программа (*.exe): единое правило MatchKind.Process либо прежняя папка из двух списков.
        if (routes.Count == 0 && ProgramRoutes.Normalize(query) is { } prog)
        {
            if (rules.Entries.Any(e => e.Match == MatchKind.Process && string.Equals(e.Value, prog, StringComparison.OrdinalIgnoreCase)))
            {
                routes.Add((MatchKind.Process, prog));
            }
            else if (settings.ProgramRoutes.Any(p => string.Equals(p.Program, prog, StringComparison.OrdinalIgnoreCase)))
            {
                folder = prog;
                routes.Add((MatchKind.HostList, ProgramRoutes.DomainsPath(prog)));
                routes.Add((MatchKind.HostList, ProgramRoutes.AddressesPath(prog)));
            }
        }

        // 3. Пользовательский список из config/lists/own/.
        if (routes.Count == 0)
        {
            var ownName = OwnLists.IsOwn(query) ? OwnLists.NameOf(query) : OwnLists.Normalize(query);
            if (ownName is not null && OwnLists.Exists(ownName))
                routes.Add((MatchKind.HostList, OwnLists.PathFor(ownName)));
        }

        // 4. Папка маршрутов из AppSettings.RouteFolders.
        if (routes.Count == 0)
        {
            var folderKeys = settings.RouteFolders
                .Where(kv => string.Equals(kv.Value.Trim(), query, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (folderKeys.Count > 0)
            {
                folder = query;
                foreach (var entry in rules.Entries)
                {
                    if (folderKeys.Contains(RouteFolders.KeyOf(entry.Match, entry.Value)))
                        routes.Add((entry.Match, entry.Value));
                }
            }
        }

        // 5. Конкретное правило из rules.user.yaml (домен/IP/список).
        if (routes.Count == 0)
        {
            var direct = rules.Entries.FirstOrDefault(e =>
                string.Equals(e.Value, query, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Value, "*." + query.TrimStart('*', '.'), StringComparison.OrdinalIgnoreCase));
            if (direct is not null)
                routes.Add((direct.Match, direct.Value));
        }

        if (routes.Count == 0)
            return new ModRouteBundleResult(false, $"Не найдено маршрутов для «{query}».", null, null, [], null);

        var bundle = RouteBundles.Export(routes, folder, rules, settings);
        if (bundle.Routes.Count == 0)
            return new ModRouteBundleResult(false, $"Для «{query}» не нашлось переносимых маршрутов.", null, null, [], null);

        var safeBase = SanitizeExportFileName(string.IsNullOrWhiteSpace(fileName) ? query : fileName);
        if (!safeBase.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && !safeBase.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            safeBase += ".yaml";

        var reportsDir = Path.GetFullPath(SupportReport.DefaultDirectory);
        var fullPath = Path.Combine(reportsDir, safeBase);
        RouteBundles.Write(bundle, fullPath);

        var yaml = File.ReadAllText(fullPath, Encoding.UTF8);
        if (yaml.Length > 8000)
            yaml = yaml[..8000] + "\n# … (предпросмотр обрезан)";

        var steps = bundle.Routes
            .Select(r => new ModRouteBundleStepInfo(RouteBundles.NameOf(r), "export", r.DescribeMode(), null))
            .ToList();

        _log($"экспортирован пакет маршрутов «{bundle.Caption}» → {safeBase}");
        return new ModRouteBundleResult(
            true,
            $"Экспортирован пакет «{bundle.Caption}» ({bundle.Routes.Count} маршрутов) в {fullPath}.",
            fullPath,
            bundle.Caption,
            steps,
            yaml);
    }

    public ModRouteBundleResult ImportRouteBundle(string filePath, bool apply = false)
    {
        var raw = filePath?.Trim() ?? string.Empty;
        if (raw.Length == 0)
            return new ModRouteBundleResult(false, "Не указан путь к файлу пакета маршрутов (.yaml).", null, null, [], null);

        // Защита от UNC SSRF (утечка NTLM-хэша администратора по SMB) и чтения произвольных системных файлов.
        if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
            return new ModRouteBundleResult(false, "Сетевые UNC-пути не допускаются — укажите локальный .yaml-файл.", null, null, [], null);

        string full;
        try
        {
            full = Path.GetFullPath(raw);
        }
        catch (Exception)
        {
            return new ModRouteBundleResult(false, "Некорректный путь к файлу пакета маршрутов.", null, null, [], null);
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return new ModRouteBundleResult(false, "Сетевые UNC-пути не допускаются — укажите локальный .yaml-файл.", null, null, [], null);

        var ext = Path.GetExtension(full);
        if (!string.Equals(ext, ".yaml", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".yml", StringComparison.OrdinalIgnoreCase))
        {
            return new ModRouteBundleResult(false, "Допускаются только файлы пакетов маршрутов с расширением .yaml или .yml.", null, null, [], null);
        }

        if (HasReparsePointInPath(full))
            return new ModRouteBundleResult(false, "Символические ссылки и точки повторной обработки не допускаются для импорта пакета маршрутов.", full, null, [], null);

        if (!File.Exists(full))
            return new ModRouteBundleResult(false, $"Файл «{full}» не найден.", full, null, [], null);

        if (!RouteBundles.Looks(full))
            return new ModRouteBundleResult(false, "Файл не похож на пакет маршрутов NetZapret (нет метки export: netzapret-route).", full, null, [], null);

        try
        {
            var bundle = RouteBundles.Read(full);
            var rules = UserRulesFile.Load(UserRulesFile.DefaultPath);
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var plan = RouteBundles.Plan(bundle, rules, settings, recipeKnown: r => RecipeCatalog.Find(r) is not null);

            var steps = plan.Steps
                .Select(s => new ModRouteBundleStepInfo(s.Name, s.Action.ToString(), s.Route.DescribeMode(), s.Note))
                .ToList();

            if (!apply)
            {
                return new ModRouteBundleResult(
                    true,
                    plan.Nothing
                        ? $"Пакет «{bundle.Caption}»: все маршруты уже совпадают, изменений не требуется."
                        : $"План импорта «{bundle.Caption}»: шагов {steps.Count}. Вызовите с apply=true для применения.",
                    full,
                    bundle.Caption,
                    steps,
                    null);
            }

            var applied = RouteBundles.Apply(plan);
            _log($"импортирован пакет маршрутов «{bundle.Caption}» (добавлено {applied.Added}, заменено {applied.Replaced})");
            return new ModRouteBundleResult(
                true,
                $"Импортирован пакет «{bundle.Caption}»: добавлено {applied.Added}, заменено {applied.Replaced}."
                + (applied.Backup is not null ? $" Резервная копия: {applied.Backup}." : string.Empty),
                full,
                bundle.Caption,
                steps,
                null);
        }
        catch (Exception ex)
        {
            return new ModRouteBundleResult(false, "Не удалось импортировать пакет маршрутов: " + ex.GetBaseException().Message, full, null, [], null);
        }
    }

    internal static bool HasReparsePointInPath(string fullPath)
    {
        var current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrEmpty(current) && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
            }
            catch (Exception)
            {
                // Невозможно проверить атрибуты существующего сегмента — безопаснее отказать.
                return true;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;

            current = parent;
        }

        return false;
    }

    public async Task<ModUpdatesStatus> CheckUpdatesAndCatalogAsync(CancellationToken cancellationToken = default)
    {
        var current = UpdateCheck.Current;
        var releaseTask = UpdateCheck.LatestAsync(cancellationToken, UpdateRun.TunnelForDownload);
        var catalogTask = ModsCatalog.FetchAsync(cancellationToken, tunnelProvider: UpdateRun.TunnelForDownload);

        await Task.WhenAll(releaseTask, catalogTask).ConfigureAwait(false);

        var latest = await releaseTask.ConfigureAwait(false);
        var catalog = await catalogTask.ConfigureAwait(false);
        var installedById = ModRuntime.Current.Entries
            .ToDictionary(e => e.Installed.Id, e => e.Installed.Manifest?.Version, StringComparer.OrdinalIgnoreCase);

        var mods = catalog.Mods.Select(m =>
        {
            installedById.TryGetValue(m.Id, out var installedVer);
            bool hasUpdate = !string.IsNullOrWhiteSpace(installedVer) && UpdateCheck.IsNewer(m.Version, installedVer);

            return new ModCatalogEntryInfo(
                m.Id,
                m.Name,
                m.Author,
                m.Trust.ToString(),
                m.Version,
                installedVer,
                hasUpdate,
                m.IsCompatible,
                m.Size,
                m.Description,
                m.SourceUrl)
            {
                MinAppVersion = m.MinAppVersion,
                CompatibilityProblem = m.CompatibilityProblem(),
            };
        }).ToList();

        bool appHasUpdate = latest is not null && UpdateCheck.IsNewer(latest.Version, current);
        string? releaseUrl = latest is not null ? $"https://github.com/{UpdateCheck.Repository}/releases/tag/{latest.Tag}" : null;

        return new ModUpdatesStatus(
            current,
            latest?.Version,
            appHasUpdate,
            releaseUrl,
            catalog.Source.ToString(),
            mods,
            catalog.Warning);
    }

    public async Task<ModActionResult> InstallCatalogModAsync(
        string modId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return new ModActionResult(false, "Не указан id мода для установки из каталога.");

        var id = modId.Trim();
        var catalog = await ModsCatalog.FetchAsync(cancellationToken, tunnelProvider: UpdateRun.TunnelForDownload).ConfigureAwait(false);
        var mod = catalog.Mods.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (mod is null)
            return new ModActionResult(false, $"Мод «{id}» не найден в официальном каталоге модов.");

        if (mod.CompatibilityProblem() is { } compatError)
            return new ModActionResult(false, $"Мод «{mod.Name}»: {compatError}");

        if (mod.Trust == ModTrust.Unverified)
            return new ModActionResult(false, $"Мод «{mod.Name}» не имеет статуса Official/Approved в каталоге.");

        var res = await ModRuntime.Current.InstallFromCatalogAsync(mod, progress: null, cancellationToken).ConfigureAwait(false);
        return new ModActionResult(res.Ok, res.Message, NeedsRestart: res.RestartRequired);
    }

    // -------------------------------------------------------------------------
    // Мост автоматизации других модов
    // -------------------------------------------------------------------------

    public IReadOnlyList<ModRegisteredActionInfo> ListModActions() =>
        ModRuntime.Current.ActiveAutomationActions
            .Select(a => new ModRegisteredActionInfo(
                a.ModId,
                a.ModName,
                a.Action.Id,
                a.Action.Title,
                a.Action.Description,
                a.Action.RequiresControl,
                a.Action.Parameters ?? []))
            .ToList();

    public Task<ModAutomationActionResult> InvokeModActionAsync(
        string modId,
        string actionId,
        IReadOnlyDictionary<string, string?> arguments,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(actionId))
            return Task.FromResult(new ModAutomationActionResult(false, "Необходимо указать modId и actionId."));

        return ModRuntime.Current.InvokeAutomationActionAsync(
            modId.Trim(),
            actionId.Trim(),
            arguments ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
            cancellationToken);
    }

    // -------------------------------------------------------------------------
    // Отправка отчёта разработчику и сводка настроек туннеля (1.8.1+)
    // -------------------------------------------------------------------------

    public async Task<ModReportSendResult> SendSupportReportAsync(
        string description,
        string? contact = null,
        string? archivePath = null,
        CancellationToken cancellationToken = default)
    {
        var cleanDesc = LogSecrets.Scrub(description ?? string.Empty).Trim();
        if (cleanDesc.Length == 0)
        {
            return new ModReportSendResult(
                false,
                false,
                archivePath,
                null,
                null,
                null,
                null,
                null,
                "Опишите проблему хотя бы в нескольких словах (что не работает, какие симптомы и что уже пробовали).");
        }

        var cleanContact = string.IsNullOrWhiteSpace(contact)
            ? null
            : LogSecrets.Scrub(contact).Trim();

        var reportsDir = Path.GetFullPath(ReportsDirectoryOverride ?? SupportReport.DefaultDirectory);
        string targetArchive;

        if (string.IsNullOrWhiteSpace(archivePath))
        {
            var created = await CreateSupportReportAsync(cancellationToken).ConfigureAwait(false);
            if (!created.Ok || string.IsNullOrWhiteSpace(created.ArchivePath))
            {
                return new ModReportSendResult(
                    false,
                    false,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    created.Message);
            }

            targetArchive = created.ArchivePath;
        }
        else
        {
            var raw = archivePath.Trim();
            string resolved;
            try
            {
                resolved = Path.IsPathRooted(raw)
                    ? Path.GetFullPath(raw)
                    : raw.IndexOfAny(['/', '\\']) < 0
                        ? Path.GetFullPath(Path.Combine(reportsDir, raw))
                        : Path.GetFullPath(raw);
            }
            catch (Exception)
            {
                return new ModReportSendResult(false, false, raw, null, null, null, null, null, "Некорректный путь к файлу отчёта.");
            }

            var normalizedReportsDir = reportsDir.TrimEnd(Path.DirectorySeparatorChar);
            var resolvedDir = Path.GetDirectoryName(resolved)?.TrimEnd(Path.DirectorySeparatorChar);
            var fileName = Path.GetFileName(resolved);

            // Защита от утечки произвольных файлов: разрешаем отправлять только архивы отчётов
            // NetZapret из папки reports\ (они уже очищены от ссылок подписок и ключей).
            if (!string.Equals(resolvedDir, normalizedReportsDir, StringComparison.OrdinalIgnoreCase)
                || !SupportReportNamePattern.IsMatch(fileName))
            {
                return new ModReportSendResult(
                    false,
                    false,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    "Отправлять можно только очищенные архивы netzapret-report-*.zip из папки reports\\.");
            }

            if (!File.Exists(resolved))
            {
                return new ModReportSendResult(
                    false,
                    false,
                    resolved,
                    null,
                    null,
                    null,
                    null,
                    null,
                    $"Архив отчёта «{fileName}» не найден в папке reports\\.");
            }

            targetArchive = resolved;
        }

        var meta = ReportSender.ExtractMeta(targetArchive);
        var tunnelProxy = BuildTunnelProxyForReport();

        try
        {
            var sent = await ReportSender.SendAsync(
                new ReportSubmission(
                    ArchivePath: targetArchive,
                    Description: cleanDesc,
                    Contact: cleanContact,
                    Version: meta.Version,
                    Mode: meta.Mode,
                    Isp: meta.Isp,
                    ErrorCodes: meta.ErrorCodes),
                tunnelProxy: tunnelProxy,
                progress: null,
                cancellationToken: cancellationToken,
                endpoint: ReportEndpointOverride).ConfigureAwait(false);

            if (sent.Sent
                && !string.IsNullOrWhiteSpace(sent.TicketId)
                && !string.IsNullOrWhiteSpace(sent.ReplyToken))
            {
                try
                {
                    if (sent.Continued)
                    {
                        NetZapret.Core.Notifications.NotificationHub.Default.RecordUserFollowUp(
                            sent.TicketId,
                            sent.ReplyToken,
                            cleanDesc,
                            sent.FollowUpId);
                    }
                    else
                    {
                        NetZapret.Core.Notifications.NotificationHub.Default.RegisterTicket(
                            sent.TicketId,
                            sent.ReplyToken,
                            cleanDesc);
                    }
                }
                catch (Exception)
                {
                    // Не ломаем ответ инструмента при сбое записи локального кэша обращений.
                }
            }

            _log(sent.Sent
                ? $"отчёт поддержки отправлен разработчику ({Path.GetFileName(targetArchive)}, ticket={sent.TicketId ?? "нет"}, viaTunnel={sent.ViaTunnel})"
                : $"отправка отчёта поддержки не удалась ({Path.GetFileName(targetArchive)}): {LogSecrets.Scrub(sent.Message)}");

            return new ModReportSendResult(
                sent.Sent,
                sent.ViaTunnel,
                targetArchive,
                sent.TicketId,
                meta.Version,
                meta.Mode,
                meta.Isp,
                meta.ErrorCodes,
                LogSecrets.Scrub(sent.Message));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var msg = "Не удалось отправить отчёт разработчику: " + LogSecrets.Scrub(ex.GetBaseException().Message);
            _log(msg);
            return new ModReportSendResult(false, false, targetArchive, null, meta.Version, meta.Mode, meta.Isp, meta.ErrorCodes, msg);
        }
    }

    public ModTunnelSettingsSnapshot GetTunnelSettings()
    {
        var s = AppSettings.Load(AppSettings.DefaultPath);
        int memoryCount = 0;
        DateTimeOffset? oldest = null;

        try
        {
            var cache = ServerHealthCache.Load();
            memoryCount = cache.Count;
            oldest = cache.OldestCheck();
        }
        catch (Exception)
        {
        }

        return BuildTunnelSettingsSnapshot(s, memoryCount, oldest);
    }

    internal static ModTunnelSettingsSnapshot BuildTunnelSettingsSnapshot(
        AppSettings s,
        int memoryCount = 0,
        DateTimeOffset? oldestCheckUtc = null)
    {
        var engines = s.Engines;
        var bypassPrograms = TunnelBypassPrograms.Clean(s.TunnelBypassPrograms);
        bool selective = s.SelectiveRouting == true;
        var notes = new List<string>();

        if (!engines.Tunnel)
            notes.Add("Туннель сейчас выключен — настройки туннеля и «Программы мимо VPN» вступят в силу при включении туннеля.");

        if (engines.IgnoreExclusions)
        {
            if (s.HideVpnFromRussianApps)
                notes.Add("«Прятать VPN от российских приложений» не действует при включённом «Игнорировать исключения».");
            if (bypassPrograms.Count > 0)
                notes.Add("«Программы мимо VPN» не действуют при включённом «Игнорировать исключения».");
        }

        if (selective && s.WarpEnabled)
            notes.Add("Selective Routing (пулы серверов) не действует при включённом Cloudflare WARP.");

        if (s.ReplaceSilentServer && s.ExitCheckSeconds <= 0)
            notes.Add("«Замена выбранному серверу» не сработает, пока «Проверять подключённый сервер» (ExitCheckSeconds) выключена (0).");

        if (s.HybridProxyOnly && !s.HybridProxyOnlyActive)
            notes.Add("«VPN только через прокси» сейчас не действует (нужен режим «Гибрид» и включённый локальный прокси).");

        if (s.TunnelServerDesync && s.WarpEnabled)
            notes.Add("«Десинк для серверов VPN» не действует при включённом Cloudflare WARP (его рукопожатие идёт через секцию Cloudflare пресета).");

        return new ModTunnelSettingsSnapshot
        {
            Mode = s.Mode.ToString(),
            TunnelEnabled = engines.Tunnel,
            IgnoreExclusions = engines.IgnoreExclusions,
            HideVpnFromRussianApps = s.HideVpnFromRussianApps,
            SelectiveRouting = selective,
            TunnelBypassPrograms = bypassPrograms,
            PreferredServer = s.PreferredServer,
            WarpEnabled = s.WarpEnabled,
            WarpCard = s.WarpCardShown,
            LocalProxyCard = s.LocalProxyCardShown,
            LocalProxyOn = s.LocalProxyOn,
            LocalProxyPort = s.LocalProxyPort,
            LocalProxyLan = s.LocalProxyLan,
            LocalProxyPool = s.LocalProxyPool,
            HybridProxyOnly = s.HybridProxyOnly,
            ReplaceSilentServer = s.ReplaceSilentServer,
            DeadPoolToDefault = s.DeadPoolToDefault,
            BypassWhenTunnelDead = s.BypassWhenTunnelDead,
            KillSwitch = s.KillSwitch,
            KillSwitchCard = s.KillSwitchCardShown,
            ForeignExitsOnly = s.ForeignExitsOnly,
            StableFirst = s.StableFirst,
            TlsFragment = s.TlsFragment.ToString(),
            TunnelServerDesync = s.TunnelServerDesync,
            TunnelServerDesyncRecipe = s.TunnelServerDesyncRecipe,
            TunStack = s.TunStack.ToString(),
            TunnelIpv6 = s.TunnelIpv6.ToString(),
            FakeIpInFullTunnel = s.FakeIpInFullTunnel,
            RealityMlkemAuto = s.RealityMlkemAuto,
            RealityMlkem = s.RealityMlkem,
            FakeIpMemory = s.FakeIpMemory,
            VerifyTraffic = s.VerifyTraffic,
            ExitCheckSeconds = s.ExitCheckSeconds,
            FullCheckMinutes = s.FullCheckMinutes,
            AutoPickPerEntry = s.AutoPickPerEntry,
            PingUrl = Ping.UrlOf(s),
            PingTimeoutSeconds = s.PingTimeoutSeconds,
            MeasureOnStart = s.MeasureOnStart,
            RefreshSubscriptionWhenNoLiveExits = s.RefreshSubscriptionWhenNoLiveExits,
            ServerMemoryDays = s.ServerMemoryDays,
            ServerMemoryCount = memoryCount,
            ServerMemoryOldestCheckUtc = oldestCheckUtc,
            Pools = s.Pools.Select(p => new ModServerPoolInfo(p.Id, p.Name, p.Servers, p.Preferred)).ToList(),
            Notes = notes,
        };
    }

    public ModActionResult ClearServerMemory()
    {
        try
        {
            ServerMemory.ClearAll();
            _log("очищена память замеров серверов");
            return new ModActionResult(
                true,
                "Память замеров серверов очищена: задержки появятся со следующим замером, нестабильные вернутся в автоподбор при следующем запуске движков.",
                NeedsRestart: true);
        }
        catch (Exception ex)
        {
            return new ModActionResult(false, "Не удалось очистить память замеров: " + ex.GetBaseException().Message);
        }
    }

    // -------------------------------------------------------------------------
    // Split-DNS: инспекция конфига DNS и расширенная проверка DNS (1.13+)
    // -------------------------------------------------------------------------

    public ModDnsInspectResult InspectDnsConfig()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);

        string? watchdogNotice = null;
        try
        {
            var state = SupervisorState.Load(SupervisorState.DefaultPath);
            if (state is not null && state.IsSupervisorAlive())
            {
                var svc = state.Services.FirstOrDefault(s =>
                    (s.Name is "sing-box" or DnsEngine.ServiceName) && !string.IsNullOrWhiteSpace(s.DnsNotice));
                if (svc?.DnsNotice is { Length: > 0 } notice)
                    watchdogNotice = LogSecrets.Scrub(notice);
            }
        }
        catch (Exception)
        {
        }

        IReadOnlyList<UserRuleEntry>? userRules = null;
        try
        {
            userRules = UserRulesFile.Load(UserRulesFile.DefaultPath).Entries;
        }
        catch (Exception)
        {
        }

        return BuildDnsInspectResult(
            settings,
            settings.ProxyConfigPath,
            DohDesync.DefaultListPath,
            WinwsCommandLine.DefaultArgsSnapshotPath,
            watchdogNotice,
            userRules);
    }

    internal static ModDnsInspectResult BuildDnsInspectResult(
        AppSettings settings,
        string configPath,
        string dohListPath,
        string winwsArgsPath,
        string? watchdogNotice,
        IReadOnlyList<UserRuleEntry>? userRules = null)
    {
        bool configExists = File.Exists(configPath);
        var compiledServers = new List<ModCompiledDnsServerInfo>();
        bool hasPlaintextTcpFallback = false;
        int ruleCount = 0;
        var profileTags = new List<string>();

        if (configExists)
        {
            try
            {
                // Читаем строго секцию dns — никаких секретов/ключей из outbounds.
                var root = JsonNode.Parse(File.ReadAllText(configPath));
                var dns = root?["dns"];

                if (dns?["servers"] is JsonArray serversArr)
                {
                    foreach (var srv in serversArr.OfType<JsonObject>())
                    {
                        var tag = (string?)srv["tag"] ?? string.Empty;
                        var type = (string?)srv["type"] ?? string.Empty;
                        var server = (string?)srv["server"];
                        var detour = (string?)srv["detour"];
                        var serverName = (string?)srv["tls"]?["server_name"];

                        compiledServers.Add(new ModCompiledDnsServerInfo(tag, type, server, detour, serverName));

                        if (string.Equals(tag, SingBoxOptions.DnsTcpTag, StringComparison.OrdinalIgnoreCase))
                            hasPlaintextTcpFallback = true;

                        if (tag.StartsWith(SingBoxOptions.DnsProfilePrefix, StringComparison.Ordinal))
                            profileTags.Add(tag);
                    }
                }

                if (dns?["rules"] is JsonArray rulesArr)
                    ruleCount = rulesArr.Count;
            }
            catch (Exception)
            {
            }
        }

        var (configuredHosts, _) = DohDesync.CollectTargets(DohDesyncTargets.FromSettings(settings, userRules));

        var fileHosts = new List<string>();
        try
        {
            if (File.Exists(dohListPath))
            {
                foreach (var rawLine in File.ReadLines(dohListPath))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith('#'))
                        continue;

                    fileHosts.Add(line);
                }
            }
        }
        catch (Exception)
        {
        }

        bool inWinwsArgs = false;
        try
        {
            if (File.Exists(winwsArgsPath))
            {
                var argsText = File.ReadAllText(winwsArgsPath);
                inWinwsArgs = argsText.Contains(DohDesync.ProfileName, StringComparison.OrdinalIgnoreCase)
                    || argsText.Contains("desync-doh.txt", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception)
        {
        }

        return new ModDnsInspectResult
        {
            ConfigPath = configPath,
            ConfigExists = configExists,
            DnsMode = settings.EffectiveDnsMode.ToString(),
            DnsSummary = DnsModes.FormatCompact(settings),
            CompiledServers = compiledServers,
            HasPlaintextTcpFallback = hasPlaintextTcpFallback,
            RuleCount = ruleCount,
            ProfileTags = profileTags,
            DohDesyncEnabled = settings.AutoDesyncDirectDoh,
            DohDesyncConfiguredHosts = configuredHosts,
            DohDesyncFileHosts = fileHosts,
            DohDesyncInWinwsArgs = inWinwsArgs,
            DnsLeakGuardActive = settings.DnsLeakGuardActive,
            IgnoreRouteDns = settings.IgnoreRouteDns,
            WatchdogNotice = watchdogNotice,
        };
    }

    public async Task<ModDnsCheckResult> CheckDnsExtendedAsync(
        bool surveyProviders = false,
        bool checkRouter = false,
        IReadOnlyList<string>? testHosts = null,
        bool testActiveUpstreams = false,
        bool testLeakGuard = false,
        CancellationToken cancellationToken = default)
    {
        var baseResult = await CheckDnsAsync(surveyProviders, checkRouter, cancellationToken).ConfigureAwait(false);
        var settings = AppSettings.Load(AppSettings.DefaultPath);

        var hostResults = new List<ModDnsHostCheckInfo>();
        if (testHosts is { Count: > 0 })
        {
            var cleanHosts = testHosts
                .Select(h => SiteFixer.HostOf(h) ?? h?.Trim().TrimEnd('.').ToLowerInvariant() ?? string.Empty)
                .Where(h => h.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList();

            if (cleanHosts.Count > 0)
            {
                var dnsContext = DnsAnalyzeContext.Capture(settings);
                var results = new ModDnsHostCheckInfo[cleanHosts.Count];
                using var sem = new SemaphoreSlim(4, 4);

                var tasks = cleanHosts.Select(async (host, idx) =>
                {
                    await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        results[idx] = await CheckDnsHostAsync(host, dnsContext, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        sem.Release();
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
                hostResults.AddRange(results);
            }
        }

        var upstreamChecks = new List<ModDnsUpstreamCheckInfo>();
        if (testActiveUpstreams)
        {
            var nic = DnsSurvey.PhysicalInterface();
            var directAddr = settings.EffectiveDirectDnsServer;
            var tunnelAddr = settings.EffectiveTunnelDnsServer;

            if (string.Equals(directAddr, tunnelAddr, StringComparison.OrdinalIgnoreCase))
            {
                upstreamChecks.Add(await ProbeUpstreamAsync("direct+tunnel", directAddr, nic, cancellationToken).ConfigureAwait(false));
            }
            else
            {
                var directTask = ProbeUpstreamAsync("direct", directAddr, nic, cancellationToken);
                var tunnelTask = ProbeUpstreamAsync("tunnel", tunnelAddr, nic, cancellationToken);
                upstreamChecks.Add(await directTask.ConfigureAwait(false));
                upstreamChecks.Add(await tunnelTask.ConfigureAwait(false));
            }
        }

        ModDnsLeakGuardProbeInfo? leakGuardProbe = null;
        if (testLeakGuard)
            leakGuardProbe = await ProbeLeakGuardAsync(cancellationToken).ConfigureAwait(false);

        return baseResult with
        {
            HostResults = hostResults,
            UpstreamChecks = upstreamChecks,
            LeakGuardProbe = leakGuardProbe,
        };
    }

    private static async Task<ModDnsHostCheckInfo> CheckDnsHostAsync(
        string host,
        DnsAnalyzeContext? dnsContext,
        CancellationToken cancellationToken)
    {
        var info = dnsContext?.Analyze(host);
        var sw = Stopwatch.StartNew();

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            var resolved = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
            sw.Stop();

            bool isFakeIp = resolved.Any(ip => TunnelHealth.IsFakeIp(ip));
            var addresses = resolved.Select(ip => ip.ToString()).ToList();

            return new ModDnsHostCheckInfo(
                host,
                addresses,
                isFakeIp,
                info?.Kind.ToString(),
                info?.ResolverLabel,
                info?.RealUpstreamLabel,
                Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                Error: null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new ModDnsHostCheckInfo(
                host,
                [],
                false,
                info?.Kind.ToString(),
                info?.ResolverLabel,
                info?.RealUpstreamLabel,
                Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                Error: "Таймаут разрешения DNS (4 с)");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new ModDnsHostCheckInfo(
                host,
                [],
                false,
                info?.Kind.ToString(),
                info?.ResolverLabel,
                info?.RealUpstreamLabel,
                Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                Error: LogSecrets.Scrub(ex.GetBaseException().Message));
        }
    }

    private static async Task<ModDnsUpstreamCheckInfo> ProbeUpstreamAsync(
        string role,
        string address,
        int? nic,
        CancellationToken cancellationToken)
    {
        var provider = DnsSurvey.ByAddress(address);
        if (provider is null)
            return new ModDnsUpstreamCheckInfo(role, address, DnsPath.ProviderName(address), null, null, "Адрес не найден в каталоге DoH/DoT-провайдеров.");

        try
        {
            var dohTask = DnsSurvey.DohAsync(provider, nic, cancellationToken);
            var dotTask = DnsSurvey.DotAsync(provider, nic, cancellationToken);
            var (dohMs, dohFail) = await dohTask.ConfigureAwait(false);
            var (dotMs, dotFail) = await dotTask.ConfigureAwait(false);

            var fails = new List<string>();
            if (!string.IsNullOrWhiteSpace(dohFail))
                fails.Add("DoH: " + dohFail);
            if (!string.IsNullOrWhiteSpace(dotFail))
                fails.Add("DoT: " + dotFail);

            return new ModDnsUpstreamCheckInfo(
                role,
                address,
                provider.Name,
                dohMs.HasValue ? Math.Round(dohMs.Value, 1) : null,
                dotMs.HasValue ? Math.Round(dotMs.Value, 1) : null,
                fails.Count == 0 ? null : string.Join("; ", fails));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new ModDnsUpstreamCheckInfo(
                role,
                address,
                provider.Name,
                null,
                null,
                LogSecrets.Scrub(ex.GetBaseException().Message));
        }
    }

    /// <summary>
    /// Проверяет реальный блок WFP порта 53 через внешний процесс <c>nslookup.exe</c>.
    /// Сокет из самого <c>NetZapret.exe</c> входит в исключения <see cref="KillSwitch.PlanDns"/>
    /// (нужно для замера провайдеров на вкладке DNS) и давал бы ложный пропуск.
    /// </summary>
    private static async Task<ModDnsLeakGuardProbeInfo> ProbeLeakGuardAsync(CancellationToken cancellationToken)
    {
        var targets = new[] { "8.8.8.8", "1.1.1.1" };
        const string ipv6Target = "2606:4700:4700::1111";
        var nslookup = Path.Combine(Environment.SystemDirectory, "nslookup.exe");

        if (!File.Exists(nslookup))
            return new ModDnsLeakGuardProbeInfo(Tested: false, AllBlocked: false, Details: ["nslookup.exe не найден в System32."]);

        var probeTasks = targets
            .Select(ip => ProbePort53ViaNslookupAsync(nslookup, ip, queryType: null, cancellationToken))
            .ToList();

        bool hasIpv6 = HasActiveHostIpv6();
        if (hasIpv6)
            probeTasks.Add(ProbePort53ViaNslookupAsync(nslookup, ipv6Target, queryType: "AAAA", cancellationToken));

        var results = await Task.WhenAll(probeTasks).ConfigureAwait(false);

        bool allBlocked = results.All(r => r.Blocked);
        var details = results.Select(r => r.Detail).ToList();
        if (!hasIpv6)
            details.Add($"[{ipv6Target}]:53 — пропущено (IPv6 на хосте не настроен)");

        return new ModDnsLeakGuardProbeInfo(Tested: true, AllBlocked: allBlocked, Details: details);
    }

    internal static bool HasActiveHostIpv6()
    {
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                    continue;

                if (ni.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                if (ni.Name.Contains("netzapret", StringComparison.OrdinalIgnoreCase)
                    || ni.Description.Contains("wintun", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
                {
                    var ip = unicast.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetworkV6)
                        continue;

                    if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv4MappedToIPv6)
                        continue;

                    var bytes = ip.GetAddressBytes();
                    // Исключаем локальные ULA (fc00::/7) и проверяем глобальный unicast (2000::/3).
                    if ((bytes[0] & 0xFE) == 0xFC)
                        continue;

                    if ((bytes[0] & 0xE0) == 0x20)
                        return true;
                }
            }
        }
        catch (Exception)
        {
        }

        return false;
    }

    private static async Task<(bool Blocked, string Detail)> ProbePort53ViaNslookupAsync(
        string nslookupPath,
        string targetIp,
        string? queryType,
        CancellationToken cancellationToken)
    {
        var label = targetIp.Contains(':') ? $"[{targetIp}]:53" : $"{targetIp}:53";
        var typeArg = string.IsNullOrWhiteSpace(queryType) ? string.Empty : $"-type={queryType} ";

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = nslookupPath,
                    Arguments = $"{typeArg}-timeout=2 -retry=1 example.com {targetIp}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };

            if (!proc.Start())
                return (false, $"{label} — не удалось запустить nslookup.exe");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch (Exception) { }
                return (true, $"{label} — нет ответа (таймаут nslookup: порт 53 заблокирован WFP или недоступен в сети)");
            }

            var output = (await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false));
            bool answered = ParseNslookupAnswered(output, targetIp);

            return answered
                ? (false, $"{label} — прошёл открытый UDP DNS (nslookup получил ответ)")
                : (true, $"{label} — нет ответа (таймаут nslookup: порт 53 заблокирован WFP или недоступен в сети)");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"{label} — ошибка пробы: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
        }
    }

    internal static bool ParseNslookupAnswered(string output, string? targetIp = null)
    {
        if (string.IsNullOrWhiteSpace(output))
            return false;

        bool sawAnswerHeader = false;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith("Name:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Имя:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("example.com", StringComparison.OrdinalIgnoreCase))
            {
                sawAnswerHeader = true;
                continue;
            }

            if (!sawAnswerHeader)
                continue;

            if (line.StartsWith("Address:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Addresses:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Адрес:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Адреса:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Независимо от языка ОС: любая строка после заголовка ответа с IP-адресом,
            // отличным от адреса самого опрашиваемого DNS-сервера, означает полученный ответ.
            // Сначала проверяем целиком, чтобы двоеточия в голом IPv6-адресе не обрезались как префикс метки.
            var candidate = IPAddress.TryParse(line, out _)
                ? line
                : (line.IndexOf(':') is int colon && colon >= 0 ? line[(colon + 1)..].Trim() : line);
            if (IPAddress.TryParse(candidate, out _)
                && (string.IsNullOrWhiteSpace(targetIp)
                    || !string.Equals(candidate, targetIp, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static IWebProxy? BuildTunnelProxyForReport()
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (!settings.NeedsProxy || !settings.HasTunnelExit || !EngineControl.IsRunning)
                return null;

            return EngineKeys.Current()?.Proxy(EnginePorts.CurrentHealthPort());
        }
        catch (Exception)
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Вспомогательные методы Extended2
    // -------------------------------------------------------------------------

    private static (string ServiceName, ServicePart Part)? FindServicePart(string serviceOrList, string? partName)
    {
        var query = serviceOrList.Trim();
        foreach (var srv in ServiceCatalog.All)
        {
            foreach (var part in srv.Parts)
            {
                if (string.Equals(part.List, query, StringComparison.OrdinalIgnoreCase))
                    return (srv.Name, part);

                if (string.Equals(srv.Name, query, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(partName)
                        || string.Equals(part.Name, partName.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return (srv.Name, part);
                }
            }
        }

        return null;
    }

    private static ModSiteFixResult MapSiteFixResult(SiteFixResult result, bool applied) =>
        new(
            result.Host,
            applied,
            result.Applied is { } am ? FormatRoutingMode(am) : null,
            result.Found is { } fm ? FormatRoutingMode(fm) : null,
            result.Recipe,
            result.RecipeId,
            result.Pinned,
            result.Ours,
            result.NeedsRestart,
            result.Summary,
            result.Advice,
            result.Steps.Select(s => new ModSiteFixStepInfo(s.Path, s.Works, s.Detail, s.Recipe)).ToList());

    private static string SanitizeExportFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw.Trim())
            sb.Append(invalid.Contains(c) || c is '/' or '\\' ? '_' : c);

        var cleaned = sb.ToString().Trim('.', ' ');
        if (cleaned.Length == 0)
            return $"route-{DateTime.Now:yyyyMMdd-HHmmss}";

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        if (IsReservedWindowsName(stem))
            cleaned = "_" + cleaned;

        return cleaned;
    }

    private static bool IsReservedWindowsName(string name) =>
        name.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";

    // -------------------------------------------------------------------------
    // Расширения 1.14+: UDP-рецепты, профили DNS, Discord, PageResources, TunnelServerDesync
    // -------------------------------------------------------------------------

    public IReadOnlyList<ModUdpRecipeInfo> ListUdpRecipes() =>
        UdpRecipeCatalog.All
            .Select(r => new ModUdpRecipeInfo(r.Id, r.Title, r.ShortTitle, r.What, r.Ports, r.IsGameFilter, r.IsPass))
            .ToList();

    public IReadOnlyList<ModDnsProfileInfo> ListDnsProfiles() =>
        AppSettings.Load(AppSettings.DefaultPath).DnsProfiles
            .Select(p => new ModDnsProfileInfo(p.Id, p.Name, p.Server, p.Type, p.ServerName, p.Path, p.Port, p.ViaTunnel))
            .ToList();

    public IReadOnlyList<ModModDnsResolverInfo> ListModDnsResolvers() =>
        CustomDnsResolvers.All
            .Select(r => new ModModDnsResolverInfo(r.Id, r.ModId, r.Name, r.ProtocolLabel, r.EndpointDisplay, r.IsLoopback, r.Note))
            .ToList();

    public ModActionResult SaveDnsProfile(
        string id,
        string name,
        string server,
        string type = "https",
        string? serverName = null,
        string? path = null,
        int? port = null,
        bool viaTunnel = false)
    {
        var input = new DnsProfile
        {
            Id = id ?? string.Empty,
            Name = name ?? string.Empty,
            Server = server ?? string.Empty,
            Type = string.IsNullOrWhiteSpace(type) ? "https" : type.Trim().ToLowerInvariant(),
            ServerName = serverName,
            Path = path,
            Port = port,
            ViaTunnel = viaTunnel,
        };

        if (!DnsProfiles.TryNormalize(input, out var normalized, out var error) || normalized is null)
            return new ModActionResult(false, error ?? "Некорректные параметры профиля DNS.");

        lock (_configEditSync)
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var list = settings.DnsProfiles
                .Where(p => !string.Equals(p.Id, normalized.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            list.Add(normalized);
            settings = settings with { DnsProfiles = list };
            settings.Save(AppSettings.DefaultPath);
        }

        _log($"сохранён профиль DNS «{normalized.Id}» ({normalized.Type}://{normalized.Server}, viaTunnel={normalized.ViaTunnel})");
        return new ModActionResult(
            true,
            $"Профиль DNS «{normalized.Name}» (id={normalized.Id}, {normalized.Type} {normalized.Server}) сохранён. Теперь его можно назначать в поле dns: правил маршрутов.",
            NeedsRestart: false);
    }

    public ModActionResult RemoveDnsProfile(string id)
    {
        var normalizedId = DnsProfiles.NormalizeId(id);
        if (string.IsNullOrWhiteSpace(normalizedId))
            return new ModActionResult(false, "Не указан идентификатор удаляемого профиля DNS.");

        bool removed;
        lock (_configEditSync)
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings.DnsProfiles
                .Where(p => !string.Equals(p.Id, normalizedId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            removed = next.Count < settings.DnsProfiles.Count;
            if (removed)
            {
                settings = settings with { DnsProfiles = next };
                settings.Save(AppSettings.DefaultPath);
            }
        }

        if (!removed)
            return new ModActionResult(false, $"Профиль DNS «{normalizedId}» не найден.");

        _log($"удалён профиль DNS «{normalizedId}»");
        return new ModActionResult(true, $"Профиль DNS «{normalizedId}» удалён.", NeedsRestart: true);
    }

    public async Task<ModDiscordCheckResult> CheckDiscordAsync(
        bool computeAutoTune = true,
        bool applyAutoTune = false,
        IReadOnlyList<string>? symptoms = null,
        CancellationToken cancellationToken = default)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var parsedSymptoms = ParseDiscordSymptoms(symptoms);

        DiscordProbeReport? report;
        DiscordDecision? decision = null;
        string? why;

        if (computeAutoTune)
        {
            (report, decision, why) = await DiscordTuneRun.TuneAsync(
                settings,
                parsedSymptoms,
                progress: null,
                cancellationToken,
                who: "MCP").ConfigureAwait(false);
        }
        else
        {
            (report, why) = await DiscordTuneRun.MeasureAsync(settings, cancellationToken).ConfigureAwait(false);
        }

        if (report is null)
        {
            return new ModDiscordCheckResult
            {
                Measured = false,
                Summary = why ?? "Замер Discord не выполнен.",
            };
        }

        bool applied = false;
        bool needsRestart = false;

        if (applyAutoTune && decision is not null && decision.Tune is not null)
        {
            IReadOnlyList<string>? appliedPinIds = null;
            if (decision.ServicePins.Count > 0)
            {
                var pinRes = DiscordTuneRun.ApplyServicePins(decision.ServicePins, haveIpV6: false);
                if (pinRes.Applied.Count > 0)
                    appliedPinIds = pinRes.Applied.Select(p => p.SolutionId).ToList();
            }

            CaptureWidth? newCapture = decision.SuggestCapturePreset ? CaptureWidth.Preset : null;
            lock (_configEditSync)
            {
                DiscordTuneRun.Save(
                    decision.Tune,
                    newCapture: newCapture,
                    appendVoiceSubnets: decision.NewVoiceSubnets.Count > 0 ? decision.NewVoiceSubnets : null,
                    who: "MCP",
                    appliedServicePins: appliedPinIds,
                    clearFakeSwaps: decision.ClearFakeSwaps.Count > 0 ? decision.ClearFakeSwaps : null);
            }

            applied = true;
            needsRestart = true;
            _log("автонастройка Discord применена через MCP: " + (decision.Tune.Summary ?? report.Totals));
        }

        var targets = report.Targets.Select(t => new ModDiscordTargetInfo(
            t.Kind.ToString(),
            t.Label,
            t.DnsHost,
            t.Port,
            t.Address,
            t.Tunnelled,
            t.Healthy,
            t.TcpOk,
            t.TlsOk,
            t.Tries,
            t.BestTlsMs,
            t.HttpStalled,
            t.QuicOk,
            t.QuicTries,
            t.AsideTcpOk,
            t.Detail)).ToList();

        var summary = why is not null
            ? $"{report.Totals} ({why})"
            : decision?.Tune?.Summary ?? report.Totals;

        return new ModDiscordCheckResult
        {
            Measured = report.MeasuredCount > 0 || report.TunnelledCount > 0 || report.Udp is not null,
            Summary = summary,
            DesyncActive = report.Desync,
            InternetReachable = report.InternetReachable,
            HealthyTargets = report.HealthyCount,
            MeasuredTargets = report.MeasuredCount,
            TunnelledTargets = report.TunnelledCount,
            QuicOk = report.QuicOk,
            QuicTries = report.QuicTries,
            UdpResponded = report.Udp?.Responded,
            UdpTarget = report.Udp?.Target,
            UdpDetail = report.Udp?.Detail,
            ForeignHosts = report.ForeignHosts,
            Targets = targets,
            DecisionReasons = decision?.Reasons ?? [],
            NothingLeftForDesync = decision?.NothingLeft == true,
            VoiceNeedsVpn = decision?.VoiceNeedsVpn == true,
            RecommendedTune = MapDiscordTune(decision?.Tune),
            Applied = applied,
            NeedsRestart = needsRestart,
        };
    }

    private static DiscordSymptoms ParseDiscordSymptoms(IReadOnlyList<string>? names)
    {
        if (names is null || names.Count == 0)
            return DiscordSymptoms.None;

        var flags = DiscordSymptoms.None;
        foreach (var raw in names)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var key = raw.Trim().ToLowerInvariant();
            if (Enum.TryParse<DiscordSymptoms>(raw.Trim(), ignoreCase: true, out var parsed))
            {
                flags |= parsed;
                continue;
            }

            flags |= key switch
            {
                "updates" or "startup" or "update" => DiscordSymptoms.StartupOrUpdates,
                "chat" or "chats" or "gateway" or "main" => DiscordSymptoms.ChatOrGateway,
                "media" or "images" or "cdn" or "pictures" => DiscordSymptoms.MediaOrImages,
                "voice" or "voice_connect" or "rtc" or "no_route" => DiscordSymptoms.VoiceConnect,
                "voice_unstable" or "lag" or "ping" or "lags" => DiscordSymptoms.VoiceUnstable,
                "all" => DiscordSymptoms.StartupOrUpdates | DiscordSymptoms.ChatOrGateway | DiscordSymptoms.MediaOrImages | DiscordSymptoms.VoiceConnect | DiscordSymptoms.VoiceUnstable,
                _ => DiscordSymptoms.None,
            };
        }

        return flags;
    }

    public async Task<ModPageResourcesResult> ProbePageResourcesAsync(
        string hostOrUrl,
        int limit = 12,
        CancellationToken cancellationToken = default)
    {
        var cleanHost = SiteFixer.HostOf(hostOrUrl) ?? hostOrUrl?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanHost))
        {
            return new ModPageResourcesResult
            {
                Host = hostOrUrl ?? string.Empty,
                FinalHost = hostOrUrl ?? string.Empty,
                PageError = "Некорректный домен или URL.",
            };
        }

        int safeLimit = Math.Clamp(limit, 1, 20);
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var (engine, _) = RuleSetExpander.LoadFor(settings);

        bool ThroughTunnelFor(string h)
        {
            var d = engine.Evaluate(Core.Connections.ConnectionEvent.Describe(h));
            return settings.Engines.Effective(d.Mode, settings.TunnelCarriesRoutes) == RoutingMode.Proxy;
        }

        var report = await PageResources.ScanAsync(
            cleanHost,
            ThroughTunnelFor,
            progress: null,
            cancellationToken,
            safeLimit).ConfigureAwait(false);

        var items = report.Items.Select(i =>
        {
            double? ms = i.Report.Tls.Elapsed > TimeSpan.Zero
                ? Math.Round(i.Report.Tls.Elapsed.TotalMilliseconds, 1)
                : (i.Report.Tcp.Elapsed > TimeSpan.Zero ? Math.Round(i.Report.Tcp.Elapsed.TotalMilliseconds, 1) : null);

            return new ModPageResourceItemInfo(
                i.Host,
                i.KindLabel,
                i.Occurrences,
                i.Broken,
                i.Report.Describe(),
                i.Report.Kind.ToString(),
                i.Report.Reach.ToString(),
                ms);
        }).ToList();

        return new ModPageResourcesResult
        {
            Host = report.Host,
            FinalHost = report.FinalHost,
            PageError = report.PageError,
            TotalFound = report.TotalFound,
            SkippedTrackers = report.SkippedTrackers,
            OpenCount = report.OpenCount,
            BrokenCount = report.Broken.Count,
            Items = items,
        };
    }

    public async Task<ModTunnelServerDesyncPickResult> PickTunnelServerDesyncAsync(
        string? serverTag = null,
        bool apply = false,
        CancellationToken cancellationToken = default)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var servers = LoadTaggedProxyServersForPicker();

        var pick = await TunnelServerDesyncPicker.PickAsync(
            settings,
            servers,
            progress: null,
            cancellationToken,
            explicitServerTag: string.IsNullOrWhiteSpace(serverTag) ? null : serverTag.Trim()).ConfigureAwait(false);

        bool applied = false;
        bool needsRestart = false;

        if (apply && pick.Found && !string.IsNullOrWhiteSpace(pick.RecipeId))
        {
            lock (_configEditSync)
            {
                var current = AppSettings.Load(AppSettings.DefaultPath);
                var next = current with
                {
                    TunnelServerDesync = true,
                    TunnelServerDesyncRecipe = pick.RecipeId,
                };
                next.Save(AppSettings.DefaultPath);
            }

            applied = true;
            needsRestart = true;
            _log($"десинк для серверов VPN включён через MCP: рецепт {pick.RecipeId}");
        }

        return new ModTunnelServerDesyncPickResult
        {
            Found = pick.Found,
            AlreadyWorksWithoutDesync = pick.AlreadyWorksWithoutDesync,
            RecipeId = pick.RecipeId,
            RecipeTitle = pick.RecipeTitle,
            ServerTag = pick.ServerTag,
            LatencyMs = pick.LatencyMs.HasValue ? Math.Round(pick.LatencyMs.Value, 1) : null,
            Applied = applied,
            NeedsRestart = needsRestart,
            Summary = LogSecrets.Scrub(pick.Summary),
            Steps = pick.Steps.Select(s => new ModTunnelServerDesyncPickStep(s.Label, s.Works, LogSecrets.Scrub(s.Detail))).ToList(),
        };
    }

    private static IReadOnlyList<ProxyServer> LoadTaggedProxyServersForPicker()
    {
        var list = new List<ProxyServer>();
        try
        {
            var book = SubscriptionBook.Load();
            var rawSources = new List<(string Name, IReadOnlyList<ProxyServer> Servers)>();

            foreach (var entry in book.Entries)
            {
                if (!entry.Working || string.IsNullOrWhiteSpace(entry.Url))
                    continue;

                var kept = SubscriptionPool.Kept(entry.Url);
                if (kept is not null)
                    rawSources.Add((entry.Name, kept.Value.Info.Servers));
            }

            if (book.PoolKeys.Count > 0)
            {
                var (parsed, _) = KeyRing.Parse(book.PoolKeys);
                if (parsed.Count > 0)
                    rawSources.Add((KeyRing.Name, parsed.Select(k => k.Server).ToList()));
            }

            var tags = SubscriptionPool.Tag(rawSources);
            for (int i = 0; i < rawSources.Count; i++)
            {
                var servers = rawSources[i].Servers;
                for (int j = 0; j < servers.Count; j++)
                    list.Add(servers[j] with { Tag = tags[i][j] });
            }
        }
        catch (Exception)
        {
        }

        return list;
    }
}
