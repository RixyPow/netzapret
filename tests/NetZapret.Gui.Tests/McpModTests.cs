using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NetZapret.Core.Mods;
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
            DnsServer = "8.8.4.4",
            DnsLeakGuard = true,
        };

        public ModSettingsSnapshot GetSettings() => new()
        {
            Mode = "Selective",
            DesyncEnabled = true,
            TunnelEnabled = true,
            PresetName = "Universal V13 Lite",
            CaptureWidth = "Preset",
            DnsVia = "Auto",
            DnsServer = "8.8.4.4",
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

        public Task<ModProbeResult> ProbeSiteAsync(string host, string mode = "auto", string? pinnedIp = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModProbeResult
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
            });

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
        var instructions = init["result"]!["instructions"]!.GetValue<string>();
        Assert.Contains("add_program_route", instructions);
        Assert.Contains("VPN всегда последним", instructions);
        Assert.Contains("seqovl-4pda", instructions);
        Assert.Contains("manage_snapshots(action=\"confirm\")", instructions);
        Assert.DoesNotContain("confirm_change", instructions);

        var toolsJson = await handler.HandleJsonAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", CancellationToken.None);
        var tools = JsonNode.Parse(toolsJson!)!["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>())
            .ToHashSet();

        Assert.Contains("get_status", tools);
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

        // Новые права: чтение hosts/tg/mods разрешено, а правки hosts/модов/старт watch и блокчек — запрещены.
        foreach (var readTool in new[] { "get_hosts_and_pins", "get_tg_proxy_status", "list_mods" })
        {
            var r = await handler.HandleJsonAsync("{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/call\",\"params\":{\"name\":\"" + readTool + "\",\"arguments\":{}}}", CancellationToken.None);
            Assert.False(JsonNode.Parse(r!)!["result"]!["isError"]!.GetValue<bool>());
        }

        foreach (var denied in new[]
        {
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"run_blockcheck","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"capture_watch","arguments":{"durationSeconds":5}}}""",
            """{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"manage_hosts_pins","arguments":{"action":"unpin","names":["example.com"]}}}""",
            """{"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"name":"set_mod_enabled","arguments":{"modId":"molt","enabled":false}}}""",
            """{"jsonrpc":"2.0","id":15,"method":"tools/call","params":{"name":"control_watch","arguments":{"action":"start"}}}""",
        })
        {
            var r = await handler.HandleJsonAsync(denied, CancellationToken.None);
            Assert.True(JsonNode.Parse(r!)!["result"]!["isError"]!.GetValue<bool>());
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
        var archivePath = Path.Combine(root, "docs", "mods", "mcp-1.0.0.nzmod");

        Assert.True(File.Exists(catalogPath));
        Assert.True(File.Exists(archivePath));

        var mods = ModsCatalog.Parse(File.ReadAllText(catalogPath, Encoding.UTF8));
        var mcp = Assert.Single(mods, m => m.Id == "mcp");

        Assert.Equal(ModTrust.Official, mcp.Trust);
        Assert.Equal(ModManifest.CurrentApiVersion, mcp.ApiVersion);
        Assert.Equal("\uE99A", mcp.Icon);
        Assert.Equal(new FileInfo(archivePath).Length, mcp.Size);

        var actualSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();
        Assert.Equal(actualSha, mcp.Sha256);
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
