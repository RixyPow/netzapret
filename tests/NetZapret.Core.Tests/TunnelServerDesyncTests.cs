using System.Net;
using NetZapret.Core;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class TunnelServerDesyncTests : IDisposable
{
    private readonly string _tempDir;

    public TunnelServerDesyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nz-tsd-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static ZapretPreset SamplePreset(bool ctrackDisabled = false, bool withBlobs = true)
    {
        var globals = new List<string>
        {
            "--lua-init=@lua/zapret-lib.lua",
            "--lua-init=@lua/zapret-antidpi.lua",
            "--lua-init=@lua/zapret-auto.lua",
        };

        if (withBlobs)
            globals.Add("--blob=tls_google:@bin/tls_clienthello_www_google_com.bin");

        if (ctrackDisabled)
            globals.Add("--ctrack-disable=1");

        globals.Add("--wf-tcp-out=80,443");

        return new ZapretPreset
        {
            Name = "TestPreset",
            FilePath = "TestPreset.txt",
            GlobalArguments = globals,
            Sections =
            [
                new ZapretSection
                {
                    Name = "Web TLS",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["multidisorder:pos=1,midsld"],
                    RawArguments =
                    [
                        "--filter-tcp=443",
                        "--lua-desync=multidisorder:pos=1,midsld",
                    ],
                },
            ],
        };
    }

    [Fact]
    public void Defaults_are_disabled_and_use_multidisorder_effectively()
    {
        var settings = new AppSettings();
        Assert.False(settings.TunnelServerDesync);
        Assert.Null(settings.TunnelServerDesyncRecipe);
        Assert.Equal("multidisorder", TunnelServerDesync.EffectiveRecipeId(settings.TunnelServerDesyncRecipe));
        Assert.Equal("multidisorder", TunnelServerDesync.EffectiveRecipeId(RecipeCatalog.Pass));
        Assert.Equal("multidisorder", TunnelServerDesync.EffectiveRecipeId("nonexistent-recipe-id"));
    }

    [Fact]
    public void AutoPickOrder_and_Choices_only_reference_real_non_pass_catalog_recipes()
    {
        Assert.NotEmpty(TunnelServerDesync.Choices);
        Assert.DoesNotContain(TunnelServerDesync.Choices, r => r.Id.Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(TunnelServerDesync.Choices, r => r.Id == TunnelServerDesync.DefaultRecipeId);

        Assert.NotEmpty(TunnelServerDesync.AutoPickOrder);
        foreach (var id in TunnelServerDesync.AutoPickOrder)
        {
            var found = RecipeCatalog.Find(id);
            Assert.NotNull(found);
            Assert.NotEqual(RecipeCatalog.Pass, found.Id, StringComparer.OrdinalIgnoreCase);
            Assert.NotEmpty(found.Steps);
        }
    }

    [Fact]
    public void ResolveForPreset_falls_back_to_multidisorder_when_blob_missing()
    {
        var providers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["fake"] = "zapret-antidpi.lua",
            ["multidisorder"] = "zapret-antidpi.lua",
        };

        var presetWithoutBlobs = SamplePreset(withBlobs: false);
        var (recipe, fellBack) = TunnelServerDesync.ResolveForPreset("fake-multidisorder", presetWithoutBlobs, providers);

        Assert.True(fellBack);
        Assert.Equal(TunnelServerDesync.DefaultRecipeId, recipe.Id);

        var presetWithBlobs = SamplePreset(withBlobs: true);
        var (kept, keptFellBack) = TunnelServerDesync.ResolveForPreset("fake-multidisorder", presetWithBlobs, providers);

        Assert.False(keptFellBack);
        Assert.Equal("fake-multidisorder", kept.Id);
    }

    [Fact]
    public void WriteLists_normalizes_and_deduplicates_addresses_and_writes_singbox()
    {
        var ipSetPath = Path.Combine(_tempDir, "servers.txt");
        var appListPath = Path.Combine(_tempDir, "singbox.txt");

        var (writtenIp, writtenApp) = TunnelServerDesync.WriteLists(
            [
                IPAddress.Parse("198.51.100.10"),
                IPAddress.Parse("::ffff:198.51.100.10"),
                IPAddress.Parse("2001:db8::1"),
                IPAddress.Parse("2001:db8::1"),
            ],
            ipSetPath,
            appListPath);

        var ips = File.ReadAllLines(writtenIp);
        Assert.Equal(["198.51.100.10", "2001:db8::1"], ips);

        var apps = File.ReadAllLines(writtenApp);
        Assert.Equal([OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box"], apps);
    }

    [Fact]
    public void Hybrid_build_places_vpn_server_profile_above_shield_widens_ports_and_skips_ramp()
    {
        var ipSetPath = Path.Combine(_tempDir, "desync-tunnel-servers.txt");
        var appListPath = Path.Combine(_tempDir, "tunnel-singbox.txt");
        var excludePath = Path.Combine(_tempDir, "exclude.txt");
        var directAppPath = Path.Combine(_tempDir, "direct-app.txt");

        TunnelServerDesync.WriteLists([IPAddress.Parse("198.51.100.10")], ipSetPath, appListPath);
        File.WriteAllText(excludePath, "ya.ru\n");
        File.WriteAllText(directAppPath, "browser.exe\n");

        var recipe = RecipeCatalog.Find("multidisorder")!;
        var profile = new TunnelServerDesyncProfile
        {
            RecipeId = recipe.Id,
            RecipeTitle = recipe.Title,
            Steps = recipe.Steps,
            Addresses = [IPAddress.Parse("198.51.100.10")],
            Ports = [443, 8443],
            IpSetPath = ipSetPath,
            SingBoxAppListPath = appListPath,
        };

        var built = WinwsCommandLine.Build(
            SamplePreset(),
            excludeList: excludePath,
            capture: CaptureWidth.Sites,
            processDesync: new ProcessDesyncConfig { DirectAppListPath = directAppPath },
            tunnelServerDesync: profile);

        // Глобальный --applist=nz_app_tunnel должен присутствовать.
        Assert.Contains(built, a => a.StartsWith($"--applist={TunnelServerDesync.AppListName}:@", StringComparison.OrdinalIgnoreCase));

        int vpnIndex = built.ToList().FindIndex(a => a.StartsWith($"--name={TunnelServerDesync.ProfileNamePrefix}", StringComparison.Ordinal));
        int appDirectIndex = built.ToList().FindIndex(a => a.Contains("--filter-applist=nz_app_direct", StringComparison.OrdinalIgnoreCase));
        int shieldIndex = built.ToList().FindIndex(a => a.StartsWith("--name=NetZapret: не трогать", StringComparison.Ordinal));

        Assert.True(vpnIndex >= 0, "Профиль десинка серверов VPN должен присутствовать.");
        Assert.True(appDirectIndex > vpnIndex, "Профиль серверов VPN должен стоять выше программного щита.");
        Assert.True(shieldIndex > vpnIndex, "Профиль серверов VPN должен стоять выше доменного щита (REALITY с российским SNI).");

        // Нестандартный порт 8443 должен попасть в --wf-tcp-out даже при узком захвате Web.
        var wfTcpOut = built.First(a => a.StartsWith("--wf-tcp-out=", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("8443", wfTcpOut);

        // В профиле должен быть --filter-applist=nz_app_tunnel и не должно быть nz_first2:ramp от ScaleRamp.
        var profileSlice = built.Skip(vpnIndex).TakeWhile(a => a != "--new").ToList();
        Assert.Contains($"--filter-applist={TunnelServerDesync.AppListName}", profileSlice);
        Assert.Contains("--filter-tcp=443,8443", profileSlice);
        Assert.DoesNotContain(profileSlice, a => a.Contains("nz_first2", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Hybrid_build_omits_applist_when_preset_disables_conntrack()
    {
        var ipSetPath = Path.Combine(_tempDir, "desync-tunnel-servers.txt");
        var appListPath = Path.Combine(_tempDir, "tunnel-singbox.txt");
        TunnelServerDesync.WriteLists([IPAddress.Parse("198.51.100.10")], ipSetPath, appListPath);

        var recipe = RecipeCatalog.Find("multidisorder")!;
        var profile = new TunnelServerDesyncProfile
        {
            RecipeId = recipe.Id,
            RecipeTitle = recipe.Title,
            Steps = recipe.Steps,
            Addresses = [IPAddress.Parse("198.51.100.10")],
            Ports = [443],
            IpSetPath = ipSetPath,
            SingBoxAppListPath = appListPath,
        };

        var built = WinwsCommandLine.Build(SamplePreset(ctrackDisabled: true), tunnelServerDesync: profile);

        Assert.Contains(built, a => a.StartsWith($"--name={TunnelServerDesync.ProfileNamePrefix}", StringComparison.Ordinal));
        Assert.DoesNotContain(built, a => a.StartsWith("--applist=", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(built, a => a.StartsWith("--filter-applist=", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildTunnelOnlyLine_captures_only_server_ips_outbound_and_redacts_in_snapshot()
    {
        var ipSetPath = Path.Combine(_tempDir, "desync-tunnel-servers.txt");
        var appListPath = Path.Combine(_tempDir, "tunnel-singbox.txt");
        IPAddress[] ips = [IPAddress.Parse("198.51.100.10"), IPAddress.Parse("2001:db8::1")];
        TunnelServerDesync.WriteLists(ips, ipSetPath, appListPath);

        var recipe = RecipeCatalog.Find("fake-multidisorder")!;
        var profile = new TunnelServerDesyncProfile
        {
            RecipeId = recipe.Id,
            RecipeTitle = recipe.Title,
            Steps = recipe.Steps,
            Addresses = ips,
            Ports = [443, 8443],
            IpSetPath = ipSetPath,
            SingBoxAppListPath = appListPath,
        };

        var line = TunnelServerDesync.BuildTunnelOnlyLine(SamplePreset(), profile);
        Assert.NotNull(line);

        Assert.Contains("--ctrack-timeouts=60:43200:60:300", line);
        Assert.Contains("--wf-tcp-out=443,8443", line);
        // Без --wf-tcp-in, чтобы входящий поток данных VPN не заходил в WinDivert (SYN/RST/FIN для autottl winws2 берёт сам).
        Assert.DoesNotContain(line, a => a.StartsWith("--wf-tcp-in=", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(line, a => a.StartsWith("--wf-raw-filter=", StringComparison.Ordinal)
            && a.Contains("ip.DstAddr==198.51.100.10")
            && a.Contains("ipv6.DstAddr==2001:db8::1"));
        Assert.Contains(line, a => a.StartsWith($"--applist={TunnelServerDesync.AppListName}:@", StringComparison.Ordinal));
        Assert.Contains($"--filter-applist={TunnelServerDesync.AppListName}", line);
        Assert.Contains("--out-range=-d8", line);

        // Снимок аргументов обязан вычистить все IP серверов VPN.
        var snapshot = WinwsCommandLine.FormatArgsSnapshot("Серверы VPN", line, ips);
        Assert.DoesNotContain("198.51.100.10", snapshot);
        Assert.DoesNotContain("2001:db8::1", snapshot);
        Assert.Contains("<server-ip>", snapshot);

        var snapPath = Path.Combine(_tempDir, "winws2-args.txt");
        File.WriteAllText(snapPath, snapshot);
        Assert.True(TunnelServerDesync.IsActiveInArgsSnapshot(snapPath));
    }

    [Fact]
    public void BuildProbeLine_scopes_windivert_filter_to_single_endpoint()
    {
        var recipe = RecipeCatalog.Find("hostfakesplit")!;
        var lineV4 = TunnelServerDesync.BuildProbeLine(SamplePreset(), IPAddress.Parse("198.51.100.42"), 8443, recipe);

        Assert.Contains("--wf-tcp-out=8443", lineV4);
        Assert.DoesNotContain(lineV4, a => a.StartsWith("--wf-tcp-in=", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("--filter-tcp=8443", lineV4);
        Assert.Contains("--out-range=-d8", lineV4);
        Assert.Contains(lineV4, a => a.StartsWith("--wf-raw-filter=", StringComparison.Ordinal)
            && a.Contains("outbound and tcp and ip.DstAddr==198.51.100.42 and tcp.DstPort==8443")
            && a.Contains("inbound and tcp and ip.SrcAddr==198.51.100.42 and tcp.SrcPort==8443"));

        var lineV6 = TunnelServerDesync.BuildProbeLine(SamplePreset(), IPAddress.Parse("2001:db8::42"), 443, recipe);
        Assert.Contains(lineV6, a => a.StartsWith("--wf-raw-filter=", StringComparison.Ordinal)
            && a.Contains("ipv6.DstAddr==2001:db8::42 and tcp.DstPort==443")
            && a.Contains("ipv6.SrcAddr==2001:db8::42 and tcp.SrcPort==443"));
    }

    [Fact]
    public void ReadTcpTargets_keeps_only_external_tcp_outbounds_in_priority_order()
    {
        var cfgPath = Path.Combine(_tempDir, "singbox.json");
        File.WriteAllText(cfgPath, """
            {
              "outbounds": [
                { "type": "vless", "tag": "vless-1", "server": "198.51.100.1", "server_port": 443 },
                { "type": "trojan", "tag": "trojan-pin", "server": "198.51.100.2", "server_port": 8443 },
                { "type": "vless", "tag": "vless-mkcp", "server": "198.51.100.3", "server_port": 443, "transport": { "type": "mkcp" } },
                { "type": "hysteria2", "tag": "hy2-1", "server": "198.51.100.4", "server_port": 443 },
                { "type": "tuic", "tag": "tuic-1", "server": "198.51.100.5", "server_port": 443 },
                { "type": "socks", "tag": "mod-local", "server": "127.0.0.1", "server_port": 10808 },
                { "type": "direct", "tag": "direct" }
              ],
              "endpoints": [
                { "type": "wireguard", "tag": "wg-1", "peers": [ { "address": "198.51.100.6", "port": 51820 } ] }
              ]
            }
            """);

        var targets = TunnelEndpoints.ReadTcpTargets(cfgPath, ["trojan-pin"]);

        Assert.Equal([IPAddress.Parse("198.51.100.2"), IPAddress.Parse("198.51.100.1")], targets.Addresses);
        Assert.Equal([443, 8443], targets.Ports);
    }

    [Fact]
    public void PendingChangesDiff_tracks_and_reverts_tunnel_server_desync()
    {
        static ConfigSnapshot Snap(AppSettings s) => new() { Settings = s, UserRules = [] };

        var baseline = Snap(new AppSettings());
        var recipeOnlyWhileOff = Snap(new AppSettings { TunnelServerDesyncRecipe = "hostfakesplit" });
        Assert.Empty(PendingChangesDiff.Compute(baseline, recipeOnlyWhileOff));

        var enabled = Snap(new AppSettings { TunnelServerDesync = true, TunnelServerDesyncRecipe = "hostfakesplit" });
        var changes = PendingChangesDiff.Compute(baseline, enabled);
        var item = Assert.Single(changes, c => c.Key == "vpn.server_desync");
        Assert.Equal("Выкл", item.OldValue);
        Assert.Contains("hostfakesplit", item.NewValue);

        var reverted = PendingChangesDiff.RevertOne(baseline, enabled, "vpn.server_desync");
        Assert.False(reverted.Settings.TunnelServerDesync);
        Assert.Null(reverted.Settings.TunnelServerDesyncRecipe);
        Assert.Empty(PendingChangesDiff.Compute(baseline, reverted));

        var revertedAll = PendingChangesDiff.RevertAll(baseline, enabled);
        Assert.False(revertedAll.Settings.TunnelServerDesync);
        Assert.Null(revertedAll.Settings.TunnelServerDesyncRecipe);
    }

    [Fact]
    public void Picker_filters_tcp_servers_selects_preferred_or_failing_and_pins_host_to_ip()
    {
        var vless = new ProxyServer { Protocol = ProxyProtocol.Vless, Tag = "NL VLESS", Host = "nl.example.com", Port = 443, Credential = "uuid" };
        var trojan = new ProxyServer { Protocol = ProxyProtocol.Trojan, Tag = "DE Trojan", Host = "de.example.com", Port = 8443, Credential = "pwd", Sni = "custom.sni" };
        var mkcp = new ProxyServer { Protocol = ProxyProtocol.Vless, Tag = "PL mKCP", Host = "198.51.100.7", Port = 443, Credential = "uuid", Transport = "mkcp" };
        var hy2 = new ProxyServer { Protocol = ProxyProtocol.Hysteria2, Tag = "FI Hy2", Host = "198.51.100.8", Port = 443, Credential = "pwd" };
        var localMod = new ProxyServer { Protocol = ProxyProtocol.Socks, Tag = "Mod", Host = "127.0.0.1", Port = 10808, Credential = "", CustomProtocolScheme = "molt" };

        Assert.True(TunnelServerDesyncPicker.IsTcpServer(vless));
        Assert.True(TunnelServerDesyncPicker.IsTcpServer(trojan));
        Assert.False(TunnelServerDesyncPicker.IsTcpServer(mkcp));
        Assert.False(TunnelServerDesyncPicker.IsTcpServer(hy2));
        Assert.False(TunnelServerDesyncPicker.IsTcpServer(localMod));

        // Закреплённый TCP-сервер имеет приоритет.
        Assert.Equal("DE Trojan", TunnelServerDesyncPicker.SelectTargetServer([hy2, vless, trojan], "DE Trojan")?.Tag);

        // Закреплённый UDP-сервер пропускается, выбирается первый проблемный TCP из кэша здоровья.
        var health = ServerHealthCache.Load(Path.Combine(_tempDir, "health.json"));
        health.Set(new ServerHealth { Tag = "DE Trojan", Success = false, CheckedAt = DateTimeOffset.UtcNow }, () => true);
        Assert.Equal("DE Trojan", TunnelServerDesyncPicker.SelectTargetServer([hy2, vless, trojan], "FI Hy2", health)?.Tag);

        // PinHostToIp сохраняет исходный домен в SNI, если SNI был пуст, и не трогает явный SNI.
        var pinnedVless = TunnelServerDesyncPicker.PinHostToIp(vless, IPAddress.Parse("198.51.100.9"));
        Assert.Equal("198.51.100.9", pinnedVless.Host);
        Assert.Equal("nl.example.com", pinnedVless.Sni);

        var pinnedTrojan = TunnelServerDesyncPicker.PinHostToIp(trojan, IPAddress.Parse("198.51.100.10"));
        Assert.Equal("198.51.100.10", pinnedTrojan.Host);
        Assert.Equal("custom.sni", pinnedTrojan.Sni);
    }

    [Fact]
    public void Doctor_Proxy_reports_tunnel_server_desync_status_and_warns_with_warp()
    {
        var offLines = Doctor.Proxy(new AppSettings
        {
            Mode = OperatingMode.Selective,
            SubscriptionUrl = "https://example.invalid/sub",
            TunnelServerDesync = false,
        });
        Assert.DoesNotContain(offLines, l => l.Text.Contains("Десинк для серверов VPN", StringComparison.Ordinal));

        var onLines = Doctor.Proxy(new AppSettings
        {
            Mode = OperatingMode.Selective,
            SubscriptionUrl = "https://example.invalid/sub",
            TunnelServerDesync = true,
            TunnelServerDesyncRecipe = "hostfakesplit",
        });
        var onCheck = Assert.Single(onLines, l => l.Text.Contains("Десинк для серверов VPN", StringComparison.Ordinal));
        Assert.Equal(DoctorLevel.Ok, onCheck.Level);
        Assert.Contains(TunnelServerDesync.RecipeTitle("hostfakesplit"), onCheck.Text);

        var warpLines = Doctor.Proxy(new AppSettings
        {
            Mode = OperatingMode.Selective,
            WarpEnabled = true,
            TunnelServerDesync = true,
        });
        var warpCheck = Assert.Single(warpLines, l => l.Text.Contains("Десинк для серверов VPN", StringComparison.Ordinal));
        Assert.Equal(DoctorLevel.Warn, warpCheck.Level);
    }
}
