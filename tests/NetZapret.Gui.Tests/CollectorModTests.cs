using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NetZapret.CollectorMod;
using NetZapret.Core.Mods;
using NetZapret.Gui;
using NetZapret.Gui.Mods;
using NetZapret.Gui.Views;
using NetZapret.ModApi;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class CollectorModTests
{
    private const string Uuid1 = "11111111-2222-3333-4444-555555555555";
    private const string Uuid2 = "22222222-3333-4444-5555-666666666666";
    private const string ValidPbk = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Fact]
    public void ProxyProbe_ParseCloudflareTraceCountry_extracts_valid_iso2_only()
    {
        const string trace = """
            fl=12f34
            h=www.cloudflare.com
            ip=203.0.113.10
            ts=1735000000.123
            loc=de
            colo=FRA
            """;

        Assert.Equal("DE", ProxyProbe.ParseCloudflareTraceCountry(trace));
        Assert.Equal("RU", ProxyProbe.ParseCloudflareTraceCountry("loc=RU\n"));
        Assert.Null(ProxyProbe.ParseCloudflareTraceCountry("loc=XX\n"));
        Assert.Null(ProxyProbe.ParseCloudflareTraceCountry("loc=T1\n"));
        Assert.Null(ProxyProbe.ParseCloudflareTraceCountry("loc=INVALID\n"));
        Assert.Null(ProxyProbe.ParseCloudflareTraceCountry(string.Empty));
    }

    [Fact]
    public void ModProxyToolsHost_parses_deduplicates_hides_secrets_and_isolates_own_subscription()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "mod-data");
            var subsDir = Path.Combine(temp, "subs");
            var bookPath = Path.Combine(temp, "subscriptions.json");

            // В книге уже лежит личная подписка пользователя — мод не должен её видеть или трогать.
            var initialBook = new SubscriptionBook
            {
                Entries =
                [
                    new SubscriptionEntry
                    {
                        Name = "Личная платная",
                        Url = "https://user-panel.example/sub/SUPER_SECRET_TOKEN",
                        InPool = true,
                    },
                ],
            };
            initialBook.Save(bookPath);

            int changedEvents = 0;
            var host = new ModProxyToolsHost(
                "collector",
                dataDir,
                _ => { },
                () => changedEvents++,
                subscriptionsDirectory: subsDir,
                bookPath: bookPath);

            var rawText = $"""
                Вот свежие ключи:
                `vless://{Uuid1}@192.0.2.10:443?security=reality&amp;sni=a.example&amp;pbk={ValidPbk}&amp;pqv=MLKEY&amp;mystery_param=TOPSECRET#One`
                vless://{Uuid1}@192.0.2.10:443?security=reality&sni=a.example&pbk={ValidPbk}&pqv=MLKEY#DuplicateTag
                trojan://p#ssword@192.0.2.11:443?sni=b.example#TrHash
                """;

            var parsed = host.ParseContent(rawText, deduplicate: true);
            Assert.Equal(2, parsed.Candidates.Count);
            Assert.True(parsed.Candidates[0].RealityMlkemHint);
            Assert.True(parsed.Candidates[0].IsUri);
            Assert.DoesNotContain(Uuid1, parsed.Candidates[0].Identity);
            Assert.DoesNotContain("p#ssword", parsed.Candidates[1].Identity);
            Assert.Contains("mysteryparam", parsed.UnknownQueryKeys);
            Assert.DoesNotContain("TOPSECRET", string.Join(',', parsed.UnknownQueryKeys));

            // До сохранения собственной подписки нет — личную подписку пользователя мод не видит.
            var before = host.GetOwnSubscription();
            Assert.False(before.Exists);
            Assert.Empty(host.ReadOwnSubscription());

            // Сохраняем собственную подписку (по умолчанию выключена в пуле).
            var body = string.Join('\n', parsed.Candidates.Select((c, i) => host.ReplaceFragment(c.RawPayload, $"Сервер {i + 1}")));
            var saved = host.SaveOwnSubscription("Бесплатные (Коллектор)", body, enableInPool: false);
            Assert.True(saved.Ok, saved.Message);
            Assert.Equal(2, saved.SavedCount);
            Assert.NotNull(saved.Info);
            Assert.True(saved.Info!.Exists);
            Assert.False(saved.Info.InPool);
            Assert.StartsWith(LocalSubscriptions.Scheme, saved.Info.LocalUrl!);
            var firstUrl = saved.Info.LocalUrl!;

            // Повторное сохранение перезаписывает тот же local:// слот, не плодя дубликаты.
            var saved2 = host.SaveOwnSubscription("Бесплатные (обновлено)", body, enableInPool: true);
            Assert.True(saved2.Ok);
            Assert.Equal(firstUrl, saved2.Info!.LocalUrl);
            Assert.True(saved2.Info.InPool);
            Assert.Equal(2, host.ReadOwnSubscription().Count);

            var bookAfterSave = SubscriptionBook.Load(bookPath, mergeSettingsUrl: false);
            Assert.Equal(2, bookAfterSave.Entries.Count);

            // Удаление собственной подписки не трогает личную подписку пользователя.
            Assert.True(host.RemoveOwnSubscription());
            Assert.False(host.GetOwnSubscription().Exists);

            var bookAfterRemove = SubscriptionBook.Load(bookPath, mergeSettingsUrl: false);
            Assert.Single(bookAfterRemove.Entries);
            Assert.Equal("Личная платная", bookAfterRemove.Entries[0].Name);
            Assert.True(changedEvents >= 3);
        }
        finally
        {
            CleanupDir(temp);
        }
    }

    [Fact]
    public async Task ModProxyToolsHost_BuildValidatedSubscriptionBody_renames_uri_and_drops_invalid_outbounds()
    {
        var temp = CreateTempDir();
        try
        {
            var host = new ModProxyToolsHost(
                "collector",
                Path.Combine(temp, "data"),
                _ => { },
                () => { },
                subscriptionsDirectory: Path.Combine(temp, "subs"),
                bookPath: Path.Combine(temp, "book.json"),
                checkOverride: (json, _) =>
                {
                    bool bad = json.Contains("\"tag\": \"BadNode\"", StringComparison.Ordinal);
                    return Task.FromResult<(bool, string?)>(
                        bad ? (false, "FATAL[0000] initialize outbound/vless[BadNode]: invalid") : (true, null));
                });

            var parsed = host.ParseContent(
                $"trojan://p#ss@192.0.2.1:443?sni=a.example#Old1\n"
                + $"vless://{Uuid1}@192.0.2.2:443?security=tls&sni=b.example#Old2\n");

            var validated = await host.BuildValidatedSubscriptionBodyAsync(
            [
                (parsed.Candidates[0], "🇩🇪 DE · Trojan · 95 мс"),
                (parsed.Candidates[1], "BadNode"),
            ]);

            Assert.Equal(1, validated.ValidCount);
            Assert.Equal(1, validated.RejectedCount);
            Assert.Contains("trojan://p#ss@192.0.2.1:443", validated.Body);

            var (reparsed, errors) = SubscriptionParser.ParseBody(validated.Body);
            Assert.Empty(errors);
            Assert.Single(reparsed);
            Assert.Equal("p#ss", reparsed[0].Credential);
            Assert.Equal("🇩🇪 DE · Trojan · 95 мс", reparsed[0].Tag);
        }
        finally
        {
            CleanupDir(temp);
        }
    }

    [Fact]
    public async Task CollectorEngine_runs_two_stage_pipeline_with_balanced_selection_filters_and_geo_rename()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "data");
            var subsDir = Path.Combine(temp, "subs");
            var bookPath = Path.Combine(temp, "book.json");

            // Локальный файл-источник: 1 живой DE (быстрый), 1 живой RU (должен отсеяться ExcludeRussia),
            // 1 незашифрованный VLESS security=none (должен отсеяться RequireTlsOrReality).
            var localSourcePath = Path.Combine(temp, "local-list.txt");
            File.WriteAllText(localSourcePath, string.Join('\n',
                $"vless://{Uuid1}@192.0.2.10:443?security=reality&sni=de.example&pbk={ValidPbk}#RawDE",
                $"vless://{Uuid1}@192.0.2.11:443?security=reality&sni=ru.example&pbk={ValidPbk}#RawRU",
                $"vless://{Uuid1}@192.0.2.12:80?security=none#RawPlain"), new UTF8Encoding(false));

            // HTTP-источник: 1 живой NL (средняя скорость), 1 живой FI (но медленный на этапе 2 < 2 Мбит/с),
            // 1 мёртвый US, и дубликат DE (должен отсеяться дедупликацией).
            var httpBody = string.Join('\n',
                $"trojan://pw#1@192.0.2.20:443?sni=nl.example#RawNL",
                $"hy2://hypw@192.0.2.21:443/?sni=fi.example#RawFI",
                $"vless://{Uuid2}@192.0.2.22:443?security=tls&sni=dead.example#RawDead",
                $"vless://{Uuid1}@192.0.2.10:443?security=reality&sni=de.example&pbk={ValidPbk}#DuplicateDE");

            var http = new HttpClient(new StubHttpHandler(httpBody));

            int probeStages = 0;
            ProbeOptions? capturedStage1Options = null;
            var host = new ModProxyToolsHost(
                "collector",
                dataDir,
                _ => { },
                () => { },
                subscriptionsDirectory: subsDir,
                bookPath: bookPath,
                probeOverride: (servers, opts, onResult, _) =>
                {
                    if (Interlocked.Increment(ref probeStages) == 1)
                        capturedStage1Options = opts;
                    var list = new List<ProbeResult>();
                    foreach (var s in servers)
                    {
                        ProbeResult r = s.Host switch
                        {
                            "192.0.2.10" => new ProbeResult
                            {
                                ServerTag = s.Tag,
                                Success = true,
                                Latency = TimeSpan.FromMilliseconds(140),
                                CountryCode = opts.DetectCountry ? "DE" : null,
                                DownloadMbps = opts.MeasureSpeed ? 28.4 : null,
                            },
                            "192.0.2.11" => new ProbeResult
                            {
                                ServerTag = s.Tag,
                                Success = true,
                                Latency = TimeSpan.FromMilliseconds(45),
                                CountryCode = opts.DetectCountry ? "RU" : null,
                                DownloadMbps = opts.MeasureSpeed ? 50.0 : null,
                            },
                            "192.0.2.20" => new ProbeResult
                            {
                                ServerTag = s.Tag,
                                Success = true,
                                Latency = TimeSpan.FromMilliseconds(110),
                                CountryCode = opts.DetectCountry ? "NL" : null,
                                DownloadMbps = opts.MeasureSpeed ? 14.2 : null,
                            },
                            "192.0.2.21" => new ProbeResult
                            {
                                ServerTag = s.Tag,
                                Success = true,
                                Latency = TimeSpan.FromMilliseconds(130),
                                CountryCode = opts.DetectCountry ? "FI" : null,
                                DownloadMbps = opts.MeasureSpeed ? 0.4 : null, // отсеется MinDownloadMbps=2.0
                            },
                            _ => new ProbeResult
                            {
                                ServerTag = s.Tag,
                                Success = false,
                                Error = "таймаут",
                            },
                        };
                        list.Add(r);
                        onResult?.Invoke(r);
                    }
                    return Task.FromResult<IReadOnlyList<ProbeResult>>(list);
                },
                checkOverride: (_, _) => Task.FromResult<(bool, string?)>((true, null)));

            var settings = new CollectorSettings
            {
                SubscriptionName = "Тест коллектора",
                Sources =
                [
                    new CollectorSource { Id = "loc", Name = "Локальный", Location = localSourcePath, Enabled = true },
                    new CollectorSource { Id = "net", Name = "Сетевой", Location = "https://lists.example/free.txt", Enabled = true },
                ],
                RequireTlsOrReality = true,
                ExcludeRussia = true,
                DetectCountry = true,
                MeasureSpeed = true,
                MinDownloadMbps = 2.0,
                EnableInVpnPool = true,
                MaxCandidatesPerRun = 30,
                MaxAliveToKeep = 10,
            };

            var engine = new CollectorEngine();
            var stagesSeen = new List<string>();
            var res = await engine.RunAsync(
                settings,
                host,
                http,
                onProgress: p => { if (!stagesSeen.Contains(p.Stage)) stagesSeen.Add(p.Stage); });

            Assert.True(res.Ok, res.Summary);
            Assert.Equal(2, probeStages);
            Assert.NotNull(capturedStage1Options);
            Assert.True(capturedStage1Options!.TcpPrecheck);
            Assert.Equal(262_144, capturedStage1Options.VerifyPayloadBytes);
            Assert.Contains("probe-stage1", stagesSeen);
            Assert.Contains("probe-stage2", stagesSeen);

            // Поиск сам не засоряет вкладку «VPN» — только возвращает проверенные FoundNodes.
            Assert.Equal(5, res.TotalProbed);
            Assert.Equal(0, res.SavedCount);
            Assert.False(host.GetOwnSubscription().Exists);
            Assert.Equal(2, res.FoundNodes.Count);
            Assert.Equal("DE", res.FoundNodes[0].Item.CountryCode);
            Assert.Equal("NL", res.FoundNodes[1].Item.CountryCode);
            Assert.StartsWith("🇩🇪 Германия · VLESS · 140 мс · 28.4 Мбит/с", res.FoundNodes[0].Item.Tag);
            Assert.StartsWith("🇳🇱 Нидерланды · Trojan · 110 мс · 14.2 Мбит/с", res.FoundNodes[1].Item.Tag);

            // SplitCountryAndCleanTitle вынимает код страны и убирает сырые эмодзи-индикаторы для WPF.
            var (deCode, deClean) = CollectorEngine.SplitCountryAndCleanTitle(res.FoundNodes[0].Item.Tag);
            Assert.Equal("DE", deCode);
            Assert.Equal("Германия · VLESS · 140 мс · 28.4 Мбит/с", deClean);
            var (noCode, noClean) = CollectorEngine.SplitCountryAndCleanTitle("🌐 · VLESS · 90 мс");
            Assert.Null(noCode);
            Assert.Equal("VLESS · 90 мс", noClean);

            // Клик «+ В VPN» на первом сервере (DE) — создаёт папку с 1 сервером и включает её в пул.
            var add1 = await CollectorEngine.AddOneToVpnAsync(host, settings, res.FoundNodes[0].Candidate, res.FoundNodes[0].Item.Tag);
            Assert.True(add1.Ok, add1.Message);
            Assert.Equal(1, add1.SavedCount);
            Assert.True(host.GetOwnSubscription().InPool);

            // Клик «+ В VPN» на втором (NL) — дописывает без затирания первого, дубль DE игнорируется.
            var add2 = await CollectorEngine.AddOneToVpnAsync(host, settings, res.FoundNodes[1].Candidate, res.FoundNodes[1].Item.Tag);
            Assert.True(add2.Ok, add2.Message);
            Assert.Equal(2, add2.SavedCount);
            var addDup = await CollectorEngine.AddOneToVpnAsync(host, settings, res.FoundNodes[0].Candidate, res.FoundNodes[0].Item.Tag);
            Assert.True(addDup.Ok);
            Assert.Equal(2, addDup.SavedCount);

            var readBack = LocalSubscriptions.Read(host.GetOwnSubscription().LocalUrl!, subsDir);
            Assert.NotNull(readBack);
            Assert.Equal(2, readBack!.Value.Info.Servers.Count);
            Assert.Equal("pw#1", readBack.Value.Info.Servers[1].Credential);

            // Клик «Убрать» на первом сервере оставляет второй; удаление последнего убирает папку целиком.
            var rem1 = await CollectorEngine.RemoveOneFromVpnAsync(host, settings, res.FoundNodes[0].Item.Identity);
            Assert.True(rem1.Ok);
            Assert.Equal(1, rem1.RemainingCount);
            var rem2 = await CollectorEngine.RemoveOneFromVpnAsync(host, settings, res.FoundNodes[1].Item.Identity);
            Assert.True(rem2.Ok);
            Assert.Equal(0, rem2.RemainingCount);
            Assert.False(host.GetOwnSubscription().Exists);
        }
        finally
        {
            CleanupDir(temp);
        }
    }

    [Fact]
    public void CollectorEngine_SelectBalancedCandidates_distributes_quota_fairly_across_sources()
    {
        var bigSource = Enumerable.Range(1, 50)
            .Select(i => MakeCandidate($"big-{i}", "vless", "reality", $"192.0.2.{i}"))
            .ToList();
        var smallSource = Enumerable.Range(1, 5)
            .Select(i => MakeCandidate($"small-{i}", "trojan", "tls", $"198.51.100.{i}"))
            .ToList();

        var settings = new CollectorSettings { MaxCandidatesPerRun = 10 }.Normalize();
        var (selected, totalUsable) = CollectorEngine.SelectBalancedCandidates(
            [("big", bigSource), ("small", smallSource)],
            settings);

        Assert.Equal(55, totalUsable);
        Assert.Equal(10, selected.Count);
        Assert.Equal(5, selected.Count(c => c.Identity.StartsWith("small-", StringComparison.Ordinal)));
        Assert.Equal(5, selected.Count(c => c.Identity.StartsWith("big-", StringComparison.Ordinal)));
    }

    [Fact]
    public void CollectorEngine_SelectBalancedCandidates_prioritizes_reality_and_skips_plain_shadowsocks()
    {
        var mixed = new List<ModProxyCandidate>();
        // 20 голых SS в шапке файла (как в старых агрегаторах), а VLESS REALITY / Hysteria2 / Trojan — в хвосте.
        for (int i = 0; i < 20; i++)
            mixed.Add(MakeCandidate($"ss-{i}", "shadowsocks", "none", $"192.0.2.{10 + i}"));
        mixed.Add(MakeCandidate("tr-1", "trojan", "tls", "198.51.100.1"));
        mixed.Add(MakeCandidate("vl-r1", "vless", "reality", "198.51.100.2"));
        mixed.Add(MakeCandidate("hy2-1", "hysteria2", "tls", "198.51.100.3"));

        // При SkipPlainShadowsocks = true голый SS отбрасывается целиком.
        var strictSettings = new CollectorSettings { MaxCandidatesPerRun = 10, SkipPlainShadowsocks = true }.Normalize();
        var (strictSelected, strictUsable) = CollectorEngine.SelectBalancedCandidates([("mix", mixed)], strictSettings);
        Assert.Equal(3, strictUsable);
        Assert.Equal(3, strictSelected.Count);
        Assert.DoesNotContain(strictSelected, c => c.Protocol == "shadowsocks");
        Assert.Equal("vl-r1", strictSelected[0].Identity);
        Assert.Equal("hy2-1", strictSelected[1].Identity);
        Assert.Equal("tr-1", strictSelected[2].Identity);

        // Даже при SkipPlainShadowsocks = false приоритет остаётся за REALITY/Hysteria2/Trojan, а не шапкой SS.
        var relaxedSettings = new CollectorSettings { MaxCandidatesPerRun = 10, SkipPlainShadowsocks = false }.Normalize();
        var (relaxedSelected, _) = CollectorEngine.SelectBalancedCandidates([("mix", mixed)], relaxedSettings);
        Assert.Equal("vl-r1", relaxedSelected[0].Identity);
        Assert.Equal("hy2-1", relaxedSelected[1].Identity);
        Assert.Equal("tr-1", relaxedSelected[2].Identity);
        Assert.Equal("shadowsocks", relaxedSelected[3].Protocol);
    }

    [Fact]
    public void CollectorSettings_Load_migrates_legacy_v0_settings_and_preserves_user_sources()
    {
        var temp = CreateTempDir();
        try
        {
            var legacyJson = """
                {
                  "SubscriptionName": "Бесплатные (Коллектор)",
                  "Sources": [
                    { "Id": "epodonios-all", "Name": "Epodonios", "Location": "https://example.invalid/404.txt", "Enabled": true, "BuiltIn": true },
                    { "Id": "barry-far-sub1", "Name": "barry-far Sub1", "Location": "https://example.invalid/Sub1.txt", "Enabled": true, "BuiltIn": true },
                    { "Id": "user-custom1", "Name": "Мой список", "Location": "https://my-list.example/vless.txt", "Enabled": true, "BuiltIn": false }
                  ],
                  "MaxCandidatesPerRun": 60,
                  "Parallelism": 6
                }
                """;
            File.WriteAllText(CollectorSettings.FilePath(temp), legacyJson, new UTF8Encoding(false));

            var loaded = CollectorSettings.Load(temp);
            Assert.Equal(CollectorSettings.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.DoesNotContain(loaded.Sources, s => s.Id == "epodonios-all");
            Assert.Contains(loaded.Sources, s => s.Id == "igareck-black-vless" && s.Enabled);
            Assert.Contains(loaded.Sources, s => s.Id == "user-custom1" && !s.BuiltIn);
            Assert.Equal(350, loaded.MaxCandidatesPerRun);
            Assert.Equal(24, loaded.Parallelism);
            Assert.True(loaded.VerifyRealTraffic);
            Assert.True(loaded.SkipPlainShadowsocks);
        }
        finally
        {
            CleanupDir(temp);
        }
    }

    [Fact]
    public void CollectorModEntry_registers_tab_doctor_automation_and_builds_wpf_view_on_sta()
    {
        var temp = CreateTempDir();
        Exception? staError = null;

        var thread = new Thread(() =>
        {
            try
            {
                var runtime = new ModRuntime(
                    modsDirectory: Path.Combine(temp, "mods"),
                    statePath: Path.Combine(temp, "mods.json"),
                    crashLockPath: Path.Combine(temp, "crash.lock"),
                    stagingRoot: Path.Combine(temp, "staging"),
                    stagedServicesPath: Path.Combine(temp, "staged.json"));

                var modDir = Path.Combine(temp, "mods", "collector");
                Directory.CreateDirectory(modDir);

                var entry = new CollectorModEntry { DisableAutoUpdateLoop = true };
                runtime.LoadInProcessForTest("collector", modDir, entry);

                Assert.Single(runtime.ActiveTabs);
                Assert.Equal("collector", runtime.ActiveTabs[0].TabId);
                Assert.Equal("vpn", runtime.ActiveTabs[0].Placement?.AnchorSection);
                Assert.Single(runtime.ActiveSearchTasks);
                Assert.Equal(3, runtime.ActiveAutomationActions.Count);

                var view = entry.CreateSettingsView();
                Assert.NotNull(view);

                var statusRes = runtime.InvokeAutomationActionAsync(
                    "collector",
                    "status",
                    new Dictionary<string, string?>(),
                    CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(statusRes.Ok);
                Assert.NotNull(statusRes.DataJson);

                entry.Shutdown();
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        CleanupDir(temp);

        Assert.Null(staError);
    }

    [Fact]
    public async Task CollectorEngine_preserves_found_nodes_when_cancelled_mid_probe_and_emits_live_nodes()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "data");
            var subsDir = Path.Combine(temp, "subs");
            var bookPath = Path.Combine(temp, "book.json");

            var httpBody = string.Join('\n',
                $"vless://{Uuid1}@192.0.2.10:443?security=reality&sni=de.example&pbk={ValidPbk}#NodeDE",
                $"trojan://pw#1@192.0.2.20:443?sni=nl.example#NodeNL",
                $"vless://{Uuid2}@192.0.2.30:443?security=tls&sni=slow.example#NodeSlow");
            var http = new HttpClient(new StubHttpHandler(httpBody));

            using var cts = new CancellationTokenSource();
            var host = new ModProxyToolsHost(
                "collector",
                dataDir,
                _ => { },
                () => { },
                subscriptionsDirectory: subsDir,
                bookPath: bookPath,
                probeOverride: async (servers, opts, onResult, ct) =>
                {
                    var list = new List<ProbeResult>();
                    foreach (var s in servers)
                    {
                        if (s.Host == "192.0.2.30")
                        {
                            // Пользователь нажал «Остановить» после нахождения двух живых серверов.
                            cts.Cancel();
                            ct.ThrowIfCancellationRequested();
                        }

                        var r = new ProbeResult
                        {
                            ServerTag = s.Tag,
                            Success = true,
                            Latency = TimeSpan.FromMilliseconds(s.Host == "192.0.2.10" ? 90 : 120),
                            CountryCode = s.Host == "192.0.2.10" ? "DE" : "NL",
                            DownloadMbps = 18.5,
                        };
                        list.Add(r);
                        onResult?.Invoke(r);
                        await Task.Yield();
                    }

                    return list;
                },
                checkOverride: (_, _) => Task.FromResult<(bool, string?)>((true, null)));

            var settings = new CollectorSettings
            {
                Sources = [new CollectorSource { Id = "net", Name = "Сетевой", Location = "https://lists.example/free.txt", Enabled = true }],
                RequireTlsOrReality = true,
                ExcludeRussia = true,
                DetectCountry = true,
                MeasureSpeed = false,
                MaxCandidatesPerRun = 30,
                MaxAliveToKeep = 10,
            };

            var liveCounts = new List<int>();
            var engine = new CollectorEngine();
            var res = await engine.RunAsync(
                settings,
                host,
                http,
                cancellationToken: cts.Token,
                onLiveNodes: nodes => liveCounts.Add(nodes.Count));

            Assert.True(res.Ok, res.Summary);
            Assert.True(res.Cancelled);
            Assert.Equal([1, 2], liveCounts);
            Assert.Equal(2, res.FoundNodes.Count);
            Assert.Equal(2, res.TotalProbed);
            Assert.Contains("остановлен", res.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("DE", res.FoundNodes[0].Item.CountryCode);
            Assert.Equal("NL", res.FoundNodes[1].Item.CountryCode);
        }
        finally
        {
            CleanupDir(temp);
        }
    }

    [Fact]
    public void CollectorModEntry_progress_ticks_preserve_expanded_options_and_wrap_warning()
    {
        var temp = CreateTempDir();
        Exception? staError = null;

        var thread = new Thread(() =>
        {
            try
            {
                var runtime = new ModRuntime(
                    modsDirectory: Path.Combine(temp, "mods"),
                    statePath: Path.Combine(temp, "mods.json"),
                    crashLockPath: Path.Combine(temp, "crash.lock"),
                    stagingRoot: Path.Combine(temp, "staging"),
                    stagedServicesPath: Path.Combine(temp, "staged.json"));

                var modDir = Path.Combine(temp, "mods", "collector");
                Directory.CreateDirectory(modDir);

                var entry = new CollectorModEntry { DisableAutoUpdateLoop = true };
                runtime.LoadInProcessForTest("collector", modDir, entry);

                var scroll = Assert.IsType<ScrollViewer>(entry.BuildViewForTesting());
                var root = Assert.IsType<StackPanel>(scroll.Content);
                root.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                // Оранжевая карточка «Сторонние узлы» должна быть в Grid (а не горизонтальном StackPanel),
                // чтобы текст предупреждения переносился и не обрезался справа.
                var warnCard = root.Children.OfType<Border>().First();
                Assert.IsType<Grid>(warnCard.Child);

                var optsExp = root.Children.OfType<Expander>().Last();
                Assert.False(optsExp.IsExpanded);
                optsExp.IsExpanded = true;

                // Несколько тиков прогресса не должны сворачивать или пересоздавать раскрытый Expander.
                entry.SimulateProgressTickForTesting(new CollectorProgress("probe-stage1", "Проверено 1 из 350, живых 0", 1, 350, 0));
                PumpDispatcher();
                entry.SimulateProgressTickForTesting(new CollectorProgress("probe-stage1", "Проверено 20 из 350, живых 2", 20, 350, 2));
                PumpDispatcher();

                Assert.Same(optsExp, root.Children.OfType<Expander>().Last());
                Assert.True(optsExp.IsExpanded);

                // Повторное открытие вкладки тоже помнит раскрытое состояние секции параметров.
                var scroll2 = Assert.IsType<ScrollViewer>(entry.BuildViewForTesting());
                var root2 = Assert.IsType<StackPanel>(scroll2.Content);
                Assert.True(root2.Children.OfType<Expander>().Last().IsExpanded);

                entry.Shutdown();
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        CleanupDir(temp);

        Assert.Null(staError);
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }),
            null);
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void Catalog_ContainsValidCollectorEntryMatchingArchiveOnDisk()
    {
        var root = FindRepoRoot();
        var catalogPath = Path.Combine(root, "mods", "catalog.json");
        var archivePath = Path.Combine(root, "docs", "mods", "collector-1.0.5.nzmod");

        Assert.True(File.Exists(catalogPath));
        Assert.True(File.Exists(archivePath));

        var mods = ModsCatalog.Parse(File.ReadAllText(catalogPath, Encoding.UTF8));
        var collector = Assert.Single(mods, m => m.Id == "collector");

        Assert.Equal("1.0.5", collector.Version);
        Assert.Equal(ModTrust.Official, collector.Trust);
        Assert.Equal(2, collector.ApiVersion);
        Assert.Equal("1.14.0", collector.MinAppVersion);
        Assert.True(collector.IsCompatibleApi);
        Assert.True(collector.IsCompatibleAppVersion);
        Assert.True(collector.IsCompatible);
        Assert.Equal("\uE774", collector.Icon);
        Assert.Equal(new FileInfo(archivePath).Length, collector.Size);

        var actualSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();
        Assert.Equal(actualSha, collector.Sha256);

        // В архиве строго mod.json и NetZapret.CollectorMod.dll, без NetZapret.ModApi.dll, .pdb и data\.
        using var zip = ZipFile.OpenRead(archivePath);
        Assert.Contains(zip.Entries, e => e.FullName == "mod.json");
        Assert.Contains(zip.Entries, e => e.FullName == "NetZapret.CollectorMod.dll");
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("NetZapret.ModApi.dll", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("data/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ModsView_FormatMinVersionBadge_DistinguishesMetAndTooOldVersions()
    {
        var empty = ModsView.FormatMinVersionBadge(null, "1.14.0");
        Assert.Equal(string.Empty, empty.Label);

        var ok = ModsView.FormatMinVersionBadge("1.14.0", "1.14.0");
        Assert.Equal("От 1.14.0", ok.Label);
        Assert.Equal("Muted", ok.BrushKey);
        Assert.Equal("Border", ok.BorderKey);

        var warn = ModsView.FormatMinVersionBadge("1.14.0", "1.13.1");
        Assert.Equal("Нужен 1.14.0+", warn.Label);
        Assert.Equal("Warn", warn.BrushKey);
        Assert.Equal("Warn", warn.BorderKey);
        Assert.Contains("1.13.1", warn.ToolTip);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Не найден корень репозитория NetZapret.");
    }

    private static ModProxyCandidate MakeCandidate(string id, string protocol, string security, string host) => new()
    {
        RawPayload = $"vless://{Uuid1}@{host}:443?security={security}#T",
        IsUri = true,
        Identity = id,
        Tag = id,
        Protocol = protocol,
        Security = security,
        Transport = "tcp",
        Host = host,
        Port = 443,
        IsUsable = true,
    };

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nz-collector-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class StubHttpHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/plain"),
            });
    }
}
