using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using NetZapret.CollectorMod;
using NetZapret.Gui;
using NetZapret.Gui.Mods;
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
            var host = new ModProxyToolsHost(
                "collector",
                dataDir,
                _ => { },
                () => { },
                subscriptionsDirectory: subsDir,
                bookPath: bookPath,
                probeOverride: (servers, opts, onResult, _) =>
                {
                    Interlocked.Increment(ref probeStages);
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
                EnableInVpnPool = false,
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
            Assert.Contains("probe-stage1", stagesSeen);
            Assert.Contains("probe-stage2", stagesSeen);

            // Из 6 записей: 1 plain отсеян, 1 дубликат отсеян → проверено 5 (DE, RU, NL, FI, Dead).
            Assert.Equal(5, res.TotalProbed);
            // После этапа 1 (RU и Dead ушли) и этапа 2 (FI 0.4 Мбит/с ушёл) остались DE (28.4) и NL (14.2).
            Assert.Equal(2, res.SavedCount);
            Assert.Equal(2, res.AliveItems.Count);
            Assert.Equal("DE", res.AliveItems[0].CountryCode);
            Assert.Equal("NL", res.AliveItems[1].CountryCode);
            Assert.StartsWith("🇩🇪 DE · VLESS · 140 мс · 28.4 Мбит/с", res.AliveItems[0].Tag);
            Assert.StartsWith("🇳🇱 NL · Trojan · 110 мс · 14.2 Мбит/с", res.AliveItems[1].Tag);

            // Локальная подписка реально сохранена, читается SubscriptionParser и по умолчанию выключена в пуле.
            var subInfo = host.GetOwnSubscription();
            Assert.True(subInfo.Exists);
            Assert.False(subInfo.InPool);
            Assert.Equal(2, subInfo.ServerCount);

            var readBack = LocalSubscriptions.Read(subInfo.LocalUrl!, subsDir);
            Assert.NotNull(readBack);
            Assert.Equal(2, readBack!.Value.Info.Servers.Count);
            Assert.Equal("pw#1", readBack.Value.Info.Servers[1].Credential);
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
