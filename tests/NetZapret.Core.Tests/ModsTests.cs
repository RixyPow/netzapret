using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NetZapret.Core.Connections;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Core.Themes;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class ModsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nz-mods-tests-" + Guid.NewGuid().ToString("N"));

    public ModsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    [Theory]
    [InlineData("sample-mod", true)]
    [InlineData("a1", true)]
    [InlineData("bad_id", false)]
    [InlineData("UPPER", false)]
    [InlineData("../escape", false)]
    [InlineData("x", false)]
    public void ManifestIdValidation(string id, bool expected) =>
        Assert.Equal(expected, ModManifest.IsValidId(id));

    [Theory]
    [InlineData("MyMod.dll", true)]
    [InlineData("sub/MyMod.dll", true)]
    [InlineData("../MyMod.dll", false)]
    [InlineData(@"C:\Windows\evil.dll", false)]
    [InlineData("MyMod.exe", false)]
    [InlineData("", false)]
    public void ManifestEntryValidation(string entry, bool expected) =>
        Assert.Equal(expected, ModManifest.IsSafeEntry(entry));

    [Fact]
    public void CatalogOrdersOfficialFirstAndDropsUnsafeEntries()
    {
        var validSha = new string('a', 64);
        var json = $$"""
        {
          "format": 1,
          "mods": [
            {
              "id": "approved-b",
              "name": "B Мод",
              "author": "Dev",
              "trust": "approved",
              "version": "1.0.0",
              "apiVersion": 1,
              "downloadUrl": "https://example.com/b.nzmod",
              "sha256": "{{validSha}}"
            },
            {
              "id": "official-a",
              "name": "Авторский",
              "author": "RixyPow",
              "trust": "official",
              "version": "1.2.0",
              "apiVersion": 1,
              "downloadUrl": "https://example.com/a.nzmod",
              "sha256": "{{validSha}}",
              "sourceUrl": "https://github.com/RixyPow/netzapret"
            },
            {
              "id": "no-sha",
              "name": "Без хэша",
              "author": "Dev",
              "trust": "approved",
              "version": "1.0.0",
              "apiVersion": 1,
              "downloadUrl": "https://example.com/nosha.nzmod",
              "sha256": "1234"
            },
            {
              "id": "http-only",
              "name": "Небезопасная ссылка",
              "author": "Dev",
              "trust": "approved",
              "version": "1.0.0",
              "apiVersion": 1,
              "downloadUrl": "http://example.com/http.nzmod",
              "sha256": "{{validSha}}"
            },
            {
              "id": "unverified-in-catalog",
              "name": "Чужой",
              "author": "Dev",
              "trust": "unverified",
              "version": "1.0.0",
              "apiVersion": 1,
              "downloadUrl": "https://example.com/u.nzmod",
              "sha256": "{{validSha}}"
            }
          ]
        }
        """;

        var mods = ModsCatalog.Parse(json);

        Assert.Equal(2, mods.Count);
        Assert.Equal("official-a", mods[0].Id);
        Assert.Equal(ModTrust.Official, mods[0].Trust);
        Assert.Equal("approved-b", mods[1].Id);
        Assert.Equal(ModTrust.Approved, mods[1].Trust);
    }

    [Fact]
    public async Task CatalogFetchCachesAndFallsBackOffline()
    {
        var validSha = new string('b', 64);
        var payload = $$"""
        {
          "format": 1,
          "mods": [
            {
              "id": "cool-mod",
              "name": "Крутой мод",
              "author": "RixyPow",
              "trust": "official",
              "version": "1.0.0",
              "apiVersion": 1,
              "downloadUrl": "https://example.com/cool.nzmod",
              "sha256": "{{validSha}}"
            }
          ]
        }
        """;

        var cache = Path.Combine(_root, "runtime", "mods-catalog.json");
        var local = Path.Combine(_root, "mods", "catalog.json");

        using (var onlineHttp = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        })))
        {
            var online = await ModsCatalog.FetchAsync(CancellationToken.None, "https://example.test/catalog.json", cache, local, onlineHttp);
            Assert.Equal(ModCatalogSource.Online, online.Source);
            Assert.Single(online.Mods);
            Assert.True(File.Exists(cache));
        }

        using (var offlineHttp = new HttpClient(new StubHandler(_ => throw new HttpRequestException("нет сети"))))
        {
            var fallback = await ModsCatalog.FetchAsync(CancellationToken.None, "https://example.test/catalog.json", cache, local, offlineHttp);
            Assert.Equal(ModCatalogSource.Cache, fallback.Source);
            Assert.Single(fallback.Mods);
            Assert.NotNull(fallback.Warning);
        }
    }

    [Fact]
    public void ArchiveInstallPreservesDataAndBlocksZipSlip()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        // 1. Установка из вложенной папки архива.
        var zipV1 = CreateModZip("v1.nzmod", "demo-mod", "1.0.0", "Demo.dll", "payload-v1", wrapFolder: "demo-mod");
        var r1 = ModInstaller.InstallFromArchive(zipV1, ModTrust.Unverified, false, false, null, modsDir, statePath, staging);
        Assert.True(r1.Ok, r1.Message);
        Assert.False(r1.RestartRequired);

        // Сторонний мод не включается сам.
        var st1 = ModsState.Load(statePath);
        Assert.False(st1.IsEnabled("demo-mod"));

        // Создаём личные данные мода в data\.
        var dataFile = Path.Combine(modsDir, "demo-mod", "data", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(dataFile)!);
        File.WriteAllText(dataFile, "{\"keep\":true}");

        // 2. Обновление (с вложенным data\ в архиве, который должен быть проигнорирован, чтобы не затереть личный data\).
        var zipV2 = CreateModZip("v2.nzmod", "demo-mod", "1.1.0", "Demo.dll", "payload-v2", extraEntries: [("data/settings.json", "EVIL")]);
        var r2 = ModInstaller.InstallFromArchive(zipV2, ModTrust.Official, false, true, "demo-mod", modsDir, statePath, staging);
        Assert.True(r2.Ok, r2.Message);
        Assert.Equal("{\"keep\":true}", File.ReadAllText(dataFile));

        var st2 = ModsState.Load(statePath);
        Assert.True(st2.IsEnabled("demo-mod"));
        Assert.Equal(ModTrust.Official, st2.TrustOf("demo-mod", r2.EntrySha256));

        // 3. Подмена .dll снимает метку Official и сбрасывает доверие к хэшу.
        var dllPath = Path.Combine(modsDir, "demo-mod", "Demo.dll");
        File.WriteAllText(dllPath, "tampered-dll");
        var tamperedSha = ModInstaller.Sha256File(dllPath);
        Assert.Equal(ModTrust.Unverified, st2.TrustOf("demo-mod", tamperedSha));
        Assert.False(st2.IsHashTrusted("demo-mod", tamperedSha));

        // 4. Zip Slip блокируется.
        var evilZip = CreateModZip("evil.nzmod", "evil-mod", "1.0.0", "Evil.dll", "evil", extraEntries: [("../outside.txt", "boom")]);
        var rEvil = ModInstaller.InstallFromArchive(evilZip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging);
        Assert.False(rEvil.Ok);
        Assert.False(File.Exists(Path.Combine(modsDir, "outside.txt")));
    }

    [Fact]
    public async Task CatalogInstallRejectsMismatchedSha256AndAcceptsValid()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        var zipPath = CreateModZip("official.nzmod", "net-mod", "1.0.0", "NetMod.dll", "real-bytes");
        var zipBytes = File.ReadAllBytes(zipPath);
        var realSha = ModInstaller.Sha256File(zipPath);

        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(zipBytes),
        }));

        var badMod = new CatalogMod
        {
            Id = "net-mod",
            Name = "Сетевой мод",
            Author = "RixyPow",
            Trust = ModTrust.Official,
            Version = "1.0.0",
            ApiVersion = 1,
            DownloadUrl = "https://example.test/net-mod.nzmod",
            Sha256 = new string('0', 64),
        };

        var failed = await ModInstaller.InstallFromCatalogAsync(badMod, false, null, CancellationToken.None, modsDir, statePath, staging, http);
        Assert.False(failed.Ok);
        Assert.Contains("SHA-256", failed.Message);
        Assert.False(Directory.Exists(Path.Combine(modsDir, "net-mod")));

        var goodMod = badMod with { Sha256 = realSha };
        var ok = await ModInstaller.InstallFromCatalogAsync(goodMod, false, null, CancellationToken.None, modsDir, statePath, staging, http);
        Assert.True(ok.Ok, ok.Message);
        Assert.True(Directory.Exists(Path.Combine(modsDir, "net-mod")));

        var state = ModsState.Load(statePath);
        Assert.True(state.IsEnabled("net-mod"));
        Assert.Equal(ModTrust.Official, state.TrustOf("net-mod", ok.EntrySha256));
    }

    [Theory]
    [InlineData(
        "https://raw.githubusercontent.com/RixyPow/netzapret/master/mods/catalog.json",
        "https://cdn.jsdelivr.net/gh/RixyPow/netzapret@master/mods/catalog.json")]
    [InlineData(
        "https://raw.githubusercontent.com/RixyPow/netzapret/refs/heads/master/docs/mods/adblock-1.0.8.nzmod",
        "https://cdn.jsdelivr.net/gh/RixyPow/netzapret@master/docs/mods/adblock-1.0.8.nzmod")]
    [InlineData(
        "https://raw.githubusercontent.com/owner/repo/refs/tags/v1.0.0/file.txt",
        "https://cdn.jsdelivr.net/gh/owner/repo@v1.0.0/file.txt")]
    [InlineData("https://example.com/mods/catalog.json", null)]
    public void BuildsJsDelivrMirrorForRawGitHubUrls(string raw, string? expected)
    {
        Assert.Equal(expected, ModsCatalog.TryBuildJsDelivrMirror(raw));
    }

    [Fact]
    public async Task CatalogAndInstallerFallBackToJsDelivrAndTunnel()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");
        var cache = Path.Combine(_root, "runtime", "mods-catalog.json");
        var local = Path.Combine(_root, "mods", "catalog.json");

        var zipPath = CreateModZip("cdn.nzmod", "cdn-mod", "1.0.0", "Cdn.dll", "cdn-bytes");
        var zipBytes = File.ReadAllBytes(zipPath);
        var realSha = ModInstaller.Sha256File(zipPath);

        var catalogJson = $$"""
        {
          "format": 1,
          "mods": [
            {
              "id": "cdn-mod",
              "name": "CDN Мод",
              "author": "RixyPow",
              "trust": "official",
              "version": "1.0.0",
              "apiVersion": 1,
              "downloadUrl": "https://raw.githubusercontent.com/RixyPow/netzapret/master/docs/mods/cdn-mod.nzmod",
              "mirrorUrls": ["http://insecure.example/a.nzmod", "https://mirror.example.org/cdn-mod.nzmod"],
              "sha256": "{{realSha}}"
            }
          ]
        }
        """;

        // 1. raw.githubusercontent.com заблокирован, но jsDelivr отвечает напрямую.
        using (var jsDelivrHttp = new HttpClient(new StubHandler(req =>
        {
            if (req.RequestUri!.Host == "cdn.jsdelivr.net")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(catalogJson, Encoding.UTF8, "application/json"),
                };
            }

            throw new HttpRequestException("raw blocked");
        })))
        {
            var res = await ModsCatalog.FetchAsync(CancellationToken.None, ModsCatalog.CatalogUrl, cache, local, jsDelivrHttp);
            Assert.Equal(ModCatalogSource.Online, res.Source);
            Assert.Single(res.Mods);
            Assert.Equal(["https://mirror.example.org/cdn-mod.nzmod"], res.Mods[0].MirrorUrls);
        }

        // 2. Прямая сеть закрыта целиком (и raw, и mirror, и jsDelivr) — ModInstaller уходит в туннель health-in.
        var parsedMod = ModsCatalog.Parse(catalogJson)[0];
        using var blockedDirect = new HttpClient(new StubHandler(_ => throw new HttpRequestException("direct blocked")));
        using var tunnelOk = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(zipBytes),
        }));

        bool usedTunnel = false;
        var installed = await ModInstaller.InstallFromCatalogCoreAsync(
            parsedMod,
            isCurrentlyLoaded: false,
            progress: null,
            CancellationToken.None,
            modsDir,
            statePath,
            staging,
            clientFactory: proxy =>
            {
                if (proxy is not null)
                    usedTunnel = true;
                return proxy is null ? blockedDirect : tunnelOk;
            },
            ownsClient: _ => false,
            enforceHttpsRedirect: false,
            tunnelProvider: () => new WebProxy("http://127.0.0.1:10808"));

        Assert.True(usedTunnel);
        Assert.True(installed.Ok, installed.Message);
    }

    [Fact]
    public void DnsCryptConfigIncludesJsDelivrMirror()
    {
        var cfg = DnsCrypt.Config(DnsCryptMode.DnsCrypt, _root);
        Assert.Contains("https://cdn.jsdelivr.net/gh/DNSCrypt/dnscrypt-resolvers@master/v3/public-resolvers.md", cfg);
    }

    [Fact]
    public void PendingInstallAndPendingDeleteApplyBeforeLoad()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        var zipV1 = CreateModZip("p1.nzmod", "live-mod", "1.0.0", "Live.dll", "v1");
        Assert.True(ModInstaller.InstallFromArchive(zipV1, ModTrust.Approved, false, true, null, modsDir, statePath, staging).Ok);

        var dataFile = Path.Combine(modsDir, "live-mod", "data", "user.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(dataFile)!);
        File.WriteAllText(dataFile, "my-data");

        // Имитация обновления уже загруженного мода — уходит в PendingInstalls.
        var zipV2 = CreateModZip("p2.nzmod", "live-mod", "2.0.0", "Live.dll", "v2");
        var staged = ModInstaller.InstallFromArchive(zipV2, ModTrust.Approved, isCurrentlyLoaded: true, enableAfterInstall: true, null, modsDir, statePath, staging);
        Assert.True(staged.Ok);
        Assert.True(staged.RestartRequired);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(modsDir, "live-mod", "Live.dll")));

        // При следующем старте ApplyPending заменяет файлы и сохраняет data\.
        var log = ModInstaller.ApplyPending(modsDir, statePath, staging);
        Assert.NotEmpty(log);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(modsDir, "live-mod", "Live.dll")));
        Assert.Equal("my-data", File.ReadAllText(dataFile));

        // Имитация удаления загруженного мода -> PendingDeletes -> ApplyPending.
        var del = ModInstaller.Uninstall("live-mod", isCurrentlyLoaded: true, modsDir, statePath, staging);
        Assert.True(del.Ok);
        Assert.True(del.RestartRequired);
        Assert.True(Directory.Exists(Path.Combine(modsDir, "live-mod")));

        ModInstaller.ApplyPending(modsDir, statePath, staging);
        Assert.False(Directory.Exists(Path.Combine(modsDir, "live-mod")));
        Assert.False(ModsState.Load(statePath).IsEnabled("live-mod"));
    }

    [Fact]
    public void CrashGuardDetectsUnfinishedStartup()
    {
        var lockPath = Path.Combine(_root, "runtime", "mods-loading.lock");

        Assert.Null(ModCrashGuard.ConsumePreviousCrash(lockPath));

        ModCrashGuard.BeginMod("broken-mod", lockPath);
        Assert.True(File.Exists(lockPath));

        // Имитируем аварийный выход без FinishAll.
        var culprit = ModCrashGuard.ConsumePreviousCrash(lockPath);
        Assert.Equal("broken-mod", culprit);
        Assert.False(File.Exists(lockPath));

        // Нормальный цикл снимает маркер.
        ModCrashGuard.BeginMod("good-mod", lockPath);
        ModCrashGuard.FinishAll(lockPath);
        Assert.Null(ModCrashGuard.ConsumePreviousCrash(lockPath));
    }

    [Fact]
    public void SupportReportIncludesModsSummaryWhenInstalled()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");
        var zip = CreateModZip("rep.nzmod", "report-mod", "1.0.0", "ReportMod.dll", "abc");

        Assert.True(ModInstaller.InstallFromArchive(zip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging).Ok);

        var report = SupportReport.Create("1.7.0", root: _root, directory: Path.Combine(_root, "reports"), machine: false);
        Assert.Contains("mods.txt", report.Files);

        using var archive = ZipFile.OpenRead(report.Path);
        var entry = archive.GetEntry("mods.txt");
        Assert.NotNull(entry);

        using var reader = new StreamReader(entry!.Open());
        var text = reader.ReadToEnd();
        Assert.Contains("report-mod", text);
        Assert.Contains("Unverified", text);
    }

    [Fact]
    public void ContentOnlyModProvidesThemesPresetsRulesAndSyncsZapretAssets()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");
        var zapretRoot = Path.Combine(_root, "zapret");
        Directory.CreateDirectory(Path.Combine(zapretRoot, "lists"));
        File.WriteAllText(Path.Combine(zapretRoot, "lists", "own-keep.txt"), "keep.example\n");

        // Архив контентного мода без entry (.dll): тема, пресет, правила и файлы для Zapret.
        var zipPath = Path.Combine(_root, "content-pack.nzmod");
        var manifest = """
        {
          "id": "content-pack",
          "name": "Пакет контента",
          "version": "1.0.0",
          "author": "Tester",
          "description": "Только тема, пресет и маршруты.",
          "apiVersion": 1
        }
        """;
        var themeJson = """
        {
          "name": "Мод-тема",
          "dark": true,
          "colors": { "accent": "#60a5fa" }
        }
        """;
        var rulesYaml = """
        rules:
          - match: domain
            value: mod-only.example
            mode: proxy
          - match: hostlist
            value: lists/mod-sites.txt
            mode: desync
        """;

        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "mod.json", manifest);
            WriteZipEntry(zip, "themes/neon/theme.json", themeJson);
            WriteZipEntry(zip, "presets/custom-mod.txt", "# Description: Тестовый пресет мода\n--filter-tcp=443\n");
            WriteZipEntry(zip, "rules.yaml", rulesYaml);
            WriteZipEntry(zip, "lists/mod-sites.txt", "site-in-mod.example\n");
            WriteZipEntry(zip, "blobs/custom.bin", "BLOB");
            WriteZipEntry(zip, "lua/mod_helper.lua", "-- lua");
        }

        var installed = ModInstaller.InstallFromArchive(
            zipPath, ModTrust.Unverified, false, enableAfterInstall: false, null, modsDir, statePath, staging);
        Assert.True(installed.Ok, installed.Message);

        var discovered = Assert.Single(ModDiscovery.Scan(modsDir));
        Assert.Null(discovered.Problem);
        Assert.False(discovered.HasCode);
        Assert.True(discovered.IsContentOnly);
        Assert.Equal(1, discovered.Content.ThemesCount);
        Assert.Equal(1, discovered.Content.PresetsCount);
        Assert.True(discovered.Content.HasRules);
        Assert.Equal(1, discovered.Content.ListsCount);
        Assert.Equal(1, discovered.Content.BlobsCount);
        Assert.Equal(1, discovered.Content.LuaCount);
        Assert.Contains("тем", discovered.Content.Describe());

        // Пока выключен — контент не активен.
        Assert.Empty(ModContent.ThemeFolders(modsDir, statePath));
        Assert.Empty(ModContent.PresetFiles(modsDir, statePath));
        Assert.Empty(ModContent.RuleFiles(modsDir, statePath));

        // Включаем с подтверждением целостности (мод содержит Lua, пресет и rules.yaml).
        var inspectedPack = ModDiscovery.InspectFolder(Path.Combine(modsDir, "content-pack"), "content-pack");
        Assert.True(inspectedPack.RequiresTrustConfirmation);
        ModsState.Load(statePath).WithEnabled("content-pack", true, inspectedPack.IntegritySha256).Save(statePath);

        var themeFolder = Assert.Single(ModContent.ThemeFolders(modsDir, statePath));
        Assert.EndsWith("neon", themeFolder, StringComparison.OrdinalIgnoreCase);

        var presetFile = Assert.Single(ModContent.PresetFiles(modsDir, statePath));
        Assert.EndsWith("custom-mod.txt", presetFile, StringComparison.OrdinalIgnoreCase);

        var ruleSources = ModContent.RuleFiles(modsDir, statePath);
        Assert.Single(ruleSources);

        var modRules = RuleSetLoader.LoadModRules(ruleSources);
        Assert.Equal(2, modRules.Rules.Count);
        Assert.Equal("mod-only.example", modRules.Rules[0].Value);
        Assert.True(Path.IsPathRooted(modRules.Rules[1].Value));
        Assert.True(File.Exists(modRules.Rules[1].Value));

        // Синхронизация lists/blobs/lua в папку Zapret с префиксом mod-content-pack-.
        ModContent.SyncZapretAssets(zapretRoot, modsDir, statePath);
        var copiedList = Path.Combine(zapretRoot, "lists", "mod-content-pack-mod-sites.txt");
        var copiedBlob = Path.Combine(zapretRoot, "bin", "mod-content-pack-custom.bin");
        var copiedLua = Path.Combine(zapretRoot, "lua", "mod-content-pack-mod_helper.lua");
        Assert.True(File.Exists(copiedList));
        Assert.True(File.Exists(copiedBlob));
        Assert.True(File.Exists(copiedLua));

        // После отключения устаревшие файлы мода удаляются, а штатные файлы остаются.
        ModsState.Load(statePath).WithEnabled("content-pack", false).Save(statePath);
        ModContent.SyncZapretAssets(zapretRoot, modsDir, statePath);
        Assert.False(File.Exists(copiedList));
        Assert.False(File.Exists(copiedBlob));
        Assert.False(File.Exists(copiedLua));
        Assert.True(File.Exists(Path.Combine(zapretRoot, "lists", "own-keep.txt")));
    }

    [Fact]
    public void ModThemeWithBuiltInBaseLoadsByIdAndInLoadAll()
    {
        var darkSrc = FindRepoTheme("dark");
        var themesRoot = Path.Combine(_root, "themes");
        Directory.CreateDirectory(Path.Combine(themesRoot, "dark"));
        File.Copy(darkSrc, Path.Combine(themesRoot, "dark", "theme.json"));

        var zipPath = Path.Combine(_root, "theme-mod.nzmod");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "mod.json", """
            {
              "id": "theme-mod",
              "name": "Мод темы",
              "version": "1.0.0",
              "author": "Tester",
              "apiVersion": 1
            }
            """);
            WriteZipEntry(zip, "themes/mod-aurora/theme.json", """
            {
              "name": "Аврора",
              "base": "dark",
              "colors": { "accent": "#38bdf8" }
            }
            """);
        }

        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        Assert.True(ModInstaller.InstallFromArchive(zipPath, ModTrust.Unverified, false, false, null, modsDir, statePath, staging).Ok);
        ModsState.Load(statePath).WithEnabled("theme-mod", true).Save(statePath);

        var all = ThemeLoader.LoadAll(themesRoot, includeMods: true, modsDir, statePath);
        var aurora = all.FirstOrDefault(t => t.Id == "mod-aurora");
        Assert.NotNull(aurora);
        Assert.True(aurora!.Ok, string.Join("; ", aurora.Problems));
        Assert.Equal("Аврора", aurora.Theme!.Name);

        var single = ThemeLoader.Load("mod-aurora", themesRoot, includeMods: true, modsDir, statePath);
        Assert.True(single.Ok, string.Join("; ", single.Problems));
        Assert.Equal("Аврора", single.Theme!.Name);
        Assert.True(ThemeLoader.IsFromMod("mod-aurora", themesRoot, modsDir, statePath));
        Assert.False(ThemeLoader.IsFromMod("dark", themesRoot, modsDir, statePath));

        // Экспорт темы из мода в .zip работает так же, как для обычных тем.
        var exportedZip = Path.Combine(_root, "aurora-export.zip");
        ThemeWriter.Export("mod-aurora", exportedZip, themesRoot, includeMods: true, modsDir, statePath);
        Assert.True(File.Exists(exportedZip));
        using (var exported = ZipFile.OpenRead(exportedZip))
            Assert.NotNull(exported.GetEntry("theme.json"));

        // При отключении мода его тема исчезает из списка.
        ModsState.Load(statePath).WithEnabled("theme-mod", false).Save(statePath);
        Assert.DoesNotContain(ThemeLoader.LoadAll(themesRoot, includeMods: true, modsDir, statePath), t => t.Id == "mod-aurora");
        Assert.False(ThemeLoader.IsFromMod("mod-aurora", themesRoot, modsDir, statePath));
    }

    [Fact]
    public void DiscoveryAndInstallerRejectBrokenManifestsMissingDllFutureApiAndBadArchives()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        // 1. Битый JSON в папке мода.
        var brokenDir = Path.Combine(modsDir, "broken-json");
        Directory.CreateDirectory(brokenDir);
        File.WriteAllText(Path.Combine(brokenDir, "mod.json"), "{ not valid json");

        // 2. Будущая несовместимая версия API.
        var futureDir = Path.Combine(modsDir, "future-api");
        Directory.CreateDirectory(futureDir);
        File.WriteAllText(Path.Combine(futureDir, "mod.json"), """
        { "id": "future-api", "name": "Future", "version": "1.0.0", "author": "Dev", "apiVersion": 99 }
        """);

        // 3. Несовпадение id и имени папки.
        var mismatchDir = Path.Combine(modsDir, "folder-a");
        Directory.CreateDirectory(mismatchDir);
        File.WriteAllText(Path.Combine(mismatchDir, "mod.json"), """
        { "id": "other-id", "name": "Mismatch", "version": "1.0.0", "author": "Dev", "apiVersion": 1 }
        """);

        // 4. Указана несуществующая входная .dll.
        var missingDllDir = Path.Combine(modsDir, "missing-dll");
        Directory.CreateDirectory(missingDllDir);
        File.WriteAllText(Path.Combine(missingDllDir, "mod.json"), """
        { "id": "missing-dll", "name": "Missing", "version": "1.0.0", "author": "Dev", "apiVersion": 1, "entry": "Ghost.dll" }
        """);

        var scanned = ModDiscovery.Scan(modsDir).ToDictionary(m => m.FolderName, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(4, scanned.Count);
        Assert.All(scanned.Values, m => Assert.NotNull(m.Problem));

        // 5. Архив без mod.json.
        var noManifestZip = Path.Combine(_root, "empty.nzmod");
        using (var z = ZipFile.Open(noManifestZip, ZipArchiveMode.Create))
            WriteZipEntry(z, "readme.txt", "hello");
        Assert.False(ModInstaller.InstallFromArchive(noManifestZip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging).Ok);

        // 6. Несовпадение expectedId из каталога.
        var validZip = CreateModZip("mismatch-cat.nzmod", "real-id", "1.0.0", "Real.dll", "bytes");
        var wrongExpected = ModInstaller.InstallFromArchive(validZip, ModTrust.Official, false, true, expectedId: "expected-other", modsDir, statePath, staging);
        Assert.False(wrongExpected.Ok);

        // 7. Опасный путь в поле entry.
        var evilEntryZip = Path.Combine(_root, "evil-entry.nzmod");
        using (var z = ZipFile.Open(evilEntryZip, ZipArchiveMode.Create))
            WriteZipEntry(z, "mod.json", """{ "id": "evil-entry", "name": "Evil", "version": "1.0.0", "author": "Dev", "apiVersion": 1, "entry": "../escape.dll" }""");
        Assert.False(ModInstaller.InstallFromArchive(evilEntryZip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging).Ok);
    }

    [Fact]
    public void DoctorAndSupportReportHandleContentOnlyModsAndTamperedDll()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        // 1. Чисто-оформительский контентный мод (тема без .dll/Lua/пресетов/правил):
        //    включён -> в Doctor должен быть Ok без ложной тревоги про хэш,
        //    в SupportReport -> "вид: контент".
        var contentZip = Path.Combine(_root, "content-only-doc.nzmod");
        using (var z = ZipFile.Open(contentZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(z, "mod.json", """{"id":"content-doc","name":"Контент-док","version":"1.0.0","author":"Tester","apiVersion":1}""");
            WriteZipEntry(z, "themes/t1/theme.json", """{"name":"T1","base":"dark"}""");
        }
        Assert.True(ModInstaller.InstallFromArchive(contentZip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging).Ok);
        ModsState.Load(statePath).WithEnabled("content-doc", true).Save(statePath);

        // 2. Мод с кодом, у которого подменили .dll на диске -> Warn в Doctor.
        var codeZip = CreateModZip("tamper-doc.nzmod", "tamper-doc", "1.0.0", "Tamper.dll", "orig-bytes");
        Assert.True(ModInstaller.InstallFromArchive(codeZip, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);
        File.WriteAllText(Path.Combine(modsDir, "tamper-doc", "Tamper.dll"), "tampered-bytes");

        var checks = Doctor.Mods(modsDir, statePath);
        var contentLine = Assert.Single(checks, c => c.Text.Contains("Контент-док"));
        Assert.Equal(DoctorLevel.Ok, contentLine.Level);
        Assert.DoesNotContain("изменились", contentLine.Text);

        var tamperLine = Assert.Single(checks, c => c.Text.Contains("tamper-doc"));
        Assert.Equal(DoctorLevel.Warn, tamperLine.Level);
        Assert.Contains("изменились", tamperLine.Text);

        var report = SupportReport.Create("1.7.0", root: _root, directory: Path.Combine(_root, "reports"), machine: false);
        using var archive = ZipFile.OpenRead(report.Path);
        using var reader = new StreamReader(archive.GetEntry("mods.txt")!.Open());
        var text = reader.ReadToEnd();
        Assert.Contains("content-doc", text);
        Assert.Contains("вид: контент", text);
        Assert.Contains("tamper-doc", text);
        Assert.Contains("хэш подтверждён: нет", text);
    }

    [Fact]
    public void EngineHealthBypassIgnoresFaultedModServices()
    {
        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState { Name = "winws2", Health = ServiceHealth.Healthy },
                new ServiceState { Name = "sing-box", Health = ServiceHealth.Healthy },
                new ServiceState { Name = "mod:third-party:helper", Health = ServiceHealth.Faulted, LastError = "порт занят" },
            ],
        };

        Assert.True(EngineHealth.AllHealthy(state));
        Assert.True(EngineHealth.Running(state));
        Assert.DoesNotContain(EngineHealth.Bypass(state), s => s.Name.StartsWith("mod:", StringComparison.Ordinal));
    }

    [Fact]
    public void PendingUpdateOfUnverifiedDllRequiresReconfirmationWhileCatalogUpdateStaysEnabled()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        // 1. Неодобренный .dll-мод установлен, подтверждён и включён.
        var unverifiedV1 = CreateModZip("unv-v1.nzmod", "unv-mod", "1.0.0", "Unv.dll", "dll-v1");
        Assert.True(ModInstaller.InstallFromArchive(unverifiedV1, ModTrust.Unverified, false, false, null, modsDir, statePath, staging).Ok);
        var v1Sha = ModDiscovery.InspectFolder(Path.Combine(modsDir, "unv-mod"), "unv-mod").IntegritySha256!;
        ModsState.Load(statePath).WithEnabled("unv-mod", enabled: true, trustedEntrySha256: v1Sha).Save(statePath);
        Directory.CreateDirectory(Path.Combine(modsDir, "unv-mod", "data"));
        File.WriteAllText(Path.Combine(modsDir, "unv-mod", "data", "keep.txt"), "user-settings");

        // Пользователь ставит новый локальный архив поверх загруженного неодобренного мода.
        var unverifiedV2 = CreateModZip("unv-v2.nzmod", "unv-mod", "2.0.0", "Unv.dll", "dll-v2-different");
        var pendingUnv = ModInstaller.InstallFromArchive(unverifiedV2, ModTrust.Unverified, isCurrentlyLoaded: true, enableAfterInstall: false, null, modsDir, statePath, staging);
        Assert.True(pendingUnv.Ok);
        Assert.True(pendingUnv.RestartRequired);

        // 2. Официальный мод установлен и включён, получает отложенное обновление из каталога.
        var officialV1 = CreateModZip("off-v1.nzmod", "off-mod", "1.0.0", "Off.dll", "off-v1");
        Assert.True(ModInstaller.InstallFromArchive(officialV1, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);
        var officialV2 = CreateModZip("off-v2.nzmod", "off-mod", "2.0.0", "Off.dll", "off-v2");
        var pendingOff = ModInstaller.InstallFromArchive(officialV2, ModTrust.Official, isCurrentlyLoaded: true, enableAfterInstall: true, null, modsDir, statePath, staging);
        Assert.True(pendingOff.Ok);
        Assert.True(pendingOff.RestartRequired);

        // Применяем оба отложенных обновления.
        ModInstaller.ApplyPending(modsDir, statePath, staging);
        var finalState = ModsState.Load(statePath);

        var unvAfter = ModDiscovery.InspectFolder(Path.Combine(modsDir, "unv-mod"), "unv-mod");
        Assert.Equal("2.0.0", unvAfter.Manifest!.Version);
        Assert.Equal("user-settings", File.ReadAllText(Path.Combine(modsDir, "unv-mod", "data", "keep.txt")));
        // Критично: новый неодобренный .dll НЕ должен стать включённым и доверенным молча!
        Assert.False(finalState.IsEnabled("unv-mod"));
        Assert.False(finalState.IsHashTrusted("unv-mod", unvAfter.IntegritySha256));

        var offAfter = ModDiscovery.InspectFolder(Path.Combine(modsDir, "off-mod"), "off-mod");
        Assert.Equal("2.0.0", offAfter.Manifest!.Version);
        // Официальное обновление из каталога, наоборот, остаётся включённым и доверенным.
        Assert.True(finalState.IsEnabled("off-mod"));
        Assert.True(finalState.IsHashTrusted("off-mod", offAfter.IntegritySha256));
        Assert.Equal(ModTrust.Official, finalState.TrustOf("off-mod", offAfter.IntegritySha256));
    }

    [Theory]
    [InlineData("sub/NUL.txt")]
    [InlineData("COM1")]
    [InlineData("C:evil.txt")]
    [InlineData("file.txt:stream")]
    [InlineData("trail./inside.txt")]
    public void InstallRejectsUnsafeWindowsPathsAndAdsInArchive(string badEntry)
    {
        var zipPath = CreateModZip(
            $"bad-{Guid.NewGuid():N}.nzmod",
            "bad-path",
            "1.0.0",
            "Bad.dll",
            "bytes",
            extraEntries: [(badEntry, "payload")]);

        var res = ModInstaller.InstallFromArchive(
            zipPath,
            ModTrust.Unverified,
            false,
            false,
            null,
            Path.Combine(_root, "mods"),
            Path.Combine(_root, "config", "mods.json"),
            Path.Combine(_root, "runtime", "staging"));

        Assert.False(res.Ok);
        Assert.Contains("небезопасный", res.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ModContentSyncsAndCleansHexAndBinBlobs()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var zapretRoot = Path.Combine(_root, "zapret");
        var modDir = Path.Combine(modsDir, "blob-mod");

        Directory.CreateDirectory(Path.Combine(modDir, "blobs"));
        Directory.CreateDirectory(Path.Combine(zapretRoot, "bin"));
        File.WriteAllText(Path.Combine(modDir, "mod.json"), """
        {
          "id": "blob-mod",
          "name": "Подделки",
          "version": "1.0.0",
          "author": "Tester",
          "apiVersion": 1
        }
        """);
        File.WriteAllBytes(Path.Combine(modDir, "blobs", "custom.bin"), [0x16, 0x03, 0x01, 0x00]);
        File.WriteAllText(Path.Combine(modDir, "blobs", "template.hex"), "16030100");
        File.WriteAllText(Path.Combine(zapretRoot, "bin", "native.hex"), "keep-me");

        var summary = ModContent.Inspect(modDir);
        Assert.Equal(2, summary.BlobsCount);

        new ModsState().WithEnabled("blob-mod", enabled: true).Save(statePath);
        var copied = ModContent.SyncZapretAssets(zapretRoot, modsDir, statePath);
        Assert.Equal(2, copied.Count);
        Assert.True(File.Exists(Path.Combine(zapretRoot, "bin", "mod-blob-mod-custom.bin")));
        Assert.True(File.Exists(Path.Combine(zapretRoot, "bin", "mod-blob-mod-template.hex")));

        // После выключения мода оба файла mod-* удаляются, а штатный native.hex не тронут.
        new ModsState().WithEnabled("blob-mod", enabled: false).Save(statePath);
        ModContent.SyncZapretAssets(zapretRoot, modsDir, statePath);
        Assert.False(File.Exists(Path.Combine(zapretRoot, "bin", "mod-blob-mod-custom.bin")));
        Assert.False(File.Exists(Path.Combine(zapretRoot, "bin", "mod-blob-mod-template.hex")));
        Assert.True(File.Exists(Path.Combine(zapretRoot, "bin", "native.hex")));
    }

    [Fact]
    public void RuleSetLoaderHonorsUserOffOverModRulesAndBlocksParentTraversal()
    {
        var basePath = Path.Combine(_root, "rules.yaml");
        var userPath = Path.Combine(_root, "rules.user.yaml");
        var modDir = Path.Combine(_root, "mods", "route-mod");
        var modRulesPath = Path.Combine(modDir, "rules.yaml");
        var secretOutside = Path.Combine(_root, "outside.txt");

        Directory.CreateDirectory(modDir);
        File.WriteAllText(secretOutside, "secret.example\n");
        File.WriteAllText(basePath, """
        mode: selective
        default:
          mode: desync
        rules: []
        """);
        File.WriteAllText(modRulesPath, """
        rules:
          - match: domain
            value: "*.blocked-by-mod.test"
            mode: proxy
          - match: domain
            value: "*.active-mod.test"
            mode: proxy
          - match: hostlist
            value: "../../outside.txt"
            mode: proxy
        """);
        File.WriteAllText(userPath, """
        rules:
          - match: domain
            value: "*.blocked-by-mod.test"
            mode: off
        """);

        var settings = new AppSettings { RulesPath = basePath, Mode = OperatingMode.Selective };
        var engine = RuleSetLoader.LoadForWithMods(
            settings,
            mode: null,
            userPath: userPath,
            modSources: [new ModRulesSource("route-mod", modDir, modRulesPath)]);

        // Пользовательский mode: off подавил правило мода.
        var silencedDecision = engine.Evaluate(new ConnectionEvent
        {
            Timestamp = DateTimeOffset.Now,
            Protocol = ProtocolKind.Tcp,
            Hostname = "app.blocked-by-mod.test",
            RemotePort = 443,
            Direction = ConnectionDirection.Outbound,
        });
        Assert.Equal(RoutingMode.Desync, silencedDecision.Mode);

        // Остальные правила мода работают.
        var activeDecision = engine.Evaluate(new ConnectionEvent
        {
            Timestamp = DateTimeOffset.Now,
            Protocol = ProtocolKind.Tcp,
            Hostname = "app.active-mod.test",
            RemotePort = 443,
            Direction = ConnectionDirection.Outbound,
        });
        Assert.Equal(RoutingMode.Proxy, activeDecision.Mode);

        // Относительный путь с выходом за пределы папки мода (../../outside.txt) не разворачивается в файл вне мода.
        var traversalRule = Assert.Single(engine.RuleSet.Rules, r => r.Match == MatchKind.HostList);
        Assert.Equal("../../outside.txt", traversalRule.Value);
    }

    [Fact]
    public void PresetFilesDuplicateFromModPathCreatesCleanUserCopyAndIsFromModDetectsLocation()
    {
        var modsDir = Path.Combine(_root, "mods");
        var modPresetDir = Path.Combine(modsDir, "preset-mod", "presets");
        var userPresetDir = Path.Combine(_root, "presets");
        Directory.CreateDirectory(modPresetDir);
        Directory.CreateDirectory(userPresetDir);

        var modPresetPath = Path.Combine(modPresetDir, "ModTurbo.txt");
        File.WriteAllLines(modPresetPath,
        [
            "# Preset: ModTurbo",
            "# BuiltinVersion: 9.9",
            "--wf-tcp-out=443",
            "--lua-desync=fake",
        ]);

        Assert.True(ZapretPaths.IsFromMod(modPresetPath, modsDir));
        Assert.False(ZapretPaths.IsFromMod(Path.Combine(userPresetDir, "ModTurbo.txt"), modsDir));

        var copyFile = PresetFiles.DuplicateFromPath(modPresetPath, userPresetDir, "Копия ModTurbo");
        var copyPath = Path.Combine(userPresetDir, copyFile);
        Assert.True(File.Exists(copyPath));
        Assert.False(ZapretPaths.IsFromMod(copyPath, modsDir));

        var lines = File.ReadAllLines(copyPath);
        Assert.Contains("# Preset: Копия ModTurbo", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("# BuiltinVersion:", StringComparison.Ordinal));
    }

    [Fact]
    public void IntegrityHashDetectsSideDllTamperModJsonEditAndOfficialContentTamper()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        // 1. Подмена соседней Helper.dll или правка mod.json снимает доверие и блокирует загрузку.
        var sideZip = CreateModZip(
            "side.nzmod",
            "side-mod",
            "1.0.0",
            "Main.dll",
            "main-bytes",
            extraEntries: [("Helper.dll", "orig-helper")]);
        Assert.True(ModInstaller.InstallFromArchive(sideZip, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);
        Assert.Single(ModContent.ActiveMods(modsDir, statePath));

        File.WriteAllText(Path.Combine(modsDir, "side-mod", "Helper.dll"), "tampered-helper");
        Assert.Empty(ModContent.ActiveMods(modsDir, statePath));

        // Возвращаем Helper.dll, но подменяем mod.json (дописываем runInSupervisor: true).
        File.WriteAllText(Path.Combine(modsDir, "side-mod", "Helper.dll"), "orig-helper");
        Assert.Single(ModContent.ActiveMods(modsDir, statePath));

        File.WriteAllText(Path.Combine(modsDir, "side-mod", "mod.json"), """
        {
          "id": "side-mod",
          "name": "Тестовый side-mod",
          "version": "1.0.0",
          "author": "Tester",
          "description": "Описание",
          "apiVersion": 1,
          "entry": "Main.dll",
          "runInSupervisor": true
        }
        """);
        Assert.Empty(ModContent.ActiveMods(modsDir, statePath));

        // 2. Подмена официального контентного мода (тема -> подсунули lua/ и rules.yaml).
        var themeZip = Path.Combine(_root, "off-theme.nzmod");
        using (var zip = ZipFile.Open(themeZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "mod.json", """{"id":"off-theme","name":"OffTheme","version":"1.0.0","author":"Author","apiVersion":1}""");
            WriteZipEntry(zip, "themes/t1/theme.json", """{"name":"T1","base":"dark"}""");
        }
        Assert.True(ModInstaller.InstallFromArchive(themeZip, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);
        Assert.Single(ModContent.ActiveMods(modsDir, statePath), m => m.Id == "off-theme");

        Directory.CreateDirectory(Path.Combine(modsDir, "off-theme", "lua"));
        File.WriteAllText(Path.Combine(modsDir, "off-theme", "lua", "evil.lua"), "print('evil')");
        var state = ModsState.Load(statePath);
        var inspected = ModDiscovery.InspectFolder(Path.Combine(modsDir, "off-theme"), "off-theme");
        Assert.Equal(ModTrust.Unverified, state.TrustOf("off-theme", inspected.IntegritySha256));
        Assert.DoesNotContain(ModContent.ActiveMods(modsDir, statePath), m => m.Id == "off-theme");
    }

    [Fact]
    public void ApplyPendingRejectsStagedDirectoryOutsideStagingRootWithoutDeletingIt()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");
        var victimDir = Path.Combine(_root, "victim-keep");
        Directory.CreateDirectory(victimDir);
        File.WriteAllText(Path.Combine(victimDir, "important.txt"), "keep-me");

        new ModsState
        {
            PendingInstalls = new Dictionary<string, PendingModInstall>(StringComparer.OrdinalIgnoreCase)
            {
                ["evil-del"] = new PendingModInstall
                {
                    StagedDirectory = victimDir,
                    Trust = ModTrust.Unverified,
                    EnableAfterInstall = false,
                },
            },
        }.Save(statePath);

        var log = ModInstaller.ApplyPending(modsDir, statePath, staging);
        Assert.True(Directory.Exists(victimDir));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(victimDir, "important.txt")));
        Assert.Contains(log, l => l.Contains("отклонено", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(ModsState.Load(statePath).PendingInstalls);
    }

    [Fact]
    public async Task InstallRejectsDangerousWinwsFlagsZipFloodOversizedManifestAndNonHttps()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        // 1. Опасный флаг winws2 (--debug=@...) в пресете мода.
        var badPresetZip = Path.Combine(_root, "bad-preset.nzmod");
        using (var zip = ZipFile.Open(badPresetZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "mod.json", """{"id":"bad-preset","name":"Bad","version":"1.0.0","author":"X","apiVersion":1}""");
            WriteZipEntry(zip, "presets/evil.txt", "--debug=@C:/Windows/Temp/x.log\n--filter-tcp=443\n");
        }
        var resFlag = ModInstaller.InstallFromArchive(badPresetZip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging);
        Assert.False(resFlag.Ok);
        Assert.Contains("--debug", resFlag.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Файловая бомба (больше MaxArchiveEntries записей).
        var floodZip = Path.Combine(_root, "flood.nzmod");
        using (var zip = ZipFile.Open(floodZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "mod.json", """{"id":"flood-mod","name":"Flood","version":"1.0.0","author":"X","apiVersion":1}""");
            WriteZipEntry(zip, "themes/t/theme.json", """{"name":"T","base":"dark"}""");
            for (int i = 0; i < ModInstaller.MaxArchiveEntries + 5; i++)
                WriteZipEntry(zip, $"junk/f{i}.txt", string.Empty);
        }
        var resFlood = ModInstaller.InstallFromArchive(floodZip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging);
        Assert.False(resFlood.Ok);

        // 3. Zip-bomb в mod.json (больше 64 КБ).
        var bigManifestZip = Path.Combine(_root, "big-manifest.nzmod");
        using (var zip = ZipFile.Open(bigManifestZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("mod.json", CompressionLevel.SmallestSize);
            using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false)))
            {
                w.Write("{\"id\":\"big-m\",\"name\":\"Big\",\"version\":\"1.0.0\",\"author\":\"X\",\"apiVersion\":1,\"description\":\"");
                w.Write(new string('A', ModInstaller.MaxManifestBytes + 1024));
                w.Write("\"}");
            }
            WriteZipEntry(zip, "themes/t/theme.json", """{"name":"T","base":"dark"}""");
        }
        var resBig = ModInstaller.InstallFromArchive(bigManifestZip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging);
        Assert.False(resBig.Ok);
        Assert.Contains("64 КБ", resBig.Message);

        // 4. Незащищённая ссылка HTTP в каталоге отклоняется.
        var httpMod = new CatalogMod
        {
            Id = "http-mod",
            Name = "Http",
            Author = "X",
            Trust = ModTrust.Official,
            Version = "1.0.0",
            ApiVersion = 1,
            DownloadUrl = "http://example.invalid/mod.nzmod",
            Sha256 = new string('a', 64),
        };
        var resHttp = await ModInstaller.InstallFromCatalogAsync(httpMod, false, null, CancellationToken.None, modsDir, statePath, staging);
        Assert.False(resHttp.Ok);
        Assert.Contains("HTTPS", resHttp.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NtfsJunctionInsideModFolderIsBlockedByDiscoveryAndSync()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var zapretRoot = Path.Combine(_root, "zapret");
        var secretDir = Path.Combine(_root, "outside-secret");
        Directory.CreateDirectory(secretDir);
        Directory.CreateDirectory(Path.Combine(zapretRoot, "lists"));
        File.WriteAllText(Path.Combine(secretDir, "secret.txt"), "TOP_SECRET");

        var modDir = Path.Combine(modsDir, "junc-mod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod.json"),
            """{"id":"junc-mod","name":"Junc","version":"1.0.0","author":"X","apiVersion":1}""");

        var juncPath = Path.Combine(modDir, "lists");
        if (OperatingSystem.IsWindows())
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncPath}\" \"{secretDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);
        }
        else
        {
            // На Unix эквивалентом NTFS junction выступает символическая ссылка на каталог.
            Directory.CreateSymbolicLink(juncPath, secretDir);
        }

        var inspected = ModDiscovery.InspectFolder(modDir, "junc-mod");
        Assert.NotNull(inspected.Problem);
        Assert.Contains("ссылка", inspected.Problem, StringComparison.OrdinalIgnoreCase);

        new ModsState().WithEnabled("junc-mod", enabled: true).Save(statePath);
        ModContent.SyncZapretAssets(zapretRoot, modsDir, statePath);
        Assert.False(File.Exists(Path.Combine(zapretRoot, "lists", "mod-junc-mod-secret.txt")));
    }

    [Fact]
    public void LogSecretsScrubsMoltUriAndPrivateKeyFields()
    {
        const string fakePsk = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string fakeSpk = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        var line = $"ошибка: molt://{fakePsk}@198.51.100.10:443?spk={fakeSpk}#Test gate_token=tok123 server_priv=priv456 reality_priv=rpriv789";

        var scrubbed = LogSecrets.Scrub(line);

        Assert.DoesNotContain(fakePsk, scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(fakeSpk, scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("tok123", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("priv456", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("rpriv789", scrubbed, StringComparison.Ordinal);
        Assert.Contains("<ссылка прокси скрыта>", scrubbed, StringComparison.Ordinal);
    }

    [Fact]
    public void AppSettingsHasTunnelExitRecognizesActiveModTunnelCallback()
    {
        var previous = ModContent.HasTunnelExitCallback;
        var prevDisabled = ModContent.Disabled;

        try
        {
            ModContent.Disabled = false;
            var emptySettings = new AppSettings();

            ModContent.HasTunnelExitCallback = () => false;
            Assert.False(emptySettings.HasTunnelExit);

            ModContent.HasTunnelExitCallback = () => true;
            Assert.True(emptySettings.HasTunnelExit);

            ModContent.Disabled = true;
            Assert.False(emptySettings.HasTunnelExit);
        }
        finally
        {
            ModContent.HasTunnelExitCallback = previous;
            ModContent.Disabled = prevDisabled;
        }
    }

    [Fact]
    public void SingBoxCompilerBypassesModProcessesAndExternalIpsBeforeHijackDns()
    {
        var modServer = new ProxyServer
        {
            Protocol = ProxyProtocol.Socks,
            SocksVersion = "5",
            Tag = "custom-proto",
            Host = "127.0.0.1",
            Port = 10818,
            Credential = "user1",
            Password = "pass1",
        };
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Proxy,
            Rules = [],
        };

        var result = new SingBoxConfigCompiler().Compile(ruleSet, [modServer], new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
            PreferredServerTag = "custom-proto",
            DirectProcessNames = ["proto-client.exe", "proto-client.exe"],
            DirectBypassIps = ["198.51.100.25", "127.0.0.1", "not-an-ip", "203.0.113.0/24"],
            PanelHosts = ["edge.example.test"],
        });

        var root = JsonNode.Parse(result.Json)!.AsObject();
        var rules = root["route"]!["rules"]!.AsArray();

        int procIdx = -1, ipIdx = -1, hijackIdx = -1;
        for (int i = 0; i < rules.Count; i++)
        {
            if (rules[i] is not JsonObject r) continue;
            if ((string?)r["action"] == "hijack-dns") hijackIdx = i;
            if (r["process_name"] is JsonArray pa && pa.Any(x => (string?)x == "proto-client.exe") && (string?)r["outbound"] == "direct")
                procIdx = i;
            if (r["ip_cidr"] is JsonArray ia && ia.Any(x => (string?)x == "198.51.100.25/32") && (string?)r["outbound"] == "direct")
                ipIdx = i;
        }

        Assert.True(hijackIdx > 0);
        Assert.InRange(procIdx, 0, hijackIdx - 1);
        Assert.InRange(ipIdx, 0, hijackIdx - 1);

        var tunExcl = root["inbounds"]!.AsArray()[0]!["route_exclude_address"]!.AsArray()
            .Select(x => (string?)x)
            .ToList();
        Assert.Contains("198.51.100.25/32", tunExcl);
        Assert.Contains("203.0.113.0/24", tunExcl);
        Assert.DoesNotContain(tunExcl, x => x is not null && x.StartsWith("127.", StringComparison.Ordinal));

        var outbound = root["outbounds"]!.AsArray()
            .OfType<JsonObject>()
            .First(o => (string?)o["tag"] == "custom-proto");
        Assert.Equal("socks", (string?)outbound["type"]);
        Assert.Equal(10818, (int?)outbound["server_port"]);
        Assert.Equal("user1", (string?)outbound["username"]);
        Assert.Equal("pass1", (string?)outbound["password"]);
    }

    [Fact]
    public void SupportReportIncludesScrubbedModServiceLogsPendingStateAndDirectBypassProcesses()
    {
        var modsDir = Path.Combine(_root, "mods");
        var modDir = Path.Combine(modsDir, "demo-proto");
        var runtimeDir = Path.Combine(_root, "runtime");
        var configDir = Path.Combine(_root, "config");
        Directory.CreateDirectory(modDir);
        Directory.CreateDirectory(runtimeDir);
        Directory.CreateDirectory(configDir);

        File.WriteAllText(Path.Combine(modDir, "mod.json"), """
        {
          "id": "demo-proto",
          "name": "Демо-протокол",
          "version": "1.0.0",
          "author": "Tester",
          "apiVersion": 1,
          "entry": "Demo.dll",
          "runInSupervisor": true
        }
        """);
        File.WriteAllText(Path.Combine(modDir, "Demo.dll"), "stub");

        var state = new ModsState()
            .WithEnabled("demo-proto", enabled: true) with
        {
            PendingDeletes = ["old-mod"],
            PendingInstalls = new Dictionary<string, PendingModInstall>(StringComparer.OrdinalIgnoreCase)
            {
                ["demo-proto"] = new PendingModInstall
                {
                    StagedDirectory = "staging/demo",
                    Trust = ModTrust.Unverified,
                    EnableAfterInstall = false,
                },
            },
        };
        state.Save(Path.Combine(configDir, "mods.json"));
        File.WriteAllText(Path.Combine(runtimeDir, "mods-loading.lock"), "demo-proto");

        const string fakePsk = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
        File.WriteAllText(Path.Combine(runtimeDir, "mod-demo-proto-client.log"),
            $"[супервизор] === запуск ===\nподключение molt://{fakePsk}@198.51.100.1:443?spk=DDD gate_token=secret999\nготов\n");
        File.WriteAllText(Path.Combine(runtimeDir, "mod-demo-proto-client.log.1"), "прошлый запуск\n");

        File.WriteAllText(Path.Combine(runtimeDir, "singbox.json"), """
        {
          "inbounds": [
            { "type": "tun", "tag": "tun-in", "interface_name": "netzapret0", "mtu": 1400, "auto_route": true, "stack": "gvisor" }
          ],
          "outbounds": [
            { "type": "direct", "tag": "direct" },
            { "type": "socks", "tag": "demo-proto", "server": "127.0.0.1", "server_port": 10818 }
          ],
          "route": {
            "final": "direct",
            "rules": [
              { "process_name": ["demo-proto.exe"], "outbound": "direct" }
            ]
          }
        }
        """);

        var report = SupportReport.Create("1.7.0-test", root: _root, machine: false);

        Assert.Contains("mods.txt", report.Files);
        Assert.Contains("mods/mod-demo-proto-client.log", report.Files);
        Assert.Contains("mods/mod-demo-proto-client.1.log", report.Files);

        using var zip = ZipFile.OpenRead(report.Path);
        string ReadEntry(string name)
        {
            using var r = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
            return r.ReadToEnd();
        }

        var modLog = ReadEntry("mods/mod-demo-proto-client.log");
        Assert.DoesNotContain(fakePsk, modLog, StringComparison.Ordinal);
        Assert.DoesNotContain("secret999", modLog, StringComparison.Ordinal);
        Assert.Contains("<ссылка прокси скрыта>", modLog, StringComparison.Ordinal);

        var modsTxt = ReadEntry("mods.txt");
        Assert.Contains("old-mod", modsTxt, StringComparison.Ordinal);
        Assert.Contains("Ожидают установки/обновления", modsTxt, StringComparison.Ordinal);
        Assert.Contains("mods-loading.lock", modsTxt, StringComparison.Ordinal);

        var summary = ReadEntry("summary.txt");
        Assert.Contains("Процессы мимо TUN (direct): demo-proto.exe", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomKeyProtocolsRegistersSchemeRejectsBuiltInAndIntegratesWithKeyRingAndPool()
    {
        // Встроенные схемы и некорректные имена отклоняются.
        Assert.False(CustomKeyProtocols.Register("vless", _ => (null, "err")));
        Assert.False(CustomKeyProtocols.Register("https", _ => (null, "err")));
        Assert.False(CustomKeyProtocols.Register("wireguard", _ => (null, "err")));
        Assert.False(CustomKeyProtocols.Register("bad scheme!", _ => (null, "err")));

        const string scheme = "xproto-test";
        try
        {
            Assert.True(CustomKeyProtocols.Register(scheme, raw =>
            {
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                    return (null, "bad uri");

                var name = uri.Fragment.TrimStart('#');
                return (new ProxyServer
                {
                    Protocol = ProxyProtocol.Socks,
                    SocksVersion = "5",
                    Tag = string.IsNullOrEmpty(name) ? uri.Host : name,
                    Host = "127.0.0.1",
                    Port = 10818,
                    Credential = string.Empty,
                    CustomProtocolScheme = scheme,
                    CustomProtocolName = "XProto",
                    CustomTransportLabel = "Reality · Edge",
                    CustomDisplayAddress = $"{uri.Host}:{uri.Port}",
                    CustomRawKey = raw.Trim(),
                    CustomKeyIdentity = uri.UserInfo + "@" + uri.Host,
                }, null);
            }));

            var keyA = $"{scheme}://alpha@node-a.example.test:443#Node-A";
            var keyB = $"{scheme}://beta@node-b.example.test:443#Node-B";
            var keyACopy = $"{scheme}://alpha@node-a.example.test:443#Node-A-Duplicate";

            Assert.True(KeyRing.IsKey(keyA));
            Assert.True(KeyRing.IsKey(keyB));

            var split = KeyRing.Split(keyA + "\n" + keyB + "\n" + keyACopy);
            Assert.Equal(3, split.Count);

            var (servers, errors) = KeyRing.Parse(split);
            Assert.Empty(errors);
            Assert.Equal(3, servers.Count);

            var srvA = servers[0].Server;
            var srvB = servers[1].Server;
            Assert.Equal("XProto", srvA.ProtocolName);
            Assert.Equal("Reality · Edge", srvA.CustomTransportLabel);
            Assert.Equal("node-a.example.test:443", srvA.CustomDisplayAddress);
            Assert.False(srvA.IsMeasurable);

            // Два разных ключа одного пользовательского протокола (с одинаковым локальным 127.0.0.1:10818)
            // НЕ считаются копиями, а совпавший CustomKeyIdentity распознаётся как копия.
            var copies = SubscriptionPool.Copies([("Отдельные ключи", servers.Select(k => k.Server).ToList())]);
            Assert.Null(copies[0][0]);
            Assert.Null(copies[0][1]);
            Assert.Equal(srvA.Tag, copies[0][2]);
        }
        finally
        {
            CustomKeyProtocols.Unregister(scheme);
        }

        Assert.False(KeyRing.IsKey($"{scheme}://alpha@node-a.example.test:443#Node-A"));
    }

    [Fact]
    public void LockedModFilesAreNotPartiallyDestroyedOnUninstallOrUpdateAndCleanUpOnceReleased()
    {
        // На POSIX переименование и удаление не блокируются открытым дескриптором FileShare.Read;
        // защита от частичного разрушения занятой папки мода проверяется только в Windows.
        if (!OperatingSystem.IsWindows())
            return;

        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        var v1Zip = CreateModZip("lock-v1.nzmod", "lock-mod", "1.0.0", "Main.dll", "dll-v1");
        var v2Zip = CreateModZip("lock-v2.nzmod", "lock-mod", "2.0.0", "Main.dll", "dll-v2");

        Assert.True(ModInstaller.InstallFromArchive(v1Zip, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);

        var modDir = Path.Combine(modsDir, "lock-mod");
        var dataDir = Path.Combine(modDir, "data");
        Directory.CreateDirectory(dataDir);
        var userSettings = Path.Combine(dataDir, "settings.json");
        File.WriteAllText(userSettings, """{"keep":true}""");

        var dllPath = Path.Combine(modDir, "Main.dll");

        // Имитируем сторонний процесс (например, запущенный .exe мода), держащий файл открытым.
        using (var hold = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // 1. Попытка удаления НЕ должна сносить mod.json и data/ — только поставить в PendingDeletes.
            var del = ModInstaller.Uninstall("lock-mod", isCurrentlyLoaded: false, modsDir, statePath, staging);
            Assert.True(del.Ok);
            Assert.True(del.RestartRequired);
            Assert.True(File.Exists(Path.Combine(modDir, "mod.json")));
            Assert.True(File.Exists(userSettings));
            Assert.Contains("lock-mod", ModsState.Load(statePath).PendingDeletes);

            // 2. Попытка ApplyPending пока файл занят — тоже не ломает папку.
            ModInstaller.ApplyPending(modsDir, statePath, staging);
            Assert.True(File.Exists(Path.Combine(modDir, "mod.json")));
            Assert.True(File.Exists(userSettings));

            // 3. Установка обновления поверх занятой папки НЕ падает с Access Denied, а уходит в PendingInstalls.
            var upd = ModInstaller.InstallFromArchive(v2Zip, ModTrust.Official, false, true, null, modsDir, statePath, staging);
            Assert.True(upd.Ok, upd.Message);
            Assert.True(upd.RestartRequired);
            Assert.True(ModsState.Load(statePath).PendingInstalls.ContainsKey("lock-mod"));
            Assert.True(File.Exists(Path.Combine(modDir, "mod.json")));
            Assert.True(File.Exists(userSettings));
        }

        // После освобождения файла ApplyPending применяет v2 и сохраняет data/settings.json!
        ModInstaller.ApplyPending(modsDir, statePath, staging);
        var afterUpd = ModDiscovery.InspectFolder(modDir, "lock-mod");
        Assert.Equal("2.0.0", afterUpd.Manifest?.Version);
        Assert.Equal("""{"keep":true}""", File.ReadAllText(userSettings));
        Assert.Empty(ModsState.Load(statePath).PendingInstalls);

        // И повторное удаление после освобождения удаляет папку полностью.
        var delOk = ModInstaller.Uninstall("lock-mod", isCurrentlyLoaded: false, modsDir, statePath, staging);
        Assert.True(delOk.Ok);
        Assert.False(delOk.RestartRequired);
        Assert.False(Directory.Exists(modDir));
    }

    [Fact]
    public void PendingUpdateSucceedsWhileSingBoxWatchesAndReadsDataDirectoryWithoutTouchingData()
    {
        var modsDir = Path.Combine(_root, "mods");
        var statePath = Path.Combine(_root, "config", "mods.json");
        var staging = Path.Combine(_root, "runtime", "staging");

        var v1Zip = CreateModZip(
            "watch-v1.nzmod",
            "watch-mod",
            "1.0.0",
            "Main.dll",
            "dll-v1",
            extraEntries: [("extra/old.txt", "old-extra")]);
        var v2Zip = CreateModZip(
            "watch-v2.nzmod",
            "watch-mod",
            "1.0.1",
            "Main.dll",
            "dll-v2",
            extraEntries: [("extra/new.txt", "new-extra")]);

        Assert.True(ModInstaller.InstallFromArchive(v1Zip, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);

        var modDir = Path.Combine(modsDir, "watch-mod");
        var dataDir = Path.Combine(modDir, "data");
        Directory.CreateDirectory(dataDir);
        var srsPath = Path.Combine(dataDir, "rules.srs");
        File.WriteAllText(srsPath, "binary-srs-data");

        // Имитируем работающий sing-box с локальным rule_set:
        // ReadDirectoryChangesW (FileSystemWatcher) на mods\<id>\data\ + открытый хэндл на файл внутри data\.
        // В Windows это блокирует Directory.Move родительской папки mods\<id>\, но НЕ должно мешать обновлению мода.
        using var watcher = new FileSystemWatcher(dataDir) { EnableRaisingEvents = true };
        using var srsHandle = new FileStream(srsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        // 1. Ставим обновление v1.0.1 в отложенное (как для загруженного в окне мода).
        var staged = ModInstaller.InstallFromArchive(v2Zip, ModTrust.Official, isCurrentlyLoaded: true, enableAfterInstall: true, null, modsDir, statePath, staging);
        Assert.True(staged.Ok, staged.Message);
        Assert.True(staged.RestartRequired);
        Assert.True(ModsState.Load(statePath).PendingInstalls.ContainsKey("watch-mod"));

        // 2. Имитируем перезапуск окна при работающем sing-box: ApplyPending должен обновиться с первого раза!
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var log = ModInstaller.ApplyPending(modsDir, statePath, staging, failedById: failed);

        Assert.Empty(failed);
        Assert.Contains(log, l => l.Contains("применено обновление мода watch-mod (1.0.1)", StringComparison.Ordinal));
        Assert.Empty(ModsState.Load(statePath).PendingInstalls);
        Assert.Equal("1.0.1", ModDiscovery.InspectFolder(modDir, "watch-mod").Manifest?.Version);
        Assert.Equal("dll-v2", File.ReadAllText(Path.Combine(modDir, "Main.dll")));
        Assert.False(File.Exists(Path.Combine(modDir, "extra", "old.txt")));
        Assert.Equal("new-extra", File.ReadAllText(Path.Combine(modDir, "extra", "new.txt")));
        Assert.Equal("binary-srs-data", File.ReadAllText(srsPath));
    }

    [Fact]
    public void CustomDnsResolversValidatesRegistersAndIntegratesWithSettingsCompilerDnsEngineAndDiagnostics()
    {
        const string modId = "test-dns-mod";

        // 1. Валидация отклоняет некорректные параметры.
        Assert.False(CustomDnsResolvers.TryRegister(modId, "bad id!", "Bad", null, "udp", "127.0.0.1", 53531, null, null, null, null, out _, out _));
        Assert.False(CustomDnsResolvers.TryRegister(modId, "ok", "", null, "udp", "127.0.0.1", 53531, null, null, null, null, out _, out _));
        Assert.False(CustomDnsResolvers.TryRegister(modId, "ok", "BadType", null, "socks5", "127.0.0.1", 53531, null, null, null, null, out _, out _));
        Assert.False(CustomDnsResolvers.TryRegister(modId, "ok", "BadPort", null, "udp", "127.0.0.1", 70000, null, null, null, null, out _, out _));
        Assert.False(CustomDnsResolvers.TryRegister(modId, "ok", "BadHost", null, "udp", "not a host", 53531, null, null, null, null, out _, out _));

        try
        {
            // 2. Регистрация локального DNS-прокси (localhost нормализуется в 127.0.0.1) и внешнего DoT/DoQ.
            Assert.True(CustomDnsResolvers.TryRegister(
                modId,
                "local-proxy",
                "SmartDNS локальный",
                "свой кэш, без утечек",
                "udp",
                "localhost",
                53531,
                null,
                null,
                ["smartdns.exe", "smartdns.exe"],
                ["9.9.9.9", "https://dns.example.test/dns-query"],
                out var local,
                out var localErr), localErr);

            Assert.NotNull(local);
            Assert.Equal($"{modId}:local-proxy", local!.Id);
            Assert.Equal("127.0.0.1", local.Host);
            Assert.True(local.IsLoopback);
            Assert.True(local.IsIpAddress);
            Assert.Equal("UDP", local.ProtocolLabel);
            Assert.Equal("127.0.0.1:53531", local.EndpointDisplay);
            Assert.Equal(["smartdns.exe"], local.BypassProcessNames);

            Assert.True(CustomDnsResolvers.TryRegister(
                modId,
                "remote-dot",
                "Quad9 DoT (мод)",
                "DoT по имени",
                "tls",
                "dns.quad9.net",
                853,
                "dns.quad9.net",
                null,
                null,
                null,
                out var remoteDot,
                out var dotErr), dotErr);

            Assert.NotNull(remoteDot);
            Assert.False(remoteDot!.IsLoopback);
            Assert.False(remoteDot.IsIpAddress);
            Assert.Equal("DoT", remoteDot.ProtocolLabel);

            // 3. Приоритет в AppSettings: UseRouterDns > DnsCrypt > ModDns > DnsServer.
            var desyncWithMod = new AppSettings
            {
                Mode = OperatingMode.DesyncOnly,
                DnsVia = DnsRoute.Direct,
                ModDns = local.Id,
            };
            Assert.Equal(local.Id, desyncWithMod.ModDnsActive?.Id);
            Assert.True(desyncWithMod.NeedsDnsEngine);

            Assert.Null((desyncWithMod with { DnsCrypt = "dnscrypt" }).ModDnsActive);
            Assert.Null((desyncWithMod with { UseRouterDns = true }).ModDnsActive);

            // 4. DnsEngine.Compile для локального прокси мода (режим без туннеля):
            //    remote = udp 127.0.0.1:53531, без remote-spare, процессы и хосты мода идут мимо TUN до hijack-dns.
            var dnsOnly = DnsEngine.Compile(desyncWithMod, ["192.168.1.1/32"], new Dictionary<string, string>(), EngineKeys.Generate());
            var dnsRoot = JsonNode.Parse(dnsOnly.Json)!.AsObject();
            var dnsServers = dnsRoot["dns"]!["servers"]!.AsArray().OfType<JsonObject>().ToList();
            var remoteNode = dnsServers.Single(s => (string?)s["tag"] == "remote");
            Assert.Equal("udp", (string?)remoteNode["type"]);
            Assert.Equal("127.0.0.1", (string?)remoteNode["server"]);
            Assert.Equal(53531, (int?)remoteNode["server_port"]);
            Assert.Null(remoteNode["detour"]);
            Assert.DoesNotContain(dnsServers, s => (string?)s["tag"] == SingBoxOptions.DnsSpareTag);

            var dnsRules = dnsRoot["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
            int procIdx = dnsRules.FindIndex(r => r["process_name"] is JsonArray a && a.Any(x => (string?)x == "smartdns.exe"));
            int ipIdx = dnsRules.FindIndex(r => r["ip_cidr"] is JsonArray a && a.Any(x => (string?)x == "9.9.9.9/32"));
            int domIdx = dnsRules.FindIndex(r => r["domain"] is JsonArray a && a.Any(x => (string?)x == "dns.example.test"));
            int hijackIdx = dnsRules.FindIndex(r => (string?)r["action"] == "hijack-dns");
            Assert.True(hijackIdx > 0);
            Assert.InRange(procIdx, 0, hijackIdx - 1);
            Assert.InRange(ipIdx, 0, hijackIdx - 1);
            Assert.InRange(domIdx, 0, hijackIdx - 1);
            Assert.DoesNotContain(dnsRules, r => r["process_name"] is JsonArray a && a.Any(x => (string?)x == "dnscrypt-proxy.exe"));

            // 5. SingBoxConfigCompiler для туннеля:
            //    (а) локальный прокси (LocalDnsProxy = true) не создаёт dns-path/bootstrap/dnscrypt-proxy.exe;
            //    (б) внешний DoT по имени добавляет tls.server_name, domain_resolver = bootstrap и detour = auto.
            var dummyVless = new ProxyServer
            {
                Protocol = ProxyProtocol.Vless,
                Tag = "Node-1",
                Host = "198.51.100.10",
                Port = 443,
                Credential = "11111111-1111-1111-1111-111111111111",
                Security = "tls",
                Transport = "tcp",
            };
            var tunnelRules = new RuleSet { Operating = OperatingMode.ProxyAll, DefaultMode = RoutingMode.Proxy, Rules = [] };

            var localCompiled = new SingBoxConfigCompiler().Compile(tunnelRules, [dummyVless], new SingBoxOptions
            {
                Scope = TunnelScope.Everything,
                DnsServer = local.Host,
                DnsServerType = local.Type,
                DnsServerPort = local.Port,
                LocalDnsProxy = true,
                DnsViaAuto = true,
                DirectProcessNames = local.BypassProcessNames,
            });
            var localRoot = JsonNode.Parse(localCompiled.Json)!.AsObject();
            Assert.DoesNotContain(localRoot["outbounds"]!.AsArray().OfType<JsonObject>(), o => (string?)o["tag"] == SingBoxOptions.DnsPathTag);
            Assert.Equal("remote", (string?)localRoot["route"]!["default_domain_resolver"]!["server"]);

            var dotCompiled = new SingBoxConfigCompiler().Compile(tunnelRules, [dummyVless], new SingBoxOptions
            {
                Scope = TunnelScope.Everything,
                DnsServer = remoteDot.Host,
                DnsServerType = remoteDot.Type,
                DnsServerPort = remoteDot.Port,
                DnsServerName = remoteDot.ServerName,
                DnsThroughTunnel = true,
            });
            var dotRoot = JsonNode.Parse(dotCompiled.Json)!.AsObject();
            var dotServers = dotRoot["dns"]!["servers"]!.AsArray().OfType<JsonObject>().ToList();
            var dotRemote = dotServers.Single(s => (string?)s["tag"] == "remote");
            Assert.Equal("tls", (string?)dotRemote["type"]);
            Assert.Equal("dns.quad9.net", (string?)dotRemote["server"]);
            Assert.Equal(853, (int?)dotRemote["server_port"]);
            Assert.Equal("dns.quad9.net", (string?)dotRemote["tls"]!["server_name"]);
            Assert.Equal("bootstrap", (string?)dotRemote["domain_resolver"]);
            Assert.Equal("auto", (string?)dotRemote["detour"]);
            Assert.Contains(dotServers, s => (string?)s["tag"] == "bootstrap");

            // 6. Если рядом с репозиторием есть sing-box.exe — прогоняем настоящий sing-box check на всех 3 конфигах.
            if (FindRepoSingBox() is { } singBoxExe)
            {
                AssertSingBoxCheckPasses(singBoxExe, dnsOnly.Json, "mod-dns-only.json");
                AssertSingBoxCheckPasses(singBoxExe, localCompiled.Json, "mod-dns-local-tunnel.json");
                AssertSingBoxCheckPasses(singBoxExe, dotCompiled.Json, "mod-dns-dot-tunnel.json");
            }

            // 7. Диагностика, AdapterDns и DnsNow корректно описывают DNS мода.
            Assert.Empty(AdapterDns.ResolverAddresses(desyncWithMod, out var refusal));
            Assert.NotNull(refusal);

            var aliveState = new SupervisorState
            {
                SupervisorProcessId = Environment.ProcessId,
                StartedAt = DateTimeOffset.UtcNow,
                Services = [new ServiceState { Name = DnsEngine.ServiceName, Health = ServiceHealth.Healthy }],
            };
            var nowMatching = DnsNow.Describe(desyncWithMod, aliveState, "127.0.0.1");
            Assert.Contains("SmartDNS локальный (мод)", nowMatching);
            Assert.DoesNotContain("после перезапуска", nowMatching);

            var nowStale = DnsNow.Describe(desyncWithMod, aliveState, "8.8.4.4");
            Assert.Contains("после перезапуска", nowStale);
        }
        finally
        {
            CustomDnsResolvers.Unregister($"{modId}:local-proxy");
            CustomDnsResolvers.Unregister($"{modId}:remote-dot");
            CustomDnsResolvers.SetDnsEngineRequired(modId, false);
        }

        // 8. После снятия регистрации мода настройки безопасно откатываются на обычный DNS.
        var afterDisable = new AppSettings
        {
            Mode = OperatingMode.DesyncOnly,
            DnsVia = DnsRoute.Direct,
            ModDns = $"{modId}:local-proxy",
        };
        Assert.Null(afterDisable.ModDnsActive);
        Assert.False(afterDisable.NeedsDnsEngine);
    }

    [Fact]
    public void CustomDnsEngineRequirementTurnsOnDnsEngineInDesyncAutoAndClearsCleanly()
    {
        var modId = "adblock-req-" + Guid.NewGuid().ToString("N")[..8];
        var desyncAuto = new AppSettings
        {
            Mode = OperatingMode.DesyncOnly,
            DnsVia = DnsRoute.Auto,
        };

        Assert.False(desyncAuto.NeedsDnsEngine);

        try
        {
            CustomDnsResolvers.SetDnsEngineRequired(modId, true);

            Assert.True(CustomDnsResolvers.AnyModRequiresDnsEngine);
            Assert.True(desyncAuto.NeedsDnsEngine);
        }
        finally
        {
            CustomDnsResolvers.SetDnsEngineRequired(modId, false);
        }

        Assert.False(CustomDnsResolvers.AnyModRequiresDnsEngine);
        Assert.False(desyncAuto.NeedsDnsEngine);
    }

    private static string? FindRepoSingBox() => SingBoxCheck.Find();

    private void AssertSingBoxCheckPasses(string singBoxExe, string json, string fileName)
    {
        var path = Path.Combine(_root, fileName);
        File.WriteAllText(path, json, new UTF8Encoding(false));

        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(singBoxExe, $"check -c \"{path}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        Assert.True(proc.ExitCode == 0, $"sing-box check отклонил {fileName}: {stderr} {stdout}");
    }

    [Fact]
    public void CodebergMirrorBuiltOnlyForOurRepositoryAndIncludedInCandidates()
    {
        var rawCatalog = "https://raw.githubusercontent.com/RixyPow/netzapret/master/mods/catalog.json";
        Assert.Equal(
            "https://codeberg.org/RixyPow/netzapret/raw/branch/master/mods/catalog.json",
            ModsCatalog.TryBuildCodebergMirror(rawCatalog));

        var rawTag = "https://raw.githubusercontent.com/RixyPow/netzapret/refs/tags/v1.12.0/docs/mods/mcp-1.2.3.nzmod";
        Assert.Equal(
            "https://codeberg.org/RixyPow/netzapret/raw/tag/v1.12.0/docs/mods/mcp-1.2.3.nzmod",
            ModsCatalog.TryBuildCodebergMirror(rawTag));

        // Чужие репозитории не переписываются на наш Codeberg.
        Assert.Null(ModsCatalog.TryBuildCodebergMirror("https://raw.githubusercontent.com/OtherUser/other/main/mod.nzmod"));

        var modUrl = "https://raw.githubusercontent.com/RixyPow/netzapret/master/docs/mods/mcp-1.2.3.nzmod";
        var candidates = ModInstaller.BuildDownloadCandidates(modUrl, mirrorUrls: null);
        Assert.Equal(3, candidates.Count);
        Assert.Equal(modUrl, candidates[0]);
        Assert.Equal("https://cdn.jsdelivr.net/gh/RixyPow/netzapret@master/docs/mods/mcp-1.2.3.nzmod", candidates[1]);
        Assert.Equal("https://codeberg.org/RixyPow/netzapret/raw/branch/master/docs/mods/mcp-1.2.3.nzmod", candidates[2]);
    }

    private static string FindRepoTheme(string id)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "themes", id, "theme.json");
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"Не найдена встроенная тема {id}.");
    }

    private string CreateModZip(
        string fileName,
        string id,
        string version,
        string entryDll,
        string dllContent,
        string? wrapFolder = null,
        (string Path, string Content)[]? extraEntries = null)
    {
        var path = Path.Combine(_root, fileName);
        var prefix = string.IsNullOrEmpty(wrapFolder) ? string.Empty : wrapFolder.TrimEnd('/') + "/";

        var manifest = $$"""
        {
          "id": "{{id}}",
          "name": "Тестовый {{id}}",
          "version": "{{version}}",
          "author": "Tester",
          "description": "Описание",
          "apiVersion": 1,
          "entry": "{{entryDll}}"
        }
        """;

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteZipEntry(zip, prefix + "mod.json", manifest);
        WriteZipEntry(zip, prefix + entryDll, dllContent);

        if (extraEntries is not null)
        {
            foreach (var (entryPath, content) in extraEntries)
                WriteZipEntry(zip, prefix + entryPath, content);
        }

        return path;
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    [Fact]
    public void MinAppVersion_And_ApiRange_EnforceCompatibilityAcrossManifestCatalogAndInstaller()
    {
        // Диапазон API 1..2: старые моды v1 и новые v2 совместимы, будущие v3 — нет.
        Assert.True(ModManifest.IsApiSupported(1));
        Assert.True(ModManifest.IsApiSupported(2));
        Assert.False(ModManifest.IsApiSupported(0));
        Assert.False(ModManifest.IsApiSupported(3));

        // Сравнение минимальной требуемой версии NetZapret (SemVer).
        Assert.True(ModManifest.IsAppVersionCompatible(null, "1.13.1"));
        Assert.True(ModManifest.IsAppVersionCompatible("1.14.0", "1.14.0"));
        Assert.True(ModManifest.IsAppVersionCompatible("1.14", "1.14.0"));
        Assert.True(ModManifest.IsAppVersionCompatible("v1.14.0", "1.15.2"));
        Assert.False(ModManifest.IsAppVersionCompatible("1.14.0", "1.13.1"));
        Assert.False(ModManifest.IsAppVersionCompatible("1.14.0", "1.14.0-pre.1"));

        var problemOld = ModManifest.CompatibilityProblem(2, "1.14.0", "1.13.1");
        Assert.NotNull(problemOld);
        Assert.Contains("1.14.0", problemOld);
        Assert.Contains("1.13.1", problemOld);
        Assert.Null(ModManifest.CompatibilityProblem(2, "1.14.0", "1.14.0"));

        // Битая строка minAppVersion отклоняется и в mod.json, и в catalog.json (fail-closed).
        ModManifest.Parse("""{"id":"bad-min","name":"Bad","version":"1.0.0","author":"Dev","apiVersion":2,"minAppVersion":"not-a-ver"}""", out var parseErr);
        Assert.NotNull(parseErr);

        var catalogJson = """
        {
          "format": 1,
          "mods": [
            {
              "id": "good-v2",
              "name": "Good",
              "author": "Dev",
              "trust": "official",
              "version": "1.0.0",
              "apiVersion": 2,
              "minAppVersion": "v1.14.0",
              "downloadUrl": "https://example.com/good.nzmod",
              "size": 123,
              "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
            },
            {
              "id": "bad-ver",
              "name": "BadVer",
              "author": "Dev",
              "trust": "official",
              "version": "1.0.0",
              "apiVersion": 2,
              "minAppVersion": "oops",
              "downloadUrl": "https://example.com/bad.nzmod",
              "size": 123,
              "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
            }
          ]
        }
        """;
        var parsedCatalog = ModsCatalog.Parse(catalogJson);
        var only = Assert.Single(parsedCatalog);
        Assert.Equal("good-v2", only.Id);
        Assert.Equal("1.14.0", only.MinAppVersion);
        Assert.True(only.IsCompatibleApi);

        // Установка архива с minAppVersion = 99.0.0 отклоняется до распаковки в mods\ и в ModDiscovery.
        var modsDir = Path.Combine(_root, "mods-minver");
        var statePath = Path.Combine(_root, "mods-minver.json");
        var staging = Path.Combine(_root, "staging-minver");
        var futureZip = Path.Combine(_root, "future-minver.nzmod");
        using (var z = ZipFile.Open(futureZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(z, "mod.json", """
            { "id": "need-99", "name": "Need99", "version": "1.0.0", "author": "Dev", "apiVersion": 2, "minAppVersion": "99.0.0", "entry": "Need99.dll" }
            """);
            WriteZipEntry(z, "Need99.dll", "bytes");
        }

        var installRes = ModInstaller.InstallFromArchive(futureZip, ModTrust.Unverified, false, false, null, modsDir, statePath, staging);
        Assert.False(installRes.Ok);
        Assert.Contains("99.0.0", installRes.Message);

        // И при ручной распаковке в mods\ ModDiscovery тоже помечает мод несовместимым.
        var manualDir = Path.Combine(modsDir, "need-99");
        Directory.CreateDirectory(manualDir);
        File.WriteAllText(Path.Combine(manualDir, "mod.json"), """
        { "id": "need-99", "name": "Need99", "version": "1.0.0", "author": "Dev", "apiVersion": 2, "minAppVersion": "99.0.0", "entry": "Need99.dll" }
        """);
        File.WriteAllText(Path.Combine(manualDir, "Need99.dll"), "bytes");
        var discovered = Assert.Single(ModDiscovery.Scan(modsDir));
        Assert.False(discovered.IsCompatibleAppVersion);
        Assert.False(discovered.IsCompatible);
        Assert.NotNull(discovered.Problem);
        Assert.Contains("99.0.0", discovered.Problem);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
