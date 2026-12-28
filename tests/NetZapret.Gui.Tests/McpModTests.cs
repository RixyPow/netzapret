using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Gui.Mods;
using NetZapret.ModApi;
using NetZapret.McpMod;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class McpModTests
{
    private sealed class FakeAutomation : IModAutomation
    {
        public ModSettingsPatch? LastPatch { get; private set; }
        public ModSetRuleRequest? LastRule { get; private set; }
        public (string Program, bool AutoFill, string? DomainsMode, string? AddressesMode)? LastProgram { get; private set; }
        public ModAbaTestRequest? LastAba { get; private set; }
        public string? LastAdapterDnsMode { get; private set; }
        public (string Group, string Tag)? LastLiveSelect { get; private set; }
        public (string ModId, string ActionId, IReadOnlyDictionary<string, string?> Args)? LastModAction { get; private set; }
        public (string ServiceOrList, string Special, string? Pin)? LastSpecialRoute { get; private set; }
        public (string? Host, string? ServiceOrList, bool Telegram)? LastFixExtended { get; private set; }
        public string? LastSavedCustomDns { get; private set; }
        public (string Description, string? Contact, string? ArchivePath)? LastSentReport { get; private set; }
        public (string ServiceOrList, string? PartName, string Mode, string? Dns)? LastServiceRouteWithDns { get; private set; }
        public (string Name, string? Mode, string? Dns)? LastOwnListWithDns { get; private set; }
        public (string Name, string? Mode, string? Dns, string? Position)? LastOwnListWithPosition { get; private set; }
        public (string Program, string? DomainsMode, string? DomainsDns)? LastProgramWithDns { get; private set; }
        public (string Program, string? DomainsMode, string? DomainsDns, string? Position)? LastProgramWithPosition { get; private set; }
        public bool RouteConflictsChecked { get; private set; }
        public bool RouteOrderFixed { get; private set; }
        public (bool Survey, bool Router, IReadOnlyList<string>? TestHosts, bool TestUpstreams, bool TestLeakGuard)? LastDnsCheckExtended { get; private set; }
        public bool DnsInspected { get; private set; }
        public bool TunnelSettingsRead { get; private set; }
        public bool ServerMemoryCleared { get; private set; }
        public bool AutoRollbackArmed { get; private set; }
        public bool Confirmed { get; private set; }
        public bool RolledBack { get; private set; }

        public ModStatusSnapshot GetStatus() => new()
        {
            Version = "1.7.0",
            Mode = "Selective",
            EnginesDescription = "Гибрид",
            DesyncEnabled = true,
            TunnelEnabled = true,
            IgnoreExclusions = false,
            PresetName = "Universal V13 Lite",
            GameFilter = false,
            CaptureWidth = "Preset",
            SupervisorAlive = true,
            DnsVia = "Auto",
            DnsMode = "Split",
            DnsServer = "8.8.4.4",
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
            DesyncDnsVia = "Direct",
            DnsLeakGuard = true,
            DnsLeakGuardActive = true,
            AutoDesyncDirectDoh = true,
            UseRouterForLocalZones = true,
            DnsSummary = "Split · 77.88.8.8 / 1.1.1.1",
        };

        public ModSettingsSnapshot GetSettings() => new()
        {
            Mode = "Selective",
            DesyncEnabled = true,
            TunnelEnabled = true,
            PresetName = "Universal V13 Lite",
            CaptureWidth = "Preset",
            DnsVia = "Auto",
            DnsMode = "Split",
            DnsServer = "8.8.4.4",
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
            DesyncDnsVia = "Direct",
            DnsLeakGuard = true,
            DnsLeakGuardActive = true,
            AutoDesyncDirectDoh = true,
            UseRouterForLocalZones = true,
            RouterDnsAddress = "192.168.1.1",
            TlsFragment = "Off",
        };

        public IReadOnlyList<ModPresetInfo> ListPresets() => [new("Universal V13 Lite", true, false, false)];
        public IReadOnlyList<ModRecipeInfo> ListRecipes() => [new("seqovl-4pda", "4pda", "наложение", "", true, ["fake"])];
        public ModFakesCatalogInfo ListFakes(string? presetName = null) => new(presetName ?? "Universal V13 Lite", [], [], []);
        public IReadOnlyList<ModServerInfo> ListServers() => [new("DE-1", "Vless", "DE", "Sub", 45, "работает", false, true, false, [])];
        public IReadOnlyList<ModDnsProviderInfo> ListDnsProviders() => [new("Google", "Popular", "8.8.4.4", "dns.google", true, null)];
        public IReadOnlyList<string> ListDnsCryptModes() => ["dnscrypt", "anonymized", "odoh"];
        public ModLogsResult ReadLogs(string source, int maxLines = 120, string? filter = null) => new(source, null, 1, ["ok"]);
        public ModWatchResult ReadWatch(int maxEntries = 100, string? processFilter = null, string? hostFilter = null, string? modeFilter = null) => new(true, 0, [], []);
        public string GetNetworkSnapshot() => "snapshot";
        public IReadOnlyList<ModServicePartInfo> ListServices(string? filter = null) => [];
        public IReadOnlyList<ModUserRuleInfo> ListUserRules() => [];
        public ModActionResult SetUserRule(ModSetRuleRequest request) { LastRule = request; return new(true, "rule saved", true); }
        public ModActionResult RemoveUserRule(string? match = null, string? value = null, int? index = null) => new(true, "removed", true);
        public ModActionResult MoveUserRule(int fromIndex, int toIndex) => new(true, "moved", true);
        public ModActionResult ToggleUserRule(int index, bool? enabled = null) => new(true, "toggled", true);
        public ModActionResult SetServicePartRoute(string serviceOrList, string? partName, string mode, string? recipe = null, string? server = null) => new(true, "service updated", true);
        public IReadOnlyList<ModProgramRouteInfo> ListProgramRoutes() => [];

        public ModActionResult AddProgramRoute(string programExe, bool autoFill = true, string? domainsMode = null, string? addressesMode = null, string? domainsRecipe = null, string? server = null, IReadOnlyList<string>? initialDomains = null, IReadOnlyList<string>? initialAddresses = null)
        {
            LastProgram = (programExe, autoFill, domainsMode, addressesMode);
            return new(true, $"added {programExe}", true);
        }

        public ModActionResult UpdateProgramRoute(string programExe, bool? autoFill = null, string? domainsMode = null, string? addressesMode = null, string? domainsRecipe = null, string? server = null, IReadOnlyList<string>? addDomains = null, IReadOnlyList<string>? removeDomains = null, IReadOnlyList<string>? addAddresses = null, IReadOnlyList<string>? removeAddresses = null)
            => new(true, $"updated {programExe}", true);

        public ModActionResult RemoveProgramRoute(string programExe) => new(true, "removed", true);
        public IReadOnlyList<ModOwnListInfo> ListOwnLists() => [];
        public ModActionResult SaveOwnList(string name, IReadOnlyList<string> entries, bool replace = false, string? mode = null, string? recipe = null, string? server = null) => new(true, "saved", true);
        public ModActionResult RemoveOwnList(string name) => new(true, "removed", true);
        public ModActionResult UpdateSettings(ModSettingsPatch patch) { LastPatch = patch; return new(true, "settings saved", true); }
        public ModActionResult SaveServerPool(string? poolId, string name, IReadOnlyList<string>? servers = null, string? preferredServer = null, bool clearPreferred = false) => new(true, "pool saved", true);
        public ModActionResult RemoveServerPool(string poolId) => new(true, "pool removed", true);
        public ModActionResult SetServerAutoPickExcluded(string serverTag, bool excluded) => new(true, "ok", true);
        public ModDoctorReport RunDoctor() => new("ok", 0, 0, 5, []);
        public ModWhereResult ExplainRoute(string target) => new(target, ["в правилах: десинк"]);

        public TimeSpan ProbeDelay { get; set; } = TimeSpan.Zero;

        public async Task<ModProbeResult> ProbeSiteAsync(string host, string mode = "auto", string? pinnedIp = null, CancellationToken cancellationToken = default)
        {
            if (ProbeDelay > TimeSpan.Zero)
                await Task.Delay(ProbeDelay, cancellationToken);

            return new ModProbeResult
            {
                Host = host,
                ProbeMode = mode,
                Opens = true,
                Kind = "None",
                Verdict = "доступен",
                Tcp = "ок",
                Tls = "TLS 1.3",
                Data = "ок",
                DnsSpoof = "Honest",
                AnsweredIp = pinnedIp ?? "1.1.1.1",
            };
        }

        public Task<ModBatchProbeResult> ProbeBatchAsync(IReadOnlyList<string> hosts, string mode = "auto", CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModBatchProbeResult([], []));

        public Task<ModDnsCheckResult> CheckDnsAsync(bool surveyProviders = false, bool checkRouter = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModDnsCheckResult(["8.8.4.4"], false, null, [], []));

        public ModAdapterDnsStatus GetAdapterDns() =>
            new(LastAdapterDnsMode ?? "Keep", ["8.8.4.4"], null, null, [new(1, "Wi-Fi", [], [], false)]);

        public Task<ModAdapterDnsApplyResult> SetAdapterDnsAsync(string mode, CancellationToken cancellationToken = default)
        {
            LastAdapterDnsMode = mode;
            return Task.FromResult(new ModAdapterDnsApplyResult(true, mode, ["Wi-Fi"], [], null, $"applied {mode}"));
        }

        public Task<ModYoutubeCheckResult> CheckYoutubeAsync(bool computeAutoTune = true, bool applyAutoTune = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModYoutubeCheckResult(true, "ok", null, 10, 10, 8, [], false, null, applyAutoTune));

        public Task<ModServerProbeResult> CheckServerAsync(string serverTag, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModServerProbeResult(serverTag, true, 42, "DE", "1.2.3.4", "ok"));

        public Task<ModSpeedTestResult> RunSpeedTestAsync(bool throughTunnel = false, int seconds = 5, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModSpeedTestResult(throughTunnel, 20, 2, 100, 80, 1000, 1000, "RU", "DME", null));

        public Task<ModSiteFixResult> FixSiteAsync(string hostOrUrl, bool apply = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModSiteFixResult(hostOrUrl, apply, apply ? "proxy" : null, "proxy", null, null, null, null, true, "ok", null, []));

        public Task<ModActionResult> StartEnginesAsync(string reason, CancellationToken cancellationToken = default) => Task.FromResult(new ModActionResult(true, "started"));
        public Task<ModActionResult> StopEnginesAsync(string reason, CancellationToken cancellationToken = default) => Task.FromResult(new ModActionResult(true, "stopped"));
        public Task<ModActionResult> RestartEnginesAsync(string reason, CancellationToken cancellationToken = default) => Task.FromResult(new ModActionResult(true, "restarted"));
        public ModSnapshotInfo CreateSnapshot(string label) => new("snap-1", label, DateTime.UtcNow);
        public IReadOnlyList<ModSnapshotInfo> ListSnapshots() => [new("snap-1", "test", DateTime.UtcNow)];

        public Task<ModActionResult> RollbackSnapshotAsync(string? snapshotId = null, bool restartEngines = true, CancellationToken cancellationToken = default)
        {
            RolledBack = true;
            return Task.FromResult(new ModActionResult(true, "rolled back"));
        }

        public ModPendingConfirmInfo ArmAutoRollback(string snapshotId, string reason, int timeoutSeconds = 90)
        {
            AutoRollbackArmed = true;
            return new(snapshotId, reason, DateTime.UtcNow.AddSeconds(timeoutSeconds), timeoutSeconds);
        }

        public ModPendingConfirmInfo? GetPendingConfirmation() =>
            AutoRollbackArmed && !Confirmed ? new("snap-1", "test", DateTime.UtcNow.AddSeconds(60), 60) : null;

        public ModActionResult ConfirmPendingChange()
        {
            Confirmed = true;
            return new(true, "confirmed");
        }

        public Task<ModAbaTestResult> RunAbaTestAsync(ModAbaTestRequest request, CancellationToken cancellationToken = default)
        {
            LastAba = request;
            return Task.FromResult(new ModAbaTestResult
            {
                Ok = true,
                Hypothesis = request.Hypothesis,
                RolledBackToA = true,
                Verdict = "B_BETTER",
                Summary = "B лучше",
            });
        }

        public IReadOnlyList<ModCustomDnsInfo> ListCustomDns() =>
            [new("MyDNS", "1.2.3.4", null, "dns.example.com", "/dns-query", true, "свой")];

        public Task<ModActionResult> SaveCustomDnsAsync(string? name, string? address, string? secondary = null, string? dohName = null, string? dohPath = null, bool intermediary = false, CancellationToken cancellationToken = default)
        {
            LastSavedCustomDns = $"{name}:{address}:{dohName}:{intermediary}";
            return Task.FromResult(new ModActionResult(true, "custom dns saved"));
        }

        public ModActionResult RemoveCustomDns(string address) => new(true, $"removed {address}");

        public IReadOnlyList<ModHostsBackupInfo> ListHostsBackups() =>
            [new("hosts.netzapret-20261205-010000.bak", 1024, DateTime.UtcNow)];

        public Task<ModActionResult> RestoreHostsBackupAsync(string fileName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModActionResult(true, $"restored {fileName}", NeedsRestart: true));

        public ModActionResult SetServicePartSpecialRoute(string serviceOrList, string? partName, string special, string? pin = null, string? recipe = null)
        {
            LastSpecialRoute = (serviceOrList, special, pin);
            return new(true, $"special {special} set", NeedsRestart: true);
        }

        public Task<ModSiteFixResult> FixSiteExtendedAsync(string? hostOrUrl, string? serviceOrList = null, bool telegram = false, bool apply = false, CancellationToken cancellationToken = default)
        {
            LastFixExtended = (hostOrUrl, serviceOrList, telegram);
            return Task.FromResult(new ModSiteFixResult(hostOrUrl, apply, null, "desync", null, null, null, null, false, telegram ? "tg ok" : "ext ok", null, []));
        }

        public ModPresetInspectResult InspectPreset(string? presetName = null, string? matchHost = null) =>
            new(true, "ok", presetName ?? "Universal V13 Lite", "Universal V13 Lite.txt", true, [], [new(1, "YouTube", ["lists/youtube.txt"], [], ["fake"], false)], matchHost, matchHost is null ? null : "#1 YouTube");

        public Task<ModWinwsDryRunResult> DryRunWinwsAsync(string? presetName = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModWinwsDryRunResult(true, 0, presetName ?? "Universal V13 Lite", 42, "dry-run ok"));

        public ModActionResult ManagePresetFile(string action, string presetName, string? newName = null) =>
            new(true, $"{action} {presetName} -> {newName}");

        public Task<ModLiveTunnelState> GetLiveTunnelStateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModLiveTunnelState(true, "rule", 1000, 2000, [new("proxy", "DE-1", 2, ["DE-1", "NL-1"], new Dictionary<string, double> { ["DE-1"] = 42 })], null));

        public Task<ModActionResult> SelectLiveServerAsync(string group, string serverTag, CancellationToken cancellationToken = default)
        {
            LastLiveSelect = (group, serverTag);
            return Task.FromResult(new ModActionResult(true, $"selected {serverTag} in {group}"));
        }

        public Task<ModSupportReportResult> CreateSupportReportAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModSupportReportResult(true, "reports\\netzapret-report-test.zip", 4096, ["summary.txt"], "ok"));

        public ModRouteBundleResult ExportRouteBundle(string serviceOrFolder, string? fileName = null) =>
            new(true, "exported", "reports\\discord.yaml", $"папка «{serviceOrFolder}»", [new("Discord", "export", "VPN", null)], "export: netzapret-route");

        public ModRouteBundleResult ImportRouteBundle(string filePath, bool apply = false) =>
            new(true, apply ? "applied" : "preview", filePath, "папка «Discord»", [new("Discord", "Replace", "VPN", null)], null);

        public Task<ModUpdatesStatus> CheckUpdatesAndCatalogAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModUpdatesStatus("1.7.2", "1.7.2", false, null, "Online", [new("adblock", "AdBlock (DNS)", "RixyPow", "Official", "1.0.2", "1.0.1", true, true, 38000, "desc", null)], null));

        public Task<ModActionResult> InstallCatalogModAsync(string modId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModActionResult(true, $"installed {modId}"));

        public IReadOnlyList<ModRegisteredActionInfo> ListModActions() =>
        [
            new("adblock", "AdBlock (DNS)", "check_domain", "Проверить домен", "Проверка домена в AdBlock", false, [new("domain", "string", "Домен", true)]),
            new("adblock", "AdBlock (DNS)", "allow_domain", "Добавить исключение", "Белый список AdBlock", true, [new("domain", "string", "Домен", true)]),
        ];

        public Task<ModAutomationActionResult> InvokeModActionAsync(string modId, string actionId, IReadOnlyDictionary<string, string?> arguments, CancellationToken cancellationToken = default)
        {
            LastModAction = (modId, actionId, arguments);
            return Task.FromResult(new ModAutomationActionResult(true, $"invoked {modId}:{actionId}", "{\"ok\":true}"));
        }

        public Task<ModReportSendResult> SendSupportReportAsync(
            string description,
            string? contact = null,
            string? archivePath = null,
            CancellationToken cancellationToken = default)
        {
            LastSentReport = (description, contact, archivePath);
            return Task.FromResult(new ModReportSendResult(
                Sent: true,
                ViaTunnel: false,
                ArchivePath: archivePath ?? "reports\\netzapret-report-auto.zip",
                TicketId: "T-20261209-1",
                Version: "NetZapret 1.8.1",
                Mode: "Гибрид",
                Isp: "AS12345 TestISP (RU)",
                ErrorCodes: "NZ-TLS-01",
                Message: "Отчёт отправлен разработчику. Номер обращения: T-20261209-1."));
        }

        public ModTunnelSettingsSnapshot GetTunnelSettings()
        {
            TunnelSettingsRead = true;
            return new ModTunnelSettingsSnapshot
            {
                Mode = "Selective",
                TunnelEnabled = true,
                TunnelBypassPrograms = ["steam.exe"],
                TlsFragment = "Records",
                VerifyTraffic = true,
                ExitCheckSeconds = 60,
                FullCheckMinutes = 20,
                AutoPickPerEntry = 2,
                PingUrl = Ping.Cloudflare,
                PingTimeoutSeconds = 5,
                MeasureOnStart = true,
                RefreshSubscriptionWhenNoLiveExits = true,
                ServerMemoryDays = 7,
                ServerMemoryCount = 12,
                Notes = [],
            };
        }

        public ModActionResult ClearServerMemory()
        {
            ServerMemoryCleared = true;
            return new(true, "memory cleared", NeedsRestart: true);
        }

        public ModDnsInspectResult InspectDnsConfig()
        {
            DnsInspected = true;
            return new ModDnsInspectResult
            {
                ConfigPath = "runtime\\singbox.json",
                ConfigExists = true,
                DnsMode = "Split",
                DnsSummary = "Split · 77.88.8.8 / 1.1.1.1",
                CompiledServers =
                [
                    new("dns-direct", "https", "77.88.8.8", null, "common.dot.dns.yandex.net"),
                    new("dns-tunnel", "https", "1.1.1.1", "auto", "cloudflare-dns.com"),
                    new("dns-profile-custom-direct-77_88_8_8", "https", "77.88.8.8", null, "common.dot.dns.yandex.net"),
                ],
                HasPlaintextTcpFallback = false,
                RuleCount = 12,
                ProfileTags = ["dns-profile-custom-direct-77_88_8_8"],
                DohDesyncEnabled = true,
                DohDesyncConfiguredHosts = ["dns.google"],
                DohDesyncFileHosts = ["dns.google"],
                DohDesyncInWinwsArgs = true,
                DnsLeakGuardActive = true,
                WatchdogNotice = null,
            };
        }

        public Task<ModDnsCheckResult> CheckDnsExtendedAsync(
            bool surveyProviders = false,
            bool checkRouter = false,
            IReadOnlyList<string>? testHosts = null,
            bool testActiveUpstreams = false,
            bool testLeakGuard = false,
            CancellationToken cancellationToken = default)
        {
            LastDnsCheckExtended = (surveyProviders, checkRouter, testHosts, testActiveUpstreams, testLeakGuard);
            var hostResults = (testHosts ?? [])
                .Select(h => new ModDnsHostCheckInfo(
                    h,
                    [h.Contains("discord", StringComparison.OrdinalIgnoreCase) ? "198.18.0.5" : "77.88.55.242"],
                    h.Contains("discord", StringComparison.OrdinalIgnoreCase),
                    h.Contains("discord", StringComparison.OrdinalIgnoreCase) ? "FakeIp" : "Direct",
                    h.Contains("discord", StringComparison.OrdinalIgnoreCase) ? "fakeip · Cloudflare · 1.1.1.1 (VPN)" : "Yandex · 77.88.8.8 (прям.)",
                    h.Contains("discord", StringComparison.OrdinalIgnoreCase) ? "Cloudflare · 1.1.1.1 (VPN)" : null,
                    12.5,
                    null))
                .ToList();

            var upstreams = testActiveUpstreams
                ? new List<ModDnsUpstreamCheckInfo>
                {
                    new("direct", "77.88.8.8", "Yandex", 14.2, 18.0, null),
                    new("tunnel", "1.1.1.1", "Cloudflare", 22.1, 25.4, null),
                }
                : [];

            var leak = testLeakGuard
                ? new ModDnsLeakGuardProbeInfo(true, true, ["8.8.8.8:53 — заблокирован (AccessDenied)", "1.1.1.1:53 — заблокирован (AccessDenied)"])
                : null;

            return Task.FromResult(new ModDnsCheckResult(["8.8.4.4"], false, null, [], [])
            {
                HostResults = hostResults,
                UpstreamChecks = upstreams,
                LeakGuardProbe = leak,
            });
        }

        public ModActionResult SetServicePartRouteWithDns(string serviceOrList, string? partName, string mode, string? recipe = null, string? server = null, string? dns = null)
        {
            LastServiceRouteWithDns = (serviceOrList, partName, mode, dns);
            return new(true, $"service updated (dns={dns})", true);
        }

        public (string Service, string? Part, string Mode, string? UdpRecipe)? LastServiceRouteExtended { get; private set; }
        public (bool Compute, bool Apply, IReadOnlyList<string>? Symptoms)? LastDiscordCheck { get; private set; }
        public (string Host, int Limit)? LastPageResources { get; private set; }
        public (string? ServerTag, bool Apply)? LastTunnelServerDesyncPick { get; private set; }
        public (string Id, string Name, string Server, string Type, bool ViaTunnel)? LastSavedDnsProfile { get; private set; }
        public string? LastRemovedDnsProfile { get; private set; }

        public IReadOnlyList<ModUdpRecipeInfo> ListUdpRecipes() =>
            [new("game-filter", "Точечный Game Filter", "Game Filter", "Игровой TCP+UDP", "1024-65535", true, false), new("pass", "Не трогать UDP", "Щит UDP", "Пропуск UDP", "*", false, true)];

        public ModActionResult SetServicePartRouteExtended(string serviceOrList, string? partName, string mode, string? recipe = null, string? udpRecipe = null, string? server = null, string? dns = null)
        {
            LastServiceRouteExtended = (serviceOrList, partName, mode, udpRecipe);
            return new(true, $"service updated (udp={udpRecipe})", true);
        }

        public IReadOnlyList<ModDnsProfileInfo> ListDnsProfiles() =>
            [new("yandex-doh", "Яндекс DoH", "77.88.8.8", "https", "common.dot.dns.yandex.net", "/dns-query", null, false)];

        public IReadOnlyList<ModModDnsResolverInfo> ListModDnsResolvers() =>
            [new("adblock:local", "adblock", "AdBlock Local", "UDP", "127.0.0.1:5353", true, "Тест")];

        public ModActionResult SaveDnsProfile(string id, string name, string server, string type = "https", string? serverName = null, string? path = null, int? port = null, bool viaTunnel = false)
        {
            LastSavedDnsProfile = (id, name, server, type, viaTunnel);
            return new(true, $"profile {id} saved");
        }

        public ModActionResult RemoveDnsProfile(string id)
        {
            LastRemovedDnsProfile = id;
            return new(true, $"profile {id} removed", NeedsRestart: true);
        }

        public Task<ModDiscordCheckResult> CheckDiscordAsync(bool computeAutoTune = true, bool applyAutoTune = false, IReadOnlyList<string>? symptoms = null, CancellationToken cancellationToken = default)
        {
            LastDiscordCheck = (computeAutoTune, applyAutoTune, symptoms);
            return Task.FromResult(new ModDiscordCheckResult
            {
                Measured = true,
                Summary = "TCP/TLS 8 из 8, UDP ок (42 мс)",
                DesyncActive = true,
                HealthyTargets = 8,
                MeasuredTargets = 8,
                UdpResponded = true,
                Applied = applyAutoTune,
                NeedsRestart = applyAutoTune,
            });
        }

        public Task<ModPageResourcesResult> ProbePageResourcesAsync(string hostOrUrl, int limit = 12, CancellationToken cancellationToken = default)
        {
            LastPageResources = (hostOrUrl, limit);
            return Task.FromResult(new ModPageResourcesResult
            {
                Host = hostOrUrl,
                FinalHost = hostOrUrl,
                TotalFound = 2,
                OpenCount = 1,
                BrokenCount = 1,
                Items = [new("image.tmdb.org", "медиа", 14, true, "обрыв TLS", "Tls", "Closed", null)],
            });
        }

        public Task<ModTunnelServerDesyncPickResult> PickTunnelServerDesyncAsync(string? serverTag = null, bool apply = false, CancellationToken cancellationToken = default)
        {
            LastTunnelServerDesyncPick = (serverTag, apply);
            return Task.FromResult(new ModTunnelServerDesyncPickResult
            {
                Found = true,
                RecipeId = "multidisorder",
                RecipeTitle = "Разрез приветствия (multidisorder)",
                ServerTag = serverTag ?? "DE #1",
                LatencyMs = 112.0,
                Applied = apply,
                NeedsRestart = apply,
                Summary = "Подошёл multidisorder (112 мс)",
                Steps = [new("multidisorder", true, "112 мс")],
            });
        }

        public ModActionResult SaveOwnListWithDns(string name, IReadOnlyList<string> entries, bool replace = false, string? mode = null, string? recipe = null, string? server = null, string? dns = null)
        {
            LastOwnListWithDns = (name, mode, dns);
            return new(true, $"own list saved (dns={dns})", true);
        }

        public ModActionResult AddProgramRouteWithDns(string programExe, bool autoFill = true, string? domainsMode = null, string? addressesMode = null, string? domainsRecipe = null, string? server = null, IReadOnlyList<string>? initialDomains = null, IReadOnlyList<string>? initialAddresses = null, string? domainsDns = null)
        {
            LastProgram = (programExe, autoFill, domainsMode, addressesMode);
            LastProgramWithDns = (programExe, domainsMode, domainsDns);
            return new(true, $"added {programExe} (dns={domainsDns})", true);
        }

        public ModActionResult UpdateProgramRouteWithDns(string programExe, bool? autoFill = null, string? domainsMode = null, string? addressesMode = null, string? domainsRecipe = null, string? server = null, IReadOnlyList<string>? addDomains = null, IReadOnlyList<string>? removeDomains = null, IReadOnlyList<string>? addAddresses = null, IReadOnlyList<string>? removeAddresses = null, string? domainsDns = null)
        {
            LastProgramWithDns = (programExe, domainsMode, domainsDns);
            return new(true, $"updated {programExe} (dns={domainsDns})", true);
        }

        public ModActionResult SaveOwnListWithPosition(string name, IReadOnlyList<string> entries, bool replace = false, string? mode = null, string? recipe = null, string? server = null, string? dns = null, string? position = null)
        {
            LastOwnListWithPosition = (name, mode, dns, position);
            return new(true, $"own list saved (dns={dns}, position={position})", true);
        }

        public ModActionResult AddProgramRouteWithPosition(string programExe, bool autoFill = true, string? domainsMode = null, string? addressesMode = null, string? domainsRecipe = null, string? server = null, IReadOnlyList<string>? initialDomains = null, IReadOnlyList<string>? initialAddresses = null, string? domainsDns = null, string? position = null)
        {
            LastProgramWithPosition = (programExe, domainsMode, domainsDns, position);
            return new(true, $"added {programExe} (position={position})", true);
        }

        public ModRouteConflictsResult CheckRouteConflicts()
        {
            RouteConflictsChecked = true;
            var sample = new ModRouteShadowConflictInfo("Subdomain", 2, "domain", "*.bm1.osu.ppy.sh", "bm1.osu.ppy.sh", 1, "domain", "*.osu.ppy.sh", "osu.ppy.sh", true, true, "Перекрывается правилом #1");
            return new(2, 0, [], [sample], [], true);
        }

        public ModFixRouteOrderResult FixRouteOrder()
        {
            RouteOrderFixed = true;
            return new(true, 1, [], [], "Переставлено правил: 1.", NeedsRestart: true);
        }
    }

    [Fact]
    public async Task Protocol_InitializeAndToolsList_ExposesFullNetZapretCapabilities()
    {
        var api = new FakeAutomation();
        var settings = new McpSettings { AllowReadAndDiagnostics = true, AllowNetworkTestsAndAba = true, AllowControlAndEdits = true };
        var handler = new McpProtocolHandler(api, () => settings, "1.7.0");

        var initJson = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", CancellationToken.None);
        Assert.NotNull(initJson);
        var init = JsonNode.Parse(initJson)!;
        Assert.Equal(McpProtocolHandler.ProtocolVersion, init["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(McpProtocolHandler.ModVersion, init["result"]!["serverInfo"]!["version"]!.GetValue<string>());
        var instructions = init["result"]!["instructions"]!.GetValue<string>();
        Assert.Contains("add_program_route", instructions);
        Assert.Contains("VPN всегда последним", instructions);
        Assert.Contains("seqovl-4pda", instructions);
        Assert.Contains("list_mod_actions", instructions);
        Assert.Contains("manage_tunnel_settings", instructions);
        Assert.Contains("send_support_report", instructions);
        Assert.Contains("inspect_dns", instructions);
        Assert.Contains("manage_snapshots(action=\"confirm\")", instructions);
        Assert.DoesNotContain("confirm_change", instructions);

        var toolsJson = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", CancellationToken.None);
        var toolNodes = JsonNode.Parse(toolsJson!)!["result"]!["tools"]!.AsArray();
        var tools = toolNodes
            .Select(t => t!["name"]!.GetValue<string>())
            .ToHashSet();

        Assert.Equal(65, tools.Count);
        Assert.All(toolNodes, node =>
        {
            var ann = node!["annotations"] as JsonObject;
            Assert.NotNull(ann);
            Assert.True(ann!.ContainsKey("readOnlyHint"));
            Assert.True(ann.ContainsKey("destructiveHint"));
            Assert.True(ann.ContainsKey("idempotentHint"));
            Assert.True(ann.ContainsKey("openWorldHint"));
        });
        Assert.Contains("get_status", tools);
        Assert.Contains("check_discord", tools);
        Assert.Contains("probe_page_resources", tools);
        Assert.Contains("pick_tunnel_server_desync", tools);
        Assert.Contains("check_route_conflicts", tools);
        Assert.Contains("fix_route_order", tools);
        Assert.Contains("add_program_route", tools);
        Assert.Contains("update_program_route", tools);
        Assert.Contains("set_user_rule", tools);
        Assert.Contains("update_settings", tools);
        Assert.Contains("aba_test", tools);
        Assert.Contains("probe_site", tools);
        Assert.Contains("run_blockcheck", tools);
        Assert.Contains("capture_watch", tools);
        Assert.Contains("control_watch", tools);
        Assert.Contains("get_adapter_dns", tools);
        Assert.Contains("set_adapter_dns", tools);
        Assert.Contains("get_hosts_and_pins", tools);
        Assert.Contains("check_and_refresh_pins", tools);
        Assert.Contains("manage_hosts_pins", tools);
        Assert.Contains("get_tg_proxy_status", tools);
        Assert.Contains("control_tg_proxy", tools);
        Assert.Contains("list_mods", tools);
        Assert.Contains("set_mod_enabled", tools);
        Assert.Contains("control_engines", tools);
        Assert.Contains("manage_snapshots", tools);
        Assert.Contains("manage_custom_dns", tools);
        Assert.Contains("restore_hosts_backup", tools);
        Assert.Contains("inspect_preset", tools);
        Assert.Contains("inspect_dns", tools);
        Assert.Contains("get_live_tunnel", tools);
        Assert.Contains("select_live_server", tools);
        Assert.Contains("create_support_report", tools);
        Assert.Contains("manage_route_bundles", tools);
        Assert.Contains("check_updates", tools);
        Assert.Contains("list_mod_actions", tools);
        Assert.Contains("invoke_mod_action", tools);
        Assert.Contains("send_support_report", tools);
        Assert.Contains("manage_tunnel_settings", tools);

        var resJson = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":3,"method":"resources/list"}""", CancellationToken.None);
        var resources = JsonNode.Parse(resJson!)!["result"]!["resources"]!.AsArray()
            .Select(r => r!["uri"]!.GetValue<string>())
            .ToHashSet();
        Assert.Contains("netzapret://tunnel/settings", resources);
        Assert.Contains("netzapret://dns/config", resources);

        var promptsJson = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":4,"method":"prompts/list"}""", CancellationToken.None);
        var prompts = JsonNode.Parse(promptsJson!)!["result"]!["prompts"]!.AsArray()
            .Select(p => p!["name"]!.GetValue<string>())
            .ToHashSet();
        Assert.Contains("send_bug_report", prompts);
        Assert.Contains("diagnose_dns", prompts);
    }

    [Fact]
    public async Task Protocol_EnforcesPermissionScopes()
    {
        var api = new FakeAutomation();
        var settings = new McpSettings
        {
            AllowReadAndDiagnostics = true,
            AllowNetworkTestsAndAba = false,
            AllowControlAndEdits = false,
        };
        var handler = new McpProtocolHandler(api, () => settings);

        // Чтение разрешено.
        var okJson = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_status","arguments":{}}}""", CancellationToken.None);
        Assert.False(JsonNode.Parse(okJson!)!["result"]!["isError"]!.GetValue<bool>());

        // A/B/A запрещён при выключенных сетевых тестах.
        var abaDenied = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"aba_test","arguments":{"hypothesis":"test","targets":["example.com"]}}}""", CancellationToken.None);
        Assert.True(JsonNode.Parse(abaDenied!)!["result"]!["isError"]!.GetValue<bool>());

        // Правка Game Filter запрещена при выключенном управлении.
        var editDenied = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"update_settings","arguments":{"gameFilter":true}}}""", CancellationToken.None);
        Assert.True(JsonNode.Parse(editDenied!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Null(api.LastPatch);

        // Правка AdapterDns тоже запрещена при выключенном управлении, а чтение разрешено.
        var getAdapter = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_adapter_dns","arguments":{}}}""", CancellationToken.None);
        Assert.False(JsonNode.Parse(getAdapter!)!["result"]!["isError"]!.GetValue<bool>());
        var setAdapterDenied = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"set_adapter_dns","arguments":{"mode":"Resolver"}}}""", CancellationToken.None);
        Assert.True(JsonNode.Parse(setAdapterDenied!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Null(api.LastAdapterDnsMode);

        // Новые права: чтение hosts/tg/mods/live/preset/actions разрешено, а правки и сетевые проверки — запрещены.
        foreach (var readCall in new[]
        {
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"get_hosts_and_pins","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"get_tg_proxy_status","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"list_mods","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"list_mod_actions","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"get_live_tunnel","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"inspect_preset","arguments":{"action":"inspect","matchHost":"youtube.com"}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"inspect_preset","arguments":{"action":"dry_run"}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"inspect_dns","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"manage_custom_dns","arguments":{"action":"list"}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"restore_hosts_backup","arguments":{"action":"list"}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"create_support_report","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"manage_route_bundles","arguments":{"action":"export","serviceOrFolder":"Discord"}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"invoke_mod_action","arguments":{"modId":"adblock","actionId":"check_domain","arguments":{"domain":"ads.example.com"}}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"get"}}}""",
        })
        {
            var r = await handler.HandleJsonAsync(readCall, CancellationToken.None);
            Assert.False(JsonNode.Parse(r!)!["result"]!["isError"]!.GetValue<bool>(), readCall + " -> " + r);
        }

        foreach (var denied in new[]
        {
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"run_blockcheck","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"capture_watch","arguments":{"durationSeconds":5}}}""",
            """{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"manage_hosts_pins","arguments":{"action":"unpin","names":["example.com"]}}}""",
            """{"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"name":"set_mod_enabled","arguments":{"modId":"molt","enabled":false}}}""",
            """{"jsonrpc":"2.0","id":15,"method":"tools/call","params":{"name":"control_watch","arguments":{"action":"start"}}}""",
            """{"jsonrpc":"2.0","id":16,"method":"tools/call","params":{"name":"select_live_server","arguments":{"group":"proxy","serverTag":"NL-1"}}}""",
            """{"jsonrpc":"2.0","id":17,"method":"tools/call","params":{"name":"manage_custom_dns","arguments":{"action":"save","name":"Test","address":"1.1.1.1"}}}""",
            """{"jsonrpc":"2.0","id":18,"method":"tools/call","params":{"name":"restore_hosts_backup","arguments":{"action":"restore","fileName":"hosts.netzapret-20261205-010000.bak"}}}""",
            """{"jsonrpc":"2.0","id":19,"method":"tools/call","params":{"name":"inspect_preset","arguments":{"action":"duplicate","presetName":"Universal V13 Lite"}}}""",
            """{"jsonrpc":"2.0","id":20,"method":"tools/call","params":{"name":"manage_route_bundles","arguments":{"action":"import_apply","filePath":"reports\\discord.yaml"}}}""",
            """{"jsonrpc":"2.0","id":21,"method":"tools/call","params":{"name":"check_updates","arguments":{"action":"check"}}}""",
            """{"jsonrpc":"2.0","id":22,"method":"tools/call","params":{"name":"check_updates","arguments":{"action":"install_mod","modId":"adblock"}}}""",
            """{"jsonrpc":"2.0","id":23,"method":"tools/call","params":{"name":"invoke_mod_action","arguments":{"modId":"adblock","actionId":"allow_domain","arguments":{"domain":"site.ru"}}}}""",
            """{"jsonrpc":"2.0","id":24,"method":"tools/call","params":{"name":"send_support_report","arguments":{"description":"YouTube не открывается"}}}""",
            """{"jsonrpc":"2.0","id":25,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"update","verifyTraffic":false}}}""",
            """{"jsonrpc":"2.0","id":26,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"add_bypass_program","program":"game.exe"}}}""",
            """{"jsonrpc":"2.0","id":27,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"clear_server_memory"}}}""",
            """{"jsonrpc":"2.0","id":28,"method":"tools/call","params":{"name":"check_dns","arguments":{"testHosts":["ya.ru"],"testActiveUpstreams":true,"testLeakGuard":true}}}""",
        })
        {
            var r = await handler.HandleJsonAsync(denied, CancellationToken.None);
            Assert.True(JsonNode.Parse(r!)!["result"]!["isError"]!.GetValue<bool>(), "Expected deny for: " + denied);
        }
    }

    [Fact]
    public async Task Protocol_ControlTools_SupportProgramRulesGameFilterAndAutoRollback()
    {
        var api = new FakeAutomation();
        var settings = new McpSettings
        {
            AllowReadAndDiagnostics = true,
            AllowNetworkTestsAndAba = true,
            AllowControlAndEdits = true,
            AutoRollbackGuard = true,
            AutoRollbackSeconds = 60,
        };
        var handler = new McpProtocolHandler(api, () => settings);

        // 1. Добавление маршрута по программе.
        var progResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"add_program_route","arguments":{"program":"game.exe","autoFill":true,"domainsMode":"proxy","addressesMode":"proxy"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(progResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("game.exe", true, "proxy", "proxy"), api.LastProgram);

        // 2. Включение Game Filter + смена пресета (рискованная правка должна взвести автооткат!).
        var patchResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"update_settings","arguments":{"gameFilter":true,"presetName":"Universal V13 YT FIX"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(patchResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(api.LastPatch?.GameFilter);
        Assert.Equal("Universal V13 YT FIX", api.LastPatch?.PresetName);
        Assert.True(api.AutoRollbackArmed);

        // 3. Подтверждение снимает автооткат.
        var confirmResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"manage_snapshots","arguments":{"action":"confirm"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(confirmResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(api.Confirmed);

        // 4. A/B/A-тест пробрасывает Game Filter в фазу B.
        var abaResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"aba_test","arguments":{"hypothesis":"Game Filter test","targets":["discord.com"],"settingsPatchB":{"gameFilter":true}}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(abaResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(api.LastAba?.SettingsPatchB?.GameFilter);

        // 5. Смена AdapterDns вызывает SetAdapterDnsAsync и взводит автооткат.
        var adapterResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"set_adapter_dns","arguments":{"mode":"Resolver"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(adapterResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("Resolver", api.LastAdapterDnsMode);

        // 6. Новые инструменты v1.1.0: живой сервер, свой DNS, особые маршруты, fix_site(telegram), invoke_mod_action.
        var liveResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"select_live_server","arguments":{"group":"proxy","serverTag":"NL-1"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(liveResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("proxy", "NL-1"), api.LastLiveSelect);

        var dnsResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"manage_custom_dns","arguments":{"action":"save","name":"Relay","dohName":"https://dns.example.com/dns-query","intermediary":true}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(dnsResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("Relay", api.LastSavedCustomDns);

        var specResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"set_service_route","arguments":{"serviceOrList":"Instagram","special":"service-pin","pin":"Meta"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(specResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("Instagram", "service-pin", "Meta"), api.LastSpecialRoute);

        var tgFixResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"fix_site","arguments":{"telegram":true,"apply":false}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(tgFixResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(api.LastFixExtended?.Telegram);

        var modActResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"invoke_mod_action","arguments":{"modId":"adblock","actionId":"allow_domain","arguments":{"domain":"site.ru"}}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(modActResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("adblock", api.LastModAction?.ModId);
        Assert.Equal("allow_domain", api.LastModAction?.ActionId);
        Assert.Equal("site.ru", api.LastModAction?.Args["domain"]);

        var updResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"check_updates","arguments":{"action":"install_mod","modId":"adblock"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(updResp!)!["result"]!["isError"]!.GetValue<bool>());

        // 7. Новые инструменты v1.2.0: отправка отчёта разработчику и полное управление настройками туннеля.
        var sendResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"send_support_report","arguments":{"description":"Discord голос не подключается, NZ-TLS-01","contact":"@tester"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(sendResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("Discord голос не подключается, NZ-TLS-01", "@tester", (string?)null), api.LastSentReport);
        Assert.Contains("T-20261209-1", sendResp);

        var tunGetResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"get"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(tunGetResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(api.TunnelSettingsRead);
        Assert.Contains("steam.exe", tunGetResp);

        var tunResResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":14,"method":"resources/read","params":{"uri":"netzapret://tunnel/settings"}}""",
            CancellationToken.None);
        Assert.Contains("steam.exe", tunResResp);

        var tunBypassResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":15,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"add_bypass_program","program":"valorant.exe"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(tunBypassResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(["valorant.exe"], api.LastPatch?.AddTunnelBypassPrograms);

        var tunRemResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":16,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"remove_bypass_program","program":"steam.exe"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(tunRemResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(["steam.exe"], api.LastPatch?.RemoveTunnelBypassPrograms);

        // Вложенный объект settings + плоские аргументы + автооткат при рискованном tlsFragment.
        var tunUpdResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":17,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"update","tlsFragment":"Packets","settings":{"verifyTraffic":false,"exitCheckSeconds":45,"fullCheckMinutes":30,"autoPickPerEntry":4,"pingUrl":"google","pingTimeoutSeconds":8,"measureOnStart":false,"refreshSubscriptionWhenNoLiveExits":false,"serverMemoryDays":14}}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(tunUpdResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("Packets", api.LastPatch?.TlsFragment);
        Assert.False(api.LastPatch?.VerifyTraffic);
        Assert.Equal(45, api.LastPatch?.ExitCheckSeconds);
        Assert.Equal(30, api.LastPatch?.FullCheckMinutes);
        Assert.Equal(4, api.LastPatch?.AutoPickPerEntry);
        Assert.Equal("google", api.LastPatch?.PingUrl);
        Assert.Equal(8, api.LastPatch?.PingTimeoutSeconds);
        Assert.False(api.LastPatch?.MeasureOnStart);
        Assert.False(api.LastPatch?.RefreshSubscriptionWhenNoLiveExits);
        Assert.Equal(14, api.LastPatch?.ServerMemoryDays);

        var clearMemResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":18,"method":"tools/call","params":{"name":"manage_tunnel_settings","arguments":{"action":"clear_server_memory"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(clearMemResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(api.ServerMemoryCleared);

        var promptResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":19,"method":"prompts/get","params":{"name":"send_bug_report","arguments":{"symptom":"не грузится YouTube"}}}""",
            CancellationToken.None);
        Assert.Contains("send_support_report", promptResp);
        Assert.Contains("не грузится YouTube", promptResp);
    }

    [Fact]
    public async Task Protocol_SplitDns_InspectCheckPerRuleDnsPromptAndServerState()
    {
        var api = new FakeAutomation();
        var settings = new McpSettings
        {
            AllowReadAndDiagnostics = true,
            AllowNetworkTestsAndAba = true,
            AllowControlAndEdits = true,
        };
        var handler = new McpProtocolHandler(api, () => settings, "1.13.0");

        // 1. Scope checks: inspect_dns = Read, check_dns (extended) = NetworkTest.
        Assert.Equal(McpScope.Read, McpProtocolHandler.GetToolScope("inspect_dns"));
        Assert.Equal(
            McpScope.NetworkTest,
            McpProtocolHandler.GetToolScope("check_dns", new JsonObject { ["testLeakGuard"] = true }));

        // 2. inspect_dns tool + netzapret://dns/config resource.
        var inspectResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"inspect_dns","arguments":{}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(inspectResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(api.DnsInspected);
        Assert.Contains("dns-direct", inspectResp);
        Assert.Contains("dns-tunnel", inspectResp);
        Assert.Contains("dns-profile-custom-direct-77_88_8_8", inspectResp);

        var dnsConfigRes = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"netzapret://dns/config"}}""",
            CancellationToken.None);
        Assert.Contains("Split · 77.88.8.8 / 1.1.1.1", dnsConfigRes);
        Assert.Contains("dns.google", dnsConfigRes);

        // 3. check_dns with testHosts, testActiveUpstreams, testLeakGuard.
        var checkResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"check_dns","arguments":{"testHosts":["ya.ru","discord.com"],"testActiveUpstreams":true,"testLeakGuard":true}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(checkResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.NotNull(api.LastDnsCheckExtended);
        Assert.Equal(["ya.ru", "discord.com"], api.LastDnsCheckExtended!.Value.TestHosts);
        Assert.True(api.LastDnsCheckExtended.Value.TestUpstreams);
        Assert.True(api.LastDnsCheckExtended.Value.TestLeakGuard);
        Assert.Contains("198.18.0.5", checkResp);
        Assert.Contains("allBlocked", checkResp);
        Assert.Contains("upstreamChecks", checkResp);

        // 4. Per-rule dns across set_user_rule, set_service_route, save_own_list, add/update_program_route, aba_test.
        var ruleResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"set_user_rule","arguments":{"match":"domain","value":"example.com","mode":"direct","dns":"direct:77.88.8.8"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(ruleResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("direct:77.88.8.8", api.LastRule?.Dns);

        var resetRuleResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"set_user_rule","arguments":{"match":"domain","value":"example.com","mode":"direct","dns":""}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(resetRuleResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(string.Empty, api.LastRule?.Dns);

        var svcResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"set_service_route","arguments":{"serviceOrList":"Discord","partName":"Основное","mode":"desync","dns":"tunnel:1.1.1.1"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(svcResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("Discord", "Основное", "desync", "tunnel:1.1.1.1"), api.LastServiceRouteWithDns);

        var ownResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"save_own_list","arguments":{"name":"work","entries":["corp.lan"],"mode":"direct","dns":"router"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(ownResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("work", "direct", "router"), api.LastOwnListWithDns);

        var addProgResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"add_program_route","arguments":{"program":"game.exe","domainsMode":"desync","domainsDns":"direct:77.88.8.8"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(addProgResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("game.exe", "desync", "direct:77.88.8.8"), api.LastProgramWithDns);

        var updProgResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"update_program_route","arguments":{"program":"game.exe","domainsDns":"tunnel"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(updProgResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("game.exe", (string?)null, "tunnel"), api.LastProgramWithDns);

        var abaDnsResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"aba_test","arguments":{"hypothesis":"Split-DNS per-service","targets":["discord.com"],"serviceChangesB":[{"serviceOrList":"Discord","partName":"Основное","mode":"desync","dns":"tunnel:1.1.1.1"}]}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(abaDnsResp!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("tunnel:1.1.1.1", api.LastAba?.ServiceChangesB.Single().Dns);

        // 5. diagnose_dns prompt.
        var promptResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":11,"method":"prompts/get","params":{"name":"diagnose_dns","arguments":{"target":"discord.com"}}}""",
            CancellationToken.None);
        Assert.Contains("inspect_dns", promptResp);
        Assert.Contains("testLeakGuard", promptResp);
        Assert.Contains("discord.com", promptResp);

        // 6. list_servers_and_dns includes dnsState & customDns.
        var srvDnsResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"list_servers_and_dns","arguments":{}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(srvDnsResp!)!["result"]!["isError"]!.GetValue<bool>());
        var srvDnsText = JsonNode.Parse(srvDnsResp!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        var srvDnsPayload = JsonNode.Parse(srvDnsText)!;
        Assert.Equal("Split", srvDnsPayload["dnsState"]!["dnsMode"]!.GetValue<string>());
        Assert.Equal("77.88.8.8", srvDnsPayload["dnsState"]!["directDnsServer"]!.GetValue<string>());
        Assert.Equal("1.1.1.1", srvDnsPayload["dnsState"]!["tunnelDnsServer"]!.GetValue<string>());
        Assert.True(srvDnsPayload["dnsState"]!["dnsLeakGuardActive"]!.GetValue<bool>());
        Assert.True(srvDnsPayload["dnsState"]!["autoDesyncDirectDoh"]!.GetValue<bool>());
        Assert.NotEmpty(srvDnsPayload["customDns"]!.AsArray());
    }

    [Fact]
    public void AutomationHost_BuildDnsInspectResult_ParsesDnsSectionOnlyAndReadsDohDesync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nz-dns-inspect-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var cfgPath = Path.Combine(tempDir, "singbox.json");
            var dohPath = Path.Combine(tempDir, "desync-doh.txt");
            var winwsPath = Path.Combine(tempDir, "winws2-args.txt");

            File.WriteAllText(cfgPath, """
            {
              "dns": {
                "servers": [
                  { "tag": "dns-direct", "type": "https", "server": "8.8.4.4", "tls": { "server_name": "dns.google" } },
                  { "tag": "dns-tunnel", "type": "https", "server": "1.1.1.1", "detour": "auto", "tls": { "server_name": "cloudflare-dns.com" } },
                  { "tag": "dns-profile-custom-direct-77_88_8_8", "type": "https", "server": "77.88.8.8", "tls": { "server_name": "common.dot.dns.yandex.net" } }
                ],
                "rules": [
                  { "domain_suffix": ["ru"], "server": "dns-direct" },
                  { "domain_suffix": ["discord.com"], "server": "dns-tunnel" }
                ]
              },
              "outbounds": [
                { "tag": "secret-node", "type": "vless", "uuid": "11111111-2222-3333-4444-555555555555" }
              ]
            }
            """, Encoding.UTF8);

            File.WriteAllText(dohPath, "# Авто-десинк\ndns.google\n", Encoding.UTF8);
            File.WriteAllText(winwsPath, "--name=NetZapret: прямой DoH --hostlist=runtime\\desync-doh.txt\n", Encoding.UTF8);

            var settings = new AppSettings
            {
                Mode = OperatingMode.Selective,
                DesyncEnabled = true,
                TunnelEnabled = true,
                WarpEnabled = true,
                DnsMode = DnsMode.Split,
                DnsServer = "8.8.4.4",
                DirectDnsServer = "8.8.4.4",
                TunnelDnsServer = "1.1.1.1",
                AutoDesyncDirectDoh = true,
                DnsLeakGuard = true,
            };

            var res = ModAutomationHost.BuildDnsInspectResult(settings, cfgPath, dohPath, winwsPath, watchdogNotice: "резерв");

            Assert.True(res.ConfigExists);
            Assert.Equal("Split", res.DnsMode);
            Assert.Equal("Split · 8.8.4.4 / 1.1.1.1", res.DnsSummary);
            Assert.Equal(3, res.CompiledServers.Count);
            Assert.False(res.HasPlaintextTcpFallback);
            Assert.Equal(2, res.RuleCount);
            Assert.Equal(["dns-profile-custom-direct-77_88_8_8"], res.ProfileTags);
            Assert.True(res.DohDesyncEnabled);
            Assert.Contains("dns.google", res.DohDesyncConfiguredHosts);
            Assert.Equal(["dns.google"], res.DohDesyncFileHosts);
            Assert.True(res.DohDesyncInWinwsArgs);
            Assert.True(res.DnsLeakGuardActive);
            Assert.Equal("резерв", res.WatchdogNotice);
            Assert.DoesNotContain(res.CompiledServers, s => s.Tag == "secret-node");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AutomationHost_ApplySettingsPatch_ValidatesAndAppliesAllTunnelSettings()
    {
        var initial = new AppSettings
        {
            Mode = OperatingMode.Selective,
            WarpCard = true,
            WarpEnabled = true,
            LocalProxyCard = true,
            LocalProxyOn = true,
            LocalProxyPort = 10808,
            TelegramProxyPort = 10888,
            TunnelBypassPrograms = ["steam.exe"],
        };

        // 1. Обновление всех туннельных параметров, включая обход по программам и пинг.
        var (updated, changed, _, clearMemory, err) = ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch
        {
            AddTunnelBypassPrograms = ["discord.exe", "STEAM.EXE"],
            RemoveTunnelBypassPrograms = ["steam.exe"],
            WarpCard = false,
            LocalProxyCard = false,
            VerifyTraffic = false,
            ExitCheckSeconds = 90,
            FullCheckMinutes = 25,
            AutoPickPerEntry = 5,
            PingUrl = "google",
            PingTimeoutSeconds = 9,
            MeasureOnStart = false,
            RefreshSubscriptionWhenNoLiveExits = false,
            ServerMemoryDays = 21,
            ClearServerMemory = true,
            TlsFragment = "Records",
            RealityMlkem = true,
            RealityMlkemAuto = false,
            FakeIpMemory = true,
            OfferReportSend = false,
            YoutubeQuicUpgrade = true,
        });

        Assert.Null(err);
        Assert.NotNull(updated);
        Assert.True(clearMemory);
        Assert.NotEmpty(changed);
        Assert.Equal(["discord.exe"], updated!.TunnelBypassPrograms);
        Assert.False(updated.WarpCard);
        Assert.False(updated.WarpEnabled);
        Assert.False(updated.LocalProxyCard);
        Assert.False(updated.LocalProxyOn);
        Assert.False(updated.VerifyTraffic);
        Assert.Equal(90, updated.ExitCheckSeconds);
        Assert.Equal(25, updated.FullCheckMinutes);
        Assert.Equal(5, updated.AutoPickPerEntry);
        Assert.Equal(Ping.Google, updated.PingUrl);
        Assert.Equal(9, updated.PingTimeoutSeconds);
        Assert.False(updated.MeasureOnStart);
        Assert.False(updated.RefreshSubscriptionWhenNoLiveExits);
        Assert.Equal(21, updated.ServerMemoryDays);
        Assert.Equal(TlsFragment.Records, updated.TlsFragment);
        Assert.True(updated.RealityMlkem);
        Assert.False(updated.RealityMlkemAuto);
        Assert.True(updated.FakeIpMemory);
        Assert.False(updated.OfferReportSend);
        Assert.True(updated.Youtube?.QuicUpgrade);

        // 2. Замена и полная очистка списка программ мимо туннеля + сброс PingUrl.
        var (cleared, _, _, _, err2) = ModAutomationHost.ApplySettingsPatch(updated, new ModSettingsPatch
        {
            TunnelBypassPrograms = [],
            PingUrl = string.Empty,
        });
        Assert.Null(err2);
        Assert.Empty(cleared!.TunnelBypassPrograms);
        Assert.Null(cleared.PingUrl);

        // 3. Проверки валидации: некорректное имя программы, диапазон, URL, конфликт порта прокси.
        Assert.NotNull(ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch { AddTunnelBypassPrograms = ["not-a-program"] }).Error);
        Assert.NotNull(ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch { ExitCheckSeconds = 3 }).Error);
        Assert.NotNull(ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch { FullCheckMinutes = 0 }).Error);
        Assert.NotNull(ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch { AutoPickPerEntry = 99 }).Error);
        Assert.NotNull(ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch { PingTimeoutSeconds = 0 }).Error);
        Assert.NotNull(ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch { PingUrl = "ftp://bad.invalid" }).Error);
        Assert.NotNull(ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch { ServerMemoryDays = 400 }).Error);
        Assert.NotNull(ModAutomationHost.ApplySettingsPatch(initial, new ModSettingsPatch { LocalProxyPort = 10888 }).Error);

        // 4. Снимок туннеля формирует контекстные предупреждения (как окно «Настройки туннеля»).
        var snap = ModAutomationHost.BuildTunnelSettingsSnapshot(
            initial with { Mode = OperatingMode.ProxyStrict, ReplaceSilentServer = true, ExitCheckSeconds = 0, SelectiveRouting = true, WarpEnabled = true, HybridProxyOnly = true },
            memoryCount: 7);
        Assert.Equal(7, snap.ServerMemoryCount);
        Assert.Contains(snap.Notes, n => n.Contains("Программы мимо VPN", StringComparison.Ordinal));
        Assert.Contains(snap.Notes, n => n.Contains("Selective Routing", StringComparison.Ordinal));
        Assert.Contains(snap.Notes, n => n.Contains("ExitCheckSeconds", StringComparison.Ordinal));
        Assert.Contains(snap.Notes, n => n.Contains("VPN только через прокси", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AutomationHost_SendSupportReport_ValidatesPathsScrubsSecretsAndPostsToEndpoint()
    {
        var tempReports = Path.Combine(Path.GetTempPath(), "nz-mcp-report-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempReports);
        var outsideFile = Path.Combine(Path.GetTempPath(), "nz-outside-" + Guid.NewGuid().ToString("N") + ".zip");

        int port = FindFreeLoopbackPort();
        var endpointUrl = $"http://127.0.0.1:{port}/report";
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        string? receivedBody = null;
        string? receivedClientHeader = null;
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            receivedClientHeader = ctx.Request.Headers["X-NetZapret-Client"];
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                receivedBody = await reader.ReadToEndAsync();

            var bytes = Encoding.UTF8.GetBytes("""{"ok":true,"id":"NZ-RPT-42"}""");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });

        try
        {
            var validArchive = Path.Combine(tempReports, "netzapret-report-20261209-120000.zip");
            using (var zip = ZipFile.Open(validArchive, ZipArchiveMode.Create))
            {
                using (var sw = new StreamWriter(zip.CreateEntry("summary.txt").Open(), Encoding.UTF8))
                    sw.WriteLine("NetZapret 1.8.1\nРежим: Гибрид\nОператор: AS12345 ExampleNet (RU)");
                using (var sw = new StreamWriter(zip.CreateEntry("errors.txt").Open(), Encoding.UTF8))
                    sw.WriteLine("Код ошибки: NZ-TEST-01");
            }

            File.Copy(validArchive, outsideFile, overwrite: true);
            var wrongNameInReports = Path.Combine(tempReports, "secret-backup.zip");
            File.Copy(validArchive, wrongNameInReports, overwrite: true);

            using var host = new ModAutomationHost(_ => { })
            {
                ReportEndpointOverride = endpointUrl,
                ReportsDirectoryOverride = tempReports,
            };

            // 1. Пустое описание отклоняется до сетевого запроса.
            var emptyRes = await host.SendSupportReportAsync("   ", archivePath: Path.GetFileName(validArchive));
            Assert.False(emptyRes.Sent);

            // 2. Файл вне папки reports\ и файл с не-отчётным именем отклоняются.
            var outsideRes = await host.SendSupportReportAsync("Тест", archivePath: outsideFile);
            Assert.False(outsideRes.Sent);
            Assert.Contains("netzapret-report-*.zip", outsideRes.Message);

            var traversalRes = await host.SendSupportReportAsync("Тест", archivePath: "..\\config\\subscriptions.json");
            Assert.False(traversalRes.Sent);

            var wrongNameRes = await host.SendSupportReportAsync("Тест", archivePath: "secret-backup.zip");
            Assert.False(wrongNameRes.Sent);

            // 3. Корректный архив отправляется, а секрет из описания затирается до отправки.
            var okRes = await host.SendSupportReportAsync(
                description: "Не открывается сайт. Ключ vless://11111111-2222-3333-4444-555555555555@1.2.3.4:443?pbk=secret#tag",
                contact: "@devtest",
                archivePath: Path.GetFileName(validArchive));

            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(okRes.Sent, okRes.Message);
            Assert.False(okRes.ViaTunnel);
            Assert.Equal("NZ-RPT-42", okRes.TicketId);
            Assert.Equal("NZ-TEST-01", okRes.ErrorCodes);
            Assert.Equal("1", receivedClientHeader);
            Assert.NotNull(receivedBody);
            Assert.Contains("Не открывается сайт", receivedBody);
            Assert.Contains("@devtest", receivedBody);
            Assert.Contains("NZ-TEST-01", receivedBody);
            Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", receivedBody);
            Assert.DoesNotContain("vless://", receivedBody);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(tempReports, recursive: true); } catch { }
            try { File.Delete(outsideFile); } catch { }
        }
    }

    [Fact]
    public void AutomationHost_SetModEnabled_ReturnsFalseForUnknownModId()
    {
        using var host = new ModAutomationHost(_ => { });
        var result = host.SetModEnabled("nonexistent-mod-id-xyz", enabled: false);
        Assert.False(result.Ok);
        Assert.Contains("не найден", result.Message);
    }

    [Fact]
    public void HttpSecurityHelpers_BlockForeignHostsOriginsAndWrongTokens()
    {
        Assert.True(McpHttpServer.IsAllowedHost("127.0.0.1:21095"));
        Assert.True(McpHttpServer.IsAllowedHost("localhost:21095"));
        Assert.False(McpHttpServer.IsAllowedHost("evil.example:21095"));

        Assert.True(McpHttpServer.IsAllowedOrigin("http://127.0.0.1:3000"));
        Assert.True(McpHttpServer.IsAllowedOrigin("http://localhost:8080"));
        Assert.False(McpHttpServer.IsAllowedOrigin("https://evil.example"));

        Assert.True(McpHttpServer.IsAuthorized("Bearer secret-token-1234", "secret-token-1234"));
        Assert.False(McpHttpServer.IsAuthorized("Bearer wrong-token", "secret-token-1234"));
        Assert.False(McpHttpServer.IsAuthorized(null, "secret-token-1234"));
    }

    [Fact]
    public async Task HttpServer_EndToEnd_EnforcesAuthOriginAndServesMcpJsonRpc()
    {
        var api = new FakeAutomation();
        var token = McpSettings.GenerateToken();
        int port = FindFreeLoopbackPort();
        var settings = new McpSettings { Enabled = true, Port = port, AuthToken = token, AllowReadAndDiagnostics = true };
        var protocol = new McpProtocolHandler(api, () => settings);

        using var server = new McpHttpServer(protocol, () => settings, _ => { });
        Assert.True(server.Start(port, out var err), err);

        using var http = new HttpClient();
        var url = $"http://127.0.0.1:{port}/mcp";

        // Без токена → 401.
        using (var r1 = await http.PostAsync(url, new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.Unauthorized, r1.StatusCode);

        // Чужой Origin → 403.
        using (var req2 = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json") })
        {
            req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req2.Headers.Add("Origin", "https://evil.example");
            using var r2 = await http.SendAsync(req2);
            Assert.Equal(HttpStatusCode.Forbidden, r2.StatusCode);
        }

        // С валидным токеном → 200 OK и JSON-RPC ответ get_status.
        using (var req3 = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":42,"method":"tools/call","params":{"name":"get_status","arguments":{}}}""", Encoding.UTF8, "application/json"),
        })
        {
            req3.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var r3 = await http.SendAsync(req3);
            Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
            var body = await r3.Content.ReadAsStringAsync();
            var parsed = JsonNode.Parse(body)!;
            Assert.Equal(42, parsed["id"]!.GetValue<int>());
            var text = parsed["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("Universal V13 Lite", text);
        }
    }

    [Fact]
    public void Catalog_ContainsValidMcpEntryMatchingArchiveOnDisk()
    {
        var root = FindRepoRoot();
        var catalogPath = Path.Combine(root, "mods", "catalog.json");
        var archivePath = Path.Combine(root, "docs", "mods", "mcp-1.4.2.nzmod");

        Assert.True(File.Exists(catalogPath));
        Assert.True(File.Exists(archivePath));

        var mods = ModsCatalog.Parse(File.ReadAllText(catalogPath, Encoding.UTF8));
        var mcp = Assert.Single(mods, m => m.Id == "mcp");

        Assert.Equal("1.4.2", mcp.Version);
        Assert.Equal(mcp.Version, McpProtocolHandler.ModVersion);
        Assert.Equal(ModTrust.Official, mcp.Trust);
        Assert.Equal(1, mcp.ApiVersion);
        Assert.True(mcp.IsCompatible);
        Assert.Equal("\uE99A", mcp.Icon);
        Assert.Equal(new FileInfo(archivePath).Length, mcp.Size);

        var actualSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();
        Assert.Equal(actualSha, mcp.Sha256);
    }

    [Fact]
    public void ScopeAndHostValidation_BlockWhitespaceEscalationAndAllowIpv6Loopback()
    {
        // Пробелы вокруг action не должны понижать scope с Control до NetworkTest.
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("check_and_refresh_pins", new JsonObject { ["action"] = " refresh " }));
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("check_and_refresh_pins", new JsonObject { ["action"] = " pick ", ["apply"] = true }));
        Assert.Equal(McpScope.NetworkTest, McpProtocolHandler.GetToolScope("check_and_refresh_pins", new JsonObject { ["action"] = " check " }));
        Assert.Equal(McpScope.NetworkTest, McpProtocolHandler.GetToolScope("check_and_refresh_pins", new JsonObject { ["action"] = " pick ", ["apply"] = false }));

        // export и import_preview доступны на Read, но с нормализацией пробелов; apply требует Control.
        Assert.Equal(McpScope.Read, McpProtocolHandler.GetToolScope("manage_route_bundles", new JsonObject { ["action"] = " export " }));
        Assert.Equal(McpScope.Read, McpProtocolHandler.GetToolScope("manage_route_bundles", new JsonObject { ["action"] = " import_preview " }));
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("manage_route_bundles", new JsonObject { ["action"] = " import_apply " }));
        Assert.Equal(McpScope.Read, McpProtocolHandler.GetToolScope("check_route_conflicts"));
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("fix_route_order"));
        Assert.Equal(McpScope.NetworkTest, McpProtocolHandler.GetToolScope("probe_page_resources"));
        Assert.Equal(McpScope.NetworkTest, McpProtocolHandler.GetToolScope("check_discord", new JsonObject { ["applyAutoTune"] = false }));
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("check_discord", new JsonObject { ["applyAutoTune"] = true }));
        Assert.Equal(McpScope.NetworkTest, McpProtocolHandler.GetToolScope("pick_tunnel_server_desync", new JsonObject { ["apply"] = false }));
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("pick_tunnel_server_desync", new JsonObject { ["apply"] = true }));
        Assert.Equal(McpScope.Read, McpProtocolHandler.GetToolScope("manage_custom_dns", new JsonObject { ["action"] = "list_profiles" }));
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("manage_custom_dns", new JsonObject { ["action"] = "save_profile" }));

        // IPv6 loopback с портом должен приниматься Host/Origin проверками, а битый хвост/порт — отклоняться.
        Assert.True(McpHttpServer.IsAllowedHost("[::1]:21095"));
        Assert.True(McpHttpServer.IsAllowedHost("[::1]"));
        Assert.True(McpHttpServer.IsAllowedOrigin("http://[::1]:21095"));
        Assert.False(McpHttpServer.IsAllowedHost("evil.example:21095"));
        Assert.False(McpHttpServer.IsAllowedHost("localhost:evil.com"));
        Assert.False(McpHttpServer.IsAllowedHost("localhost:0"));
        Assert.False(McpHttpServer.IsAllowedHost("[::1]evil"));
        Assert.False(McpHttpServer.IsAllowedHost("[::1]:notaport"));

        // capture_watch без явного enableProgramLearning=false требует прав Control.
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("capture_watch", new JsonObject()));
        Assert.Equal(McpScope.Control, McpProtocolHandler.GetToolScope("capture_watch", new JsonObject { ["enableProgramLearning"] = true }));
        Assert.Equal(McpScope.NetworkTest, McpProtocolHandler.GetToolScope("capture_watch", new JsonObject { ["enableProgramLearning"] = false }));

        // ScrubSecretText скрывает Basic, учётные данные в URL, socks/anytls, tg://proxy и secret=.
        var scrubbed = McpProtocolHandler.ScrubSecretText(
            "Authorization: Basic dXNlcjpwYXNz https://alice:secret123@panel.example/sub socks5://u:p@1.2.3.4:1080 anytls://pw@host:443 tg://proxy?server=1.1.1.1&secret=0123456789abcdef0123456789abcdef");
        Assert.DoesNotContain("dXNlcjpwYXNz", scrubbed);
        Assert.DoesNotContain("alice:secret123", scrubbed);
        Assert.DoesNotContain("u:p@1.2.3.4", scrubbed);
        Assert.DoesNotContain("pw@host", scrubbed);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", scrubbed);

        // ImportRouteBundle отклоняет UNC-пути (NTLM SSRF) и не-YAML файлы.
        using var host = new NetZapret.Gui.Mods.ModAutomationHost(_ => { });
        var unc = host.ImportRouteBundle(@"\\attacker.invalid\share\routes.yaml", apply: false);
        Assert.False(unc.Ok);
        var nonYaml = host.ImportRouteBundle(@"C:\Windows\win.ini", apply: false);
        Assert.False(nonYaml.Ok);
    }

    [Fact]
    public async Task Protocol_NonStringMethodOrToolName_ReturnsJsonRpcErrorInsteadOf500()
    {
        var fake = new FakeAutomation();
        var handler = new McpProtocolHandler(fake, () => new McpSettings
        {
            AllowReadAndDiagnostics = true,
            AllowNetworkTestsAndAba = true,
            AllowControlAndEdits = true,
        });

        var badMethod = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":1,"method":123}""", CancellationToken.None);
        Assert.NotNull(badMethod);
        Assert.Equal(-32600, JsonNode.Parse(badMethod!)!["error"]!["code"]!.GetValue<int>());

        var badToolName = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":999}}""", CancellationToken.None);
        Assert.NotNull(badToolName);
        Assert.True(JsonNode.Parse(badToolName!)!["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SetUserRule_ForwardsUdpRecipeToModAutomation()
    {
        var fake = new FakeAutomation();
        var handler = new McpProtocolHandler(fake, () => new McpSettings
        {
            AllowReadAndDiagnostics = true,
            AllowNetworkTestsAndAba = true,
            AllowControlAndEdits = true,
        });

        var raw = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"set_user_rule","arguments":{"match":"process","value":"Helldivers2.exe","mode":"desync","udpRecipe":"game-filter"}}}""",
            CancellationToken.None);

        Assert.NotNull(raw);
        Assert.False(JsonNode.Parse(raw!)!["result"]?["isError"]?.GetValue<bool>() ?? false);
        Assert.NotNull(fake.LastRule);
        Assert.Equal("process", fake.LastRule!.Match);
        Assert.Equal("Helldivers2.exe", fake.LastRule.Value);
        Assert.Equal("desync", fake.LastRule.Mode);
        Assert.Equal("game-filter", fake.LastRule.UdpRecipe);
    }

    /// <summary>
    /// Регрессия MCP 1.2.3 (отчёт 17.12): таймер чтения тела запроса (<see cref="McpHttpServer.BodyReadTimeout"/>)
    /// должен освобождаться сразу после чтения тела, не обрывая долгие инструменты вроде aba_test или capture_watch.
    /// </summary>
    [Fact]
    public async Task HttpServer_LongRunningToolExceedingBodyReadTimeout_SucceedsWithoutAbort()
    {
        var api = new FakeAutomation { ProbeDelay = TimeSpan.FromMilliseconds(450) };
        var token = McpSettings.GenerateToken();
        int port = FindFreeLoopbackPort();
        var settings = new McpSettings
        {
            Enabled = true,
            Port = port,
            AuthToken = token,
            AllowReadAndDiagnostics = true,
            AllowNetworkTestsAndAba = true,
        };
        var protocol = new McpProtocolHandler(api, () => settings);

        using var server = new McpHttpServer(protocol, () => settings, _ => { })
        {
            BodyReadTimeout = TimeSpan.FromMilliseconds(120),
        };
        Assert.True(server.Start(port, out var err), err);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":77,"method":"tools/call","params":{"name":"probe_site","arguments":{"host":"youtube.com"}}}""",
                Encoding.UTF8,
                "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        var parsed = JsonNode.Parse(body)!;
        Assert.Equal(77, parsed["id"]!.GetValue<int>());
        Assert.False(parsed["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("youtube.com", parsed["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    /// <summary>
    /// Зависший клиент, не досылающий тело POST, всё равно обрывается по <see cref="McpHttpServer.BodyReadTimeout"/>
    /// и не удерживает слот параллельности.
    /// </summary>
    [Fact]
    public async Task HttpServer_StalledRequestBody_AbortsAfterBodyReadTimeoutAndReleasesSlot()
    {
        var api = new FakeAutomation();
        var token = McpSettings.GenerateToken();
        int port = FindFreeLoopbackPort();
        var settings = new McpSettings
        {
            Enabled = true,
            Port = port,
            AuthToken = token,
            AllowReadAndDiagnostics = true,
        };
        var protocol = new McpProtocolHandler(api, () => settings);

        using var server = new McpHttpServer(protocol, () => settings, _ => { })
        {
            BodyReadTimeout = TimeSpan.FromMilliseconds(150),
        };
        Assert.True(server.Start(port, out var err), err);

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var stream = client.GetStream();
            var headers = Encoding.ASCII.GetBytes(
                $"POST /mcp HTTP/1.1\r\n"
                + $"Host: 127.0.0.1:{port}\r\n"
                + $"Authorization: Bearer {token}\r\n"
                + "Content-Type: application/json\r\n"
                + "Content-Length: 200\r\n\r\n"
                + "{\"id\":");
            await stream.WriteAsync(headers);
            await stream.FlushAsync();

            var buf = new byte[64];
            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            bool aborted = false;
            try
            {
                int n = await stream.ReadAsync(buf, waitCts.Token);
                aborted = n == 0;
            }
            catch (IOException)
            {
                aborted = true;
            }

            Assert.True(aborted, "Ожидали обрыв зависшего POST-соединения после BodyReadTimeout.");
        }

        // После обрыва зависшего клиента обычный запрос продолжает обслуживаться штатно.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":88,"method":"ping"}""", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Protocol_Where_AcceptsHostAliasFallback()
    {
        var api = new FakeAutomation();
        var handler = new McpProtocolHandler(api, () => new McpSettings { AllowReadAndDiagnostics = true });

        var byTarget = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"where","arguments":{"target":"youtube.com"}}}""",
            CancellationToken.None);
        Assert.Contains("youtube.com", byTarget);

        var byHost = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"where","arguments":{"host":"googlevideo.com"}}}""",
            CancellationToken.None);
        Assert.False(JsonNode.Parse(byHost!)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("googlevideo.com", byHost);
    }

    [Fact]
    public void ParseNslookupAnswered_distinguishes_timeout_from_real_dns_answer()
    {
        const string blocked = """
            DNS request timed out.
                timeout was 2 seconds.
            Server:  UnKnown
            Address:  8.8.8.8

            *** Request to UnKnown timed-out
            """;

        const string leaked = """
            Server:  dns.google
            Address:  8.8.8.8

            Non-authoritative answer:
            Name:    example.com
            Addresses:  93.184.216.34
            """;

        Assert.False(ModAutomationHost.ParseNslookupAnswered(blocked));
        Assert.True(ModAutomationHost.ParseNslookupAnswered(leaked));
    }

    [Fact]
    public async Task SmartMcp_InstructionsAndIgnoreRouteDnsWarning_PrioritizePerRuleDnsAndGuardFlag()
    {
        var fake = new FakeAutomation();
        var handler = new McpProtocolHandler(fake, () => new McpSettings
        {
            AllowReadAndDiagnostics = true,
            AllowNetworkTestsAndAba = true,
            AllowControlAndEdits = true,
        });

        var initResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
            CancellationToken.None);
        var instructions = JsonNode.Parse(initResp!)!["result"]!["instructions"]!.GetValue<string>();
        Assert.Contains("Приоритет точечного DNS", instructions);
        Assert.Contains("ignoreRouteDns", instructions);
        Assert.Contains("без явного согласия пользователя", instructions);

        var toolsResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""",
            CancellationToken.None);
        var updateTool = JsonNode.Parse(toolsResp!)!["result"]!["tools"]!.AsArray()
            .First(t => t!["name"]!.GetValue<string>() == "update_settings")!;
        Assert.Contains("точечный dns:", updateTool["description"]!.GetValue<string>());
        Assert.Contains("ignoreRouteDns", updateTool["description"]!.GetValue<string>());

        var promptResp = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":3,"method":"prompts/get","params":{"name":"diagnose_dns","arguments":{"target":"example.com"}}}""",
            CancellationToken.None);
        Assert.Contains("ignoreRouteDns", promptResp);
        Assert.Contains("предпочитай точечный dns:", promptResp);

        // Проверка хелпера предупреждения об ignoreRouteDns.
        var enabledSettings = new AppSettings { IgnoreRouteDns = true };
        var disabledSettings = new AppSettings { IgnoreRouteDns = false };

        var warned = ModAutomationHost.AppendIgnoreRouteDnsWarning("Сохранено.", "direct:77.88.8.8", enabledSettings);
        Assert.Contains("ignoreRouteDns = true", warned);
        Assert.Contains("Не выключай этот флаг без согласия пользователя", warned);

        // Идемпотентность: повторный вызов не дублирует предупреждение.
        Assert.Equal(warned, ModAutomationHost.AppendIgnoreRouteDnsWarning(warned, "direct:77.88.8.8", enabledSettings));

        // Сброс dns ("" / "default" / null) и выключенный флаг не добавляют предупреждение.
        Assert.Equal("Сохранено.", ModAutomationHost.AppendIgnoreRouteDnsWarning("Сохранено.", "", enabledSettings));
        Assert.Equal("Сохранено.", ModAutomationHost.AppendIgnoreRouteDnsWarning("Сохранено.", "default", enabledSettings));
        Assert.Equal("Сохранено.", ModAutomationHost.AppendIgnoreRouteDnsWarning("Сохранено.", null, enabledSettings));
        Assert.Equal("Сохранено.", ModAutomationHost.AppendIgnoreRouteDnsWarning("Сохранено.", "direct:77.88.8.8", disabledSettings));
    }

    [Fact]
    public async Task TraceRecorder_OffByDefault_RecordsSanitizedJsonlAndRotatesWhenEnabled()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nz-mcp-traces-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var settings = new McpSettings
            {
                AuthToken = "super-secret-mcp-token-999999",
                AllowReadAndDiagnostics = true,
                AllowNetworkTestsAndAba = true,
                AllowControlAndEdits = true,
            };

            Assert.False(settings.RecordTraces);
            settings.Save(tempDir);
            Assert.False(McpSettings.Load(tempDir).RecordTraces);

            var fake = new FakeAutomation();
            var recorder = new McpTraceRecorder(
                tempDir,
                () => settings,
                hostVersion: "1.12.1",
                modVersion: McpProtocolHandler.ModVersion,
                maxPayloadChars: 300);

            var handler = new McpProtocolHandler(fake, () => settings, "1.12.1", traceRecorder: recorder);

            // 1. По умолчанию (RecordTraces = false) файлы трасс не создаются.
            await handler.HandleJsonAsync(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"clientInfo":{"name":"claude-code","version":"2.0"}}}""",
                CancellationToken.None);
            await handler.HandleJsonAsync(
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_status","arguments":{}}}""",
                CancellationToken.None);

            Assert.False(Directory.Exists(recorder.RawDirectory));
            Assert.Equal((0, 0L), recorder.GetStats());

            // 2. Включаем запись трасс и сохраняем/перечитываем настройку.
            settings = settings with { RecordTraces = true };
            settings.Save(tempDir);
            Assert.True(McpSettings.Load(tempDir).RecordTraces);

            await handler.HandleJsonAsync(
                """{"jsonrpc":"2.0","id":3,"method":"initialize","params":{"clientInfo":{"name":"reagent","version":"0.1"}}}""",
                CancellationToken.None);

            // Вызов с секретами в аргументах (vless, Bearer, собственный AuthToken, путь Windows, URL-токен, dohPath).
            await handler.HandleJsonAsync(
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"where","arguments":{"target":"example.com","note":"vless://11111111-2222-3333-4444-555555555555@1.2.3.4:443#srv Bearer secretBearer123 super-secret-mcp-token-999999 C:\\Users\\Alice\\secrets.txt https://sub.example/get?token=topsecret42","dohPath":"/private-nextdns-id","secret":"my-raw-secret"}}}""",
                CancellationToken.None);

            // Подтверждение изменений через MCP должно записать отдельное событие confirm.
            await handler.HandleJsonAsync(
                """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"manage_snapshots","arguments":{"action":"confirm"}}}""",
                CancellationToken.None);

            // Ответ длиннее maxPayloadChars (300) должен усечься с флагом truncated=true.
            await handler.HandleJsonAsync(
                """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"get_status","arguments":{}}}""",
                CancellationToken.None);

            var (fileCount, totalBytes) = recorder.GetStats();
            Assert.Equal(1, fileCount);
            Assert.True(totalBytes > 0);

            var traceFile = Assert.Single(Directory.GetFiles(recorder.RawDirectory, "*.jsonl"));
            var rawText = File.ReadAllText(traceFile, Encoding.UTF8);
            var lines = rawText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(5, lines.Length); // session_start + where + manage_snapshots + confirm + get_status

            // Ни один секрет не попал на диск.
            Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", rawText);
            Assert.DoesNotContain("secretBearer123", rawText);
            Assert.DoesNotContain("super-secret-mcp-token-999999", rawText);
            Assert.DoesNotContain("Alice", rawText);
            Assert.DoesNotContain("topsecret42", rawText);
            Assert.DoesNotContain("private-nextdns-id", rawText);
            Assert.DoesNotContain("my-raw-secret", rawText);

            // Каждая строка — валидный JSON с ожидаемыми событиями.
            var parsed = lines.Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
            Assert.Equal("session_start", parsed[0]["event"]!.GetValue<string>());
            Assert.Equal("reagent", parsed[0]["client"]!["name"]!.GetValue<string>());
            Assert.Equal("tool_call", parsed[1]["event"]!.GetValue<string>());
            Assert.Equal("where", parsed[1]["tool"]!.GetValue<string>());
            Assert.Equal("confirm", parsed[3]["event"]!.GetValue<string>());
            Assert.Equal("mcp", parsed[3]["source"]!.GetValue<string>());
            Assert.True(parsed[4]["truncated"]!.GetValue<bool>());
            Assert.True(parsed[4]["result"]!["_truncated"]!.GetValue<bool>());

            // 3. Проверка ротации файлов при достижении maxFileBytes / maxFiles.
            var rotatingDir = Path.Combine(tempDir, "rot");
            var rotating = new McpTraceRecorder(
                rotatingDir,
                () => settings,
                hostVersion: "1.12.1",
                modVersion: McpProtocolHandler.ModVersion,
                maxFileBytes: 4096,
                maxFiles: 3,
                maxPayloadChars: 2048);

            var bigPayload = "{\"data\":\"" + new string('x', 1500) + "\"}";
            for (int i = 0; i < 15; i++)
                rotating.RecordToolCall("get_status", McpScope.Read, new JsonObject(), bigPayload, ok: true, durationMs: 5);

            var (rotCount, _) = rotating.GetStats();
            Assert.InRange(rotCount, 1, 3);

            int cleared = rotating.ClearAll();
            Assert.Equal(rotCount, cleared);
            Assert.Equal((0, 0L), rotating.GetStats());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Protocol_CheckRouteConflicts_FixRouteOrder_And_Position_WorkEndToEnd()
    {
        var api = new FakeAutomation();
        var settings = new McpSettings { AllowReadAndDiagnostics = true, AllowNetworkTestsAndAba = true, AllowControlAndEdits = true };
        var handler = new McpProtocolHandler(api, () => settings, "1.13.0");

        // 1. check_route_conflicts (Read).
        var checkJson = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"check_route_conflicts","arguments":{}}}""",
            CancellationToken.None);
        Assert.True(api.RouteConflictsChecked);
        var checkPayload = JsonNode.Parse(checkJson!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("bm1.osu.ppy.sh", checkPayload);
        Assert.Contains("\"hasAutoFixable\":true", checkPayload);

        // 2. fix_route_order (Control).
        var fixJson = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"fix_route_order","arguments":{}}}""",
            CancellationToken.None);
        Assert.True(api.RouteOrderFixed);
        var fixPayload = JsonNode.Parse(fixJson!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("\"movedCount\":1", fixPayload);
        Assert.Contains("\"snapshotId\":", fixPayload);

        // 3. position в set_user_rule, save_own_list и add_program_route.
        await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"set_user_rule","arguments":{"match":"domain","value":"example.com","mode":"direct","position":"bottom"}}}""",
            CancellationToken.None);
        Assert.Equal("bottom", api.LastRule?.Position);

        await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"save_own_list","arguments":{"name":"osu","entries":["osu.ppy.sh"],"mode":"proxy","dns":"tunnel","position":"top"}}}""",
            CancellationToken.None);
        Assert.Equal(("osu", "proxy", "tunnel", "top"), api.LastOwnListWithPosition);

        await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"add_program_route","arguments":{"program":"game.exe","domainsMode":"desync","position":"bottom"}}}""",
            CancellationToken.None);
        Assert.Equal(("game.exe", "desync", null, "bottom"), api.LastProgramWithPosition);
    }

    [Fact]
    public async Task Protocol_RejectsOversizedBatch_And_ScrubsExtraSecretSchemes()
    {
        var api = new FakeAutomation();
        var settings = new McpSettings { AllowReadAndDiagnostics = true };
        var handler = new McpProtocolHandler(api, () => settings, "1.13.2");

        var batch = new JsonArray();
        for (int i = 0; i < McpProtocolHandler.MaxBatchSize + 1; i++)
            batch.Add(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = i, ["method"] = "ping" });

        var resp = await handler.HandleJsonAsync(batch.ToJsonString(), CancellationToken.None);
        Assert.NotNull(resp);
        var parsed = JsonNode.Parse(resp!)!;
        Assert.Equal(-32600, parsed["error"]!["code"]!.GetValue<int>());

        var scrubbed = McpProtocolHandler.ScrubSecretText(
            "fail shadowsocks://abc@1.2.3.4:443 juicity://uuid:pw@1.2.3.4:443 passphrase=topsecret secret_key=mykey123");
        Assert.DoesNotContain("shadowsocks://", scrubbed);
        Assert.DoesNotContain("juicity://", scrubbed);
        Assert.DoesNotContain("topsecret", scrubbed);
        Assert.DoesNotContain("mykey123", scrubbed);
    }

    [Fact]
    public async Task Protocol_Mcp140_NewTools_Resources_Prompts_And_Settings114_WorkEndToEnd()
    {
        var api = new FakeAutomation();
        var settings = new McpSettings { AllowReadAndDiagnostics = true, AllowNetworkTestsAndAba = true, AllowControlAndEdits = true };
        var handler = new McpProtocolHandler(api, () => settings, "1.14.0");

        // 1. Новые инструменты: check_discord, probe_page_resources, pick_tunnel_server_desync.
        var dcJson = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"check_discord","arguments":{"computeAutoTune":true,"applyAutoTune":true,"symptoms":["voice","media"]}}}""",
            CancellationToken.None);
        Assert.Equal((true, true), (api.LastDiscordCheck!.Value.Compute, api.LastDiscordCheck.Value.Apply));
        Assert.Contains("snapshotId", dcJson!);

        var prJson = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"probe_page_resources","arguments":{"host":"seriesgraph.com","limit":10}}}""",
            CancellationToken.None);
        Assert.Equal(("seriesgraph.com", 10), api.LastPageResources);
        Assert.Contains("image.tmdb.org", prJson!);

        var tsdJson = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"pick_tunnel_server_desync","arguments":{"serverTag":"DE #1","apply":true}}}""",
            CancellationToken.None);
        Assert.Equal(("DE #1", true), api.LastTunnelServerDesyncPick);
        Assert.Contains("multidisorder", tsdJson!);

        // 2. UDP-рецепты в list_presets_and_recipes и set_service_route(udpRecipe).
        var presetsJson = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"list_presets_and_recipes","arguments":{"includeFakes":false}}}""",
            CancellationToken.None);
        Assert.Contains("udpRecipes", presetsJson!);
        Assert.Contains("game-filter", presetsJson!);

        await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"set_service_route","arguments":{"serviceOrList":"config/lists/discord-voice-net.txt","mode":"desync","udpRecipe":"pass"}}}""",
            CancellationToken.None);
        Assert.Equal(("config/lists/discord-voice-net.txt", null, "desync", "pass"), api.LastServiceRouteExtended);

        // 3. Профили DNS и ModDns в list_servers_and_dns и manage_custom_dns.
        var dnsListJson = await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"list_servers_and_dns","arguments":{}}}""",
            CancellationToken.None);
        Assert.Contains("yandex-doh", dnsListJson!);
        Assert.Contains("adblock:local", dnsListJson!);

        await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"manage_custom_dns","arguments":{"action":"save_profile","profileId":"cf-tun","name":"CF Tunnel","address":"1.1.1.1","type":"https","viaTunnel":true}}}""",
            CancellationToken.None);
        Assert.Equal(("cf-tun", "CF Tunnel", "1.1.1.1", "https", true), api.LastSavedDnsProfile);

        await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"manage_custom_dns","arguments":{"action":"remove_profile","profileId":"cf-tun"}}}""",
            CancellationToken.None);
        Assert.Equal("cf-tun", api.LastRemovedDnsProfile);

        // 4. Новые поля 1.14+ в update_settings и ApplySettingsPatch.
        await handler.HandleJsonAsync(
            """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"update_settings","arguments":{"optimizeWinws":false,"tunnelServerDesync":true,"tunnelServerDesyncRecipe":"multidisorder","tunStack":"System","tunnelIpv6":"Off","fakeIpInFullTunnel":false,"telegramProxyCfTls":"HttpFallback","telegramProxyCfTimeout":8,"pingUrl":"microsoft"}}}""",
            CancellationToken.None);
        Assert.NotNull(api.LastPatch);
        Assert.Equal(false, api.LastPatch!.OptimizeWinws);
        Assert.Equal(true, api.LastPatch.TunnelServerDesync);
        Assert.Equal("multidisorder", api.LastPatch.TunnelServerDesyncRecipe);
        Assert.Equal("System", api.LastPatch.TunStack);
        Assert.Equal("Off", api.LastPatch.TunnelIpv6);
        Assert.Equal(false, api.LastPatch.FakeIpInFullTunnel);
        Assert.Equal("HttpFallback", api.LastPatch.TelegramProxyCfTls);
        Assert.Equal(8, api.LastPatch.TelegramProxyCfTimeout);

        var (appliedSettings, changed, _, _, patchErr) = ModAutomationHost.ApplySettingsPatch(AppSettings.Fresh, api.LastPatch);
        Assert.Null(patchErr);
        Assert.NotNull(appliedSettings);
        Assert.False(appliedSettings!.OptimizeWinws);
        Assert.True(appliedSettings.TunnelServerDesync);
        Assert.Equal("multidisorder", appliedSettings.TunnelServerDesyncRecipe);
        Assert.Equal(TunStack.System, appliedSettings.TunStack);
        Assert.Equal(TunnelIpv6Mode.Off, appliedSettings.TunnelIpv6);
        Assert.False(appliedSettings.FakeIpInFullTunnel);
        Assert.Equal(TgCfTlsMode.HttpFallback, appliedSettings.TelegramProxyCfTls);
        Assert.Equal(8, appliedSettings.TelegramProxyCfTimeout);
        Assert.Equal(Ping.Microsoft, appliedSettings.PingUrl);
        Assert.Contains("TunnelServerDesync=True", changed);

        // 5. Новые ресурсы и промпты + исправленное описание fakeIpMemory.
        var resList = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":10,"method":"resources/list"}""", CancellationToken.None);
        Assert.Contains("netzapret://routes/conflicts", resList!);
        Assert.Contains("netzapret://mods", resList!);

        var promptList = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":11,"method":"prompts/list"}""", CancellationToken.None);
        Assert.Contains("fix_discord", promptList!);
        Assert.Contains("diagnose_vpn", promptList!);

        var toolsList = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":12,"method":"tools/list"}""", CancellationToken.None);
        Assert.DoesNotContain("без записи на диск", toolsList!);
    }

    [Fact]
    public void PartnerCard_RendersAndPersistsDismissState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-mcp-partner-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(dir, "data");
        Directory.CreateDirectory(dataDir);

        try
        {
            Sta.Run(() =>
            {
                var mod = new McpModEntry();
                var ctx = new StubModContext(dir, dataDir, new FakeAutomation());
                mod.Initialize(ctx);
                try
                {
                    var view = mod.CreateSettingsView();
                    var card = FindByName<Border>(view, "PartnerCard");
                    var logo = FindByName<System.Windows.Shapes.Path>(view, "PartnerLogo");
                    var promoBtn = FindByName<Button>(view, "CopyPartnerPromoButton");
                    var openBtn = FindByName<Button>(view, "OpenPartnerButton");
                    var dismissBtn = FindByName<Button>(view, "DismissPartnerButton");

                    Assert.NotNull(card);
                    Assert.NotNull(logo);
                    Assert.NotNull(promoBtn);
                    Assert.NotNull(openBtn);
                    Assert.NotNull(dismissBtn);
                    Assert.Equal(Visibility.Visible, card!.Visibility);

                    dismissBtn!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                    Assert.Equal(Visibility.Collapsed, card.Visibility);
                    Assert.True(McpSettings.Load(dataDir).HidePartnerCard);

                    // После повторного создания вкладки скрытая карточка остаётся скрытой.
                    var view2 = mod.CreateSettingsView();
                    var card2 = FindByName<Border>(view2, "PartnerCard");
                    Assert.NotNull(card2);
                    Assert.Equal(Visibility.Collapsed, card2!.Visibility);
                }
                finally
                {
                    mod.Shutdown();
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T match && match.Name == name)
            return match;

        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                var found = FindByName<T>(dep, name);
                if (found is not null)
                    return found;
            }
        }

        return null;
    }

    private sealed class StubModContext(string modDir, string dataDir, IModAutomation automation) : IModContext
    {
        public int ApiVersion => 2;
        public string HostVersion => "1.14.1";
        public ModMetadata Mod { get; } = new("mcp", "MCP для ИИ-агентов", "1.4.2", "RixyPow", null, modDir, dataDir);
        public bool IsDarkTheme => true;
        public IModAutomation? Automation => automation;
#pragma warning disable CS0067
        public event Action? ThemeChanged;
#pragma warning restore CS0067
        public void RegisterTab(ModTab tab) { }
        public void SetTabBadge(string tabId, bool shown) { }
        public void RegisterRailButton(ModRailButton button) { }
        public void RegisterHomeAction(ModHomeAction action) { }
        public void RegisterTrayItem(ModTrayItem item) { }
        public void RegisterSearchTask(ModSearchTask task) { }
        public void RegisterDoctorCheck(string sectionTitle, Func<IReadOnlyList<ModDoctorItem>> check) { }
        public void RegisterSingBoxHook(Action<SingBoxHookContext> hook) { }
        public void RegisterSupervisorService(ModProcessServiceSpec service) { }
        public void Log(string message) { }
        public void OpenSection(string sectionKey) { }
        public void OfferEnginesRestart(string reason) { }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
            dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("Не найден корень репозитория NetZapret.sln.");
    }

    private static int FindFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
