using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Notifications;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

[Collection("AppPaths")]
public sealed class AppPathsTests : IDisposable
{
    public void Dispose()
    {
        AppPaths.Reset();
        AppJournal.Sink = null;
    }

    [Fact]
    public void Defaults_match_portable_relative_layout()
    {
        AppPaths.Reset();

        Assert.Equal(AppContext.BaseDirectory, AppPaths.ProgramDirectory);
        Assert.Equal(Path.Combine("config", "netzapret.json"), AppPaths.ConfigPath("netzapret.json"));
        Assert.Equal(Path.Combine("runtime", "supervisor.log"), AppPaths.RuntimePath("supervisor.log"));
        Assert.Equal(Path.Combine("logs", "gui.log"), AppPaths.LogPath("gui.log"));
        Assert.Equal(Path.Combine("mods", "catalog.json"), AppPaths.ModsPath("catalog.json"));
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "engines", "sing-box"), AppPaths.ProgramPath("engines", "sing-box"));
    }

    [Fact]
    public void Explicit_directories_override_all_roots_for_fhs_layout()
    {
        using var scope = AppPaths.UseScope(
            programDirectory: Path.Combine("opt", "netzapret"),
            configDirectory: Path.Combine("etc", "netzapret"),
            runtimeDirectory: Path.Combine("run", "netzapret"),
            logsDirectory: Path.Combine("var", "log", "netzapret"),
            modsDirectory: Path.Combine("var", "lib", "netzapret", "mods"));

        Assert.Equal(Path.Combine("opt", "netzapret", "presets"), AppPaths.ProgramPath("presets"));
        Assert.Equal(Path.Combine("etc", "netzapret", "subscriptions.json"), AppPaths.ConfigPath("subscriptions.json"));
        Assert.Equal(Path.Combine("run", "netzapret", "supervisor.lock"), AppPaths.RuntimePath("supervisor.lock"));
        Assert.Equal(Path.Combine("var", "log", "netzapret", "app.log"), AppPaths.LogPath("app.log"));
        Assert.Equal(Path.Combine("var", "lib", "netzapret", "mods", "catalog.json"), AppPaths.ModsPath("catalog.json"));

        // Проверяем, что все пять библиотек src/ подхватывают переопределённые пути.
        var settings = new AppSettings();
        Assert.Equal(Path.Combine("etc", "netzapret", "netzapret.json"), AppSettings.DefaultPath);
        Assert.Equal(Path.Combine("etc", "netzapret", "rules.yaml"), settings.RulesPath);
        Assert.Equal(Path.Combine("run", "netzapret", "singbox.json"), settings.ProxyConfigPath);
        Assert.Equal(Path.Combine("run", "netzapret", "dnscrypt"), DnsCrypt.RuntimeDirectory);
        Assert.Equal(Path.Combine("var", "lib", "netzapret", "mods"), ModDiscovery.DefaultDirectory);
        Assert.Equal(Path.Combine("var", "lib", "netzapret", "mods", "catalog.json"), ModsCatalog.LocalPath);
        Assert.Equal(Path.Combine("etc", "netzapret", "mods.json"), ModsState.DefaultPath);
        Assert.Equal(Path.Combine("etc", "netzapret", "profiles"), NetworkProfileStore.DefaultDirectory);
        Assert.Equal(Path.Combine("etc", "netzapret", "rules.user.yaml"), UserRulesFile.DefaultPath);
        Assert.Equal(Path.Combine("run", "netzapret", "notifications.json"), NotificationStore.DefaultNotificationsPath);
        Assert.Equal(Path.Combine("run", "netzapret", "running-snapshot.json"), ConfigSnapshot.DefaultPath);

        Assert.Equal(Path.Combine("etc", "netzapret", "subscriptions.json"), SubscriptionBook.DefaultPath);
        Assert.Equal(Path.Combine("etc", "netzapret", "subscriptions"), LocalSubscriptions.DefaultDirectory);
        Assert.Equal(Path.Combine("run", "netzapret", "subscriptions"), SubscriptionPool.DefaultReserveDirectory);

        Assert.Equal(Path.Combine("etc", "netzapret", "dns.user.json"), CustomDns.DefaultPath);
        Assert.Equal(Path.Combine("run", "netzapret", "sing-box.log"), EngineLog.DefaultPath);
        Assert.Equal(Path.Combine("run", "netzapret", "engine-cache.db"), new SingBoxOptions().CachePath);
        Assert.Equal(Path.Combine("run", "netzapret", "probe"), new ProbeOptions().WorkDirectory);

        Assert.Equal(Path.Combine("run", "netzapret", "desync-exclude.txt"), WinwsCommandLine.DefaultExcludeListPath);
        Assert.Equal(Path.Combine("run", "netzapret", "winws2-optimizer.txt"), WinwsOptimizer.DefaultReportPath);

        Assert.Equal(Path.Combine("run", "netzapret", "watch.log"), ConnectionWatch.DefaultJournal);
        Assert.Equal(Path.Combine("run", "netzapret", "supervisor.lock"), SupervisorLock.DefaultPath);
        Assert.Equal(Path.Combine("run", "netzapret", "supervisor.state.json"), SupervisorState.DefaultPath);
        Assert.Equal(Path.Combine("run", "netzapret", "supervisor.log"), new SupervisorOptions().LogPath);
    }

    [Fact]
    public void AppJournal_forwards_to_sink_and_swallows_sink_exceptions()
    {
        var entries = new List<(string Source, string Message)>();
        AppJournal.Sink = (s, m) => entries.Add((s, m));

        AppJournal.Write("подписка", "обновлена");
        Assert.Single(entries);
        Assert.Equal(("подписка", "обновлена"), entries[0]);

        AppJournal.Sink = (_, _) => throw new IOException("диск занят");
        var ex = Record.Exception(() => AppJournal.Write("подписка", "ошибка записи"));
        Assert.Null(ex);
    }
}
