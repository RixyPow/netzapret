using NetZapret.Core;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class NetworkProfileTests : IDisposable
{
    private readonly string _dir;
    private readonly string _settingsPath;
    private readonly string _rulesPath;
    private readonly string _profilesDir;

    public NetworkProfileTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nz-profiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _settingsPath = Path.Combine(_dir, "netzapret.json");
        _rulesPath = Path.Combine(_dir, "rules.user.yaml");
        _profilesDir = Path.Combine(_dir, "profiles");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (Exception) { }
    }

    [Fact]
    public void VirtualDefaultProfileDoesNotCreateFilesOnDisk()
    {
        Assert.False(NetworkProfileStore.HasStoredProfiles(_profilesDir));
        Assert.Null(NetworkProfileStore.ReadActiveMeta(_profilesDir));

        var index = NetworkProfileStore.LoadIndex(_profilesDir);
        Assert.Equal(NetworkProfileStore.DefaultId, index.ActiveId);
        Assert.Single(index.Profiles);
        Assert.Equal(NetworkProfileStore.DefaultName, index.Active.Name);
        Assert.False(Directory.Exists(_profilesDir));
    }

    [Fact]
    public void LiveAutoSaveAndSwitchPreserveNetworkSliceAndNeverTouchGlobalSecrets()
    {
        var pool = new ServerPool("eu-fast", "Европа", ["DE-1"]);

        var homeSettings = AppSettings.Fresh.With(new EngineChoice { Desync = true, Tunnel = true, IgnoreExclusions = false }) with
        {
            SubscriptionUrl = "https://panel.example/secret-token-12345",
            TelegramProxySecret = "deadbeefcafebabe0011223344556677",
            KeysEnabled = true,
            Theme = "sloyka1",
            UiScale = 1.25,
            AdapterDns = AdapterDnsMode.Automatic,
            Pools = [pool],
            OnboardingDone = true,
            LastRunVersion = "1.16.0",

            // Сетевой срез домашнего профиля:
            PresetName = "Universal V15 Lite",
            GameFilter = false,
            UseRouterDns = true,
            RouterDnsAddress = "192.168.10.1",
            PreferredServer = "FI-Home",
            WarpEnabled = false,
            OfferDiscordRestart = true,
            MadeFolders = ["Игры дома"],
            TelegramProxy = true,
            TelegramProxyCfTls = TgCfTlsMode.Tls,
        };
        homeSettings.Save(_settingsPath);

        var homeRules = UserRulesFile.Empty(_rulesPath);
        homeRules.Set(MatchKind.Domain, "*.home-only.example", RoutingMode.Desync, recipe: "seqovl-4pda", dns: "router");
        homeRules.Set(MatchKind.Process, "HomeGame.exe", RoutingMode.Desync, recipe: "multidisorder", udpRecipe: "game-filter");
        homeRules.Save();

        // Создаём чистый мобильный профиль и сразу переключаемся на него.
        var (mobileMeta, createdSwitch) = NetworkProfileStore.Create(
            "Мобильный",
            copyCurrent: false,
            switchToNew: true,
            _profilesDir,
            _settingsPath,
            _rulesPath);

        Assert.NotNull(createdSwitch);
        Assert.True(createdSwitch!.Changed);
        Assert.Equal(mobileMeta.Id, NetworkProfileStore.LoadIndex(_profilesDir).ActiveId);

        // После переключения на чистый профиль живые сетевые настройки — заводские,
        // а глобальные секреты/оформление/пулы остались нетронутыми.
        var liveOnMobile = AppSettings.Load(_settingsPath);
        Assert.Equal("https://panel.example/secret-token-12345", liveOnMobile.SubscriptionUrl);
        Assert.Equal("deadbeefcafebabe0011223344556677", liveOnMobile.TelegramProxySecret);
        Assert.True(liveOnMobile.KeysEnabled);
        Assert.Equal("sloyka1", liveOnMobile.Theme);
        Assert.Equal(1.25, liveOnMobile.UiScale);
        Assert.Equal(AdapterDnsMode.Automatic, liveOnMobile.AdapterDns);
        Assert.Single(liveOnMobile.Pools);
        Assert.True(liveOnMobile.OnboardingDone);
        Assert.Equal("1.16.0", liveOnMobile.LastRunVersion);

        Assert.False(liveOnMobile.UseRouterDns);
        Assert.Null(liveOnMobile.PreferredServer);
        Assert.Empty(liveOnMobile.MadeFolders);
        Assert.Empty(UserRulesFile.Load(_rulesPath).Entries);

        // Настраиваем мобильный профиль (живые правки прямо в рабочие файлы!).
        var tunedMobile = liveOnMobile.With(new EngineChoice { Desync = false, Tunnel = true, IgnoreExclusions = false }) with
        {
            PresetName = "Universal V15 Max",
            GameFilter = true,
            DnsMode = DnsMode.Tunnel,
            DnsServer = "1.1.1.1",
            WarpEnabled = true,
            LocalProxyOn = true,
            LocalProxyCard = false,
            KillSwitch = true,
            KillSwitchCard = false,
            TelegramProxyCfTls = TgCfTlsMode.NoTls,
        };
        tunedMobile.Save(_settingsPath);

        var mobileRules = UserRulesFile.Empty(_rulesPath);
        mobileRules.Set(MatchKind.Domain, "*.mobile-only.example", RoutingMode.Proxy, server: "pool:eu-fast");
        mobileRules.Save();

        // Переключаемся обратно на Домашний — мобильный должен автосохраниться!
        var backHome = NetworkProfileStore.Switch(NetworkProfileStore.DefaultId, _profilesDir, _settingsPath, _rulesPath);
        Assert.True(backHome.Changed);

        var restoredHome = AppSettings.Load(_settingsPath);
        Assert.Equal("Universal V15 Lite", restoredHome.PresetName);
        Assert.True(restoredHome.UseRouterDns);
        Assert.Equal("192.168.10.1", restoredHome.RouterDnsAddress);
        Assert.Equal("FI-Home", restoredHome.PreferredServer);
        Assert.False(restoredHome.WarpEnabled);
        Assert.True(restoredHome.OfferDiscordRestart);
        Assert.Contains("Игры дома", restoredHome.MadeFolders);
        Assert.Equal(TgCfTlsMode.Tls, restoredHome.TelegramProxyCfTls);
        Assert.Equal("https://panel.example/secret-token-12345", restoredHome.SubscriptionUrl);

        var restoredHomeRules = UserRulesFile.Load(_rulesPath).Entries;
        Assert.Equal(2, restoredHomeRules.Count);
        Assert.Contains(restoredHomeRules, r => r.Value == "*.home-only.example" && r.Recipe == "seqovl-4pda" && r.Dns == "router");
        Assert.Contains(restoredHomeRules, r => r.Value == "HomeGame.exe" && r.UdpRecipe == "game-filter");

        // Возвращаемся на Мобильный — все его правки (включая видимость карточек прокси и Kill switch) сохранились!
        var backMobile = NetworkProfileStore.Switch(mobileMeta.Id, _profilesDir, _settingsPath, _rulesPath);
        Assert.True(backMobile.Changed);

        var restoredMobile = AppSettings.Load(_settingsPath);
        Assert.Equal(OperatingMode.ProxyAll, restoredMobile.Mode);
        Assert.Equal("Universal V15 Max", restoredMobile.PresetName);
        Assert.True(restoredMobile.GameFilter);
        Assert.Equal(DnsMode.Tunnel, restoredMobile.EffectiveDnsMode);
        Assert.Equal("1.1.1.1", restoredMobile.DnsServer);
        Assert.True(restoredMobile.WarpEnabled);
        Assert.True(restoredMobile.LocalProxyOn);
        Assert.True(restoredMobile.LocalProxyActive);
        Assert.True(restoredMobile.KillSwitch);
        Assert.True(restoredMobile.KillSwitchCardShown);
        Assert.Equal(TgCfTlsMode.NoTls, restoredMobile.TelegramProxyCfTls);

        var restoredMobileRules = UserRulesFile.Load(_rulesPath).Entries;
        Assert.Single(restoredMobileRules);
        Assert.Equal("*.mobile-only.example", restoredMobileRules[0].Value);
        Assert.Equal("pool:eu-fast", restoredMobileRules[0].Server);
    }

    [Fact]
    public void RenameDuplicateDeleteAndGuardLastProfileWork()
    {
        AppSettings.Fresh.Save(_settingsPath);

        // Переименование базового профиля материализует хранилище.
        var renamed = NetworkProfileStore.Rename(NetworkProfileStore.DefaultId, "Домашний", _profilesDir, _settingsPath, _rulesPath);
        Assert.Equal("Домашний", renamed.Name);
        Assert.True(NetworkProfileStore.HasStoredProfiles(_profilesDir));

        // Нельзя удалить единственный оставшийся профиль.
        Assert.Throws<InvalidOperationException>(() =>
            NetworkProfileStore.Delete(NetworkProfileStore.DefaultId, _profilesDir, _settingsPath, _rulesPath));

        // Дублирование активного профиля создаёт независимую копию.
        var (copy, _) = NetworkProfileStore.Duplicate(NetworkProfileStore.DefaultId, "Работа", switchToNew: true, _profilesDir, _settingsPath, _rulesPath);
        Assert.Equal(copy.Id, NetworkProfileStore.LoadIndex(_profilesDir).ActiveId);

        // Удаление активного профиля переключает обратно на оставшийся.
        var switched = NetworkProfileStore.Delete(copy.Id, _profilesDir, _settingsPath, _rulesPath);
        Assert.NotNull(switched);
        Assert.True(switched!.Changed);
        Assert.Equal(NetworkProfileStore.DefaultId, NetworkProfileStore.LoadIndex(_profilesDir).ActiveId);
        Assert.Single(NetworkProfileStore.LoadIndex(_profilesDir).Profiles);
    }

    [Fact]
    public void ExportContainsNoSecretsAndImportRestoresProfileWithUniqueName()
    {
        var settings = AppSettings.Fresh with
        {
            SubscriptionUrl = "https://secret.panel/my-private-sub",
            TelegramProxySecret = "super-secret-tg-token",
            PresetName = "Universal V15",
            GameFilter = true,
            DnsServer = "1.1.1.1",
        };
        settings.Save(_settingsPath);

        var rules = UserRulesFile.Empty(_rulesPath);
        rules.Set(MatchKind.Domain, "*.example.org", RoutingMode.Desync, recipe: "multidisorder");
        rules.Set(MatchKind.HostList, "config/lists/own/my-games.txt", RoutingMode.Proxy);
        rules.Save();

        NetworkProfileStore.Rename(NetworkProfileStore.DefaultId, "Домашний", _profilesDir, _settingsPath, _rulesPath);

        var exportFile = Path.Combine(_dir, "exported.nzprofile.json");
        var exported = NetworkProfileStore.Export(NetworkProfileStore.DefaultId, exportFile, _profilesDir, _settingsPath, _rulesPath);
        Assert.Equal("Домашний", exported.Name);

        var rawJson = File.ReadAllText(exportFile);
        Assert.DoesNotContain("my-private-sub", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("super-secret-tg-token", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SubscriptionUrl", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TelegramProxySecret", rawJson, StringComparison.OrdinalIgnoreCase);

        var preview = NetworkProfileStore.PreviewImport(exportFile, _profilesDir, root: _dir);
        Assert.Equal("Домашний (2)", preview.SuggestedName);
        Assert.Equal(2, preview.RulesCount);
        Assert.Equal(1, preview.OwnListsCount);
        Assert.Single(preview.MissingLists);

        var (imported, _) = NetworkProfileStore.Import(preview, preview.SuggestedName, switchToNew: false, _profilesDir, _settingsPath, _rulesPath);
        Assert.Equal("Домашний (2)", imported.Name);
        Assert.Equal(2, NetworkProfileStore.LoadIndex(_profilesDir).Profiles.Count);
    }

    [Fact]
    public void PreviewImportRejectsInvalidFormatAndFutureVersion()
    {
        var wrongFormat = Path.Combine(_dir, "wrong.json");
        File.WriteAllText(wrongFormat, "{\"format\":\"other\",\"version\":1,\"settings\":{}}");
        Assert.Throws<InvalidDataException>(() => NetworkProfileStore.PreviewImport(wrongFormat, _profilesDir));

        var futureVersion = Path.Combine(_dir, "future.json");
        File.WriteAllText(futureVersion, "{\"format\":\"netzapret-profile\",\"version\":99,\"settings\":{}}");
        Assert.Throws<InvalidDataException>(() => NetworkProfileStore.PreviewImport(futureVersion, _profilesDir));
    }

    [Fact]
    public void ProfileIdRejectsPathTraversal()
    {
        Assert.False(NetworkProfileStore.IsSafeId("../evil"));
        Assert.False(NetworkProfileStore.IsSafeId("a/b"));
        Assert.False(NetworkProfileStore.IsSafeId("a\\b"));
        Assert.Throws<ArgumentException>(() => NetworkProfileStore.ProfilePath(_profilesDir, "../evil"));
    }

    [Fact]
    public void PendingChangesDiffTracksProfileSwitchAndIgnoresNullVsDefault()
    {
        var baseSettings = AppSettings.Fresh;

        // null vs "default" — тот же базовый профиль, ложного изменения нет.
        var snapNull = new ConfigSnapshot { Settings = baseSettings, ActiveProfileId = null, ActiveProfileName = null };
        var snapDefault = new ConfigSnapshot { Settings = baseSettings, ActiveProfileId = NetworkProfileStore.DefaultId, ActiveProfileName = "Домашний" };
        Assert.Empty(PendingChangesDiff.Compute(snapNull, snapDefault));

        // Переключение на другой профиль фиксируется категорией «Профиль» и откатывается через RevertOne / RevertAll.
        var snapMobile = new ConfigSnapshot
        {
            Settings = baseSettings with { PresetName = "Universal V15 Max" },
            ActiveProfileId = "mobile",
            ActiveProfileName = "Мобильный",
        };
        var diff = PendingChangesDiff.Compute(snapDefault, snapMobile);
        Assert.Contains(diff, c => c.Key == PendingChangesDiff.ActiveProfileKey
            && c.Category == PendingChangesDiff.CategoryProfile
            && c.OldValue == "Домашний"
            && c.NewValue == "Мобильный");

        var reverted = PendingChangesDiff.RevertOne(snapDefault, snapMobile, PendingChangesDiff.ActiveProfileKey);
        Assert.Equal(NetworkProfileStore.DefaultId, reverted.ActiveProfileId);
        Assert.Equal("Домашний", reverted.ActiveProfileName);
        Assert.Equal(baseSettings.PresetName, reverted.Settings.PresetName);
    }

    [Fact]
    public void RestoreActiveIdWithoutSavingCurrentLeavesOtherProfileFileIntact()
    {
        (AppSettings.Fresh with { PresetName = "Universal V15 Lite" }).Save(_settingsPath);
        var (mobile, _) = NetworkProfileStore.Create("Мобильный", copyCurrent: false, switchToNew: true, _profilesDir, _settingsPath, _rulesPath);
        (AppSettings.Fresh with { PresetName = "Universal V15 Max" }).Save(_settingsPath);

        // Сохраняем мобильный переключением туда-обратно, затем возвращаемся на мобильный.
        NetworkProfileStore.Switch(NetworkProfileStore.DefaultId, _profilesDir, _settingsPath, _rulesPath);
        NetworkProfileStore.Switch(mobile.Id, _profilesDir, _settingsPath, _rulesPath);

        // Имитируем откат в виджете: восстанавливаем указатель на default без перезаписи файла mobile.
        Assert.True(NetworkProfileStore.RestoreActiveIdWithoutSavingCurrent(NetworkProfileStore.DefaultId, _profilesDir));
        Assert.Equal(NetworkProfileStore.DefaultId, NetworkProfileStore.LoadIndex(_profilesDir).ActiveId);

        // Проверяем, что файл мобильного профиля остался с Universal V15 Max.
        var summaries = NetworkProfileStore.ListSummaries(
            AppSettings.Fresh,
            [],
            _profilesDir,
            _settingsPath,
            _rulesPath);
        var mobileSummary = summaries.Single(s => s.Id == mobile.Id);
        Assert.Contains("Universal V15 Max", mobileSummary.SummaryText);
    }

    [Fact]
    public void SupportReportIncludesActiveProfileLineOnlyWhenStoredProfilesExist()
    {
        var cfgDir = Path.Combine(_dir, "config");
        Directory.CreateDirectory(cfgDir);
        var sPath = Path.Combine(cfgDir, "netzapret.json");
        var rPath = Path.Combine(cfgDir, "rules.user.yaml");
        var pDir = Path.Combine(cfgDir, "profiles");
        AppSettings.Fresh.Save(sPath);

        var reportsDir = Path.Combine(_dir, "reports");
        var before = SupportReport.Create("1.16.0", directory: reportsDir, root: _dir, machine: false);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(before.Path))
        using (var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open()))
        {
            Assert.DoesNotContain("Профиль:", reader.ReadToEnd());
        }

        NetworkProfileStore.Create("Мобильный", copyCurrent: true, switchToNew: true, pDir, sPath, rPath);

        var after = SupportReport.Create("1.16.0", directory: reportsDir, root: _dir, machine: false, now: DateTime.Now.AddSeconds(2));
        using (var zip = System.IO.Compression.ZipFile.OpenRead(after.Path))
        using (var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open()))
        {
            var summary = reader.ReadToEnd();
            Assert.Contains("Профиль: Мобильный (всего: 2)", summary);
        }
    }
}
