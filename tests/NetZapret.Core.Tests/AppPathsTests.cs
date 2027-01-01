using NetZapret.Core;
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
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "engines", "sing-box"), AppPaths.ProgramPath("engines", "sing-box"));
    }

    [Fact]
    public void Explicit_directories_override_all_roots_for_fhs_layout()
    {
        AppPaths.ProgramDirectory = Path.Combine("opt", "netzapret");
        AppPaths.ConfigDirectory = Path.Combine("etc", "netzapret");
        AppPaths.RuntimeDirectory = Path.Combine("run", "netzapret");
        AppPaths.LogsDirectory = Path.Combine("var", "log", "netzapret");

        Assert.Equal(Path.Combine("opt", "netzapret", "presets"), AppPaths.ProgramPath("presets"));
        Assert.Equal(Path.Combine("etc", "netzapret", "subscriptions.json"), AppPaths.ConfigPath("subscriptions.json"));
        Assert.Equal(Path.Combine("run", "netzapret", "supervisor.lock"), AppPaths.RuntimePath("supervisor.lock"));
        Assert.Equal(Path.Combine("var", "log", "netzapret", "app.log"), AppPaths.LogPath("app.log"));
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
