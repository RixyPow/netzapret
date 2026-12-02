using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class ProfileEditorTests
{
    private const string ValidRules = """
        mode: vpn
        rules:
          - match: domain
            value: intranet.example
            mode: direct
        """;

    [Fact]
    public async Task RouteExportKeepsYamlInsteadOfReserializingIt()
    {
        using var temporary = new TemporaryDirectory();
        var yaml = "# Сохранённый комментарий\n" + ValidRules;
        var editor = new ProfileEditorViewModel { RulesYaml = yaml };
        string path = Path.Combine(temporary.Path, "rules.user.yaml");

        await editor.ExportRulesAsync(path, TestContext.Current.CancellationToken);

        Assert.False(editor.IsError);
        Assert.Equal(yaml, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InvalidRouteExportDoesNotReplaceExistingFile()
    {
        using var temporary = new TemporaryDirectory();
        var editor = new ProfileEditorViewModel { RulesYaml = "rules: [" };
        string path = Path.Combine(temporary.Path, "rules.user.yaml");
        await File.WriteAllTextAsync(path, ValidRules, TestContext.Current.CancellationToken);

        await editor.ExportRulesAsync(path, TestContext.Current.CancellationToken);

        Assert.True(editor.IsError);
        Assert.Equal(ValidRules, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProfilesOpenWithRulesAndVpnSourceWithoutActivatingThem()
    {
        using var temporary = new TemporaryDirectory();
        string path = Path.Combine(temporary.Path, "profile.nzprofile.json");
        const string vpn = "socks5://demo:private@192.0.2.10:1080";
        var editor = new ProfileEditorViewModel { RulesYaml = ValidRules, VpnSource = vpn };

        await editor.SaveProfileAsync(path, TestContext.Current.CancellationToken);
        var reopened = new ProfileEditorViewModel();
        await reopened.OpenProfileAsync(path, TestContext.Current.CancellationToken);

        Assert.False(reopened.IsError);
        Assert.Equal(ValidRules, reopened.RulesYaml);
        Assert.Equal(vpn, reopened.VpnSource);
        Assert.DoesNotContain("private", reopened.Status);
    }

    [Fact]
    public async Task DraftRoundTripRestoresModeAndConnectionOptions()
    {
        using var temporary = new TemporaryDirectory();
        string path = Path.Combine(temporary.Path, "profile.nzprofile.json");
        var editor = new ProfileEditorViewModel
        {
            SelectedMode = "Гибрид",
            SelectedDns = "Quad9",
            UseWarp = true,
            DnsThroughTunnel = true,
            OutputInterface = "enp3s0",
            DesyncDomains = "example.org\n^video.example.org",
        };

        await editor.SaveProfileAsync(path, TestContext.Current.CancellationToken);
        var reopened = new ProfileEditorViewModel();
        await reopened.OpenProfileAsync(path, TestContext.Current.CancellationToken);

        Assert.False(reopened.IsError);
        Assert.Equal("Гибрид", reopened.SelectedMode);
        Assert.Equal("Quad9", reopened.SelectedDns);
        Assert.True(reopened.UseWarp);
        Assert.True(reopened.DnsThroughTunnel);
        Assert.Equal("enp3s0", reopened.OutputInterface);
        Assert.Equal("example.org\n^video.example.org", reopened.DesyncDomains);
    }

    [Fact]
    public async Task ExistingDraftWithoutConnectionOptionsOpensWithDefaults()
    {
        using var temporary = new TemporaryDirectory();
        string path = Path.Combine(temporary.Path, "old.nzprofile.json");
        await File.WriteAllTextAsync(path, """
            {"version":1,"rulesYaml":"mode: vpn\n","vpnSource":"socks5://192.0.2.10:1080"}
            """, TestContext.Current.CancellationToken);
        var editor = new ProfileEditorViewModel
        {
            SelectedMode = "Десинк",
            SelectedDns = "Cloudflare",
            UseWarp = true,
            OutputInterface = "enp3s0",
        };

        await editor.OpenProfileAsync(path, TestContext.Current.CancellationToken);

        Assert.False(editor.IsError);
        Assert.Equal("mode: vpn\n", editor.RulesYaml);
        Assert.Equal("socks5://192.0.2.10:1080", editor.VpnSource);
        Assert.Equal("Туннель", editor.SelectedMode);
        Assert.Equal("Google", editor.SelectedDns);
        Assert.False(editor.UseWarp);
        Assert.Empty(editor.OutputInterface);
    }

    [Fact]
    public async Task SwitchingToDesyncKeepsDnsPreferenceWithoutIncludingItInExport()
    {
        using var temporary = new TemporaryDirectory();
        string path = Path.Combine(temporary.Path, "desync.nzlinux.json");
        var editor = new ProfileEditorViewModel
        {
            SelectedMode = "Десинк",
            ManageSystemDns = true,
            OutputInterface = "enp3s0",
            DesyncDomains = "example.org",
        };

        await editor.ExportManagedLinuxAsync(path, TestContext.Current.CancellationToken);

        Assert.False(editor.IsError);
        Assert.True(editor.ManageSystemDns);
        var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        using var document = System.Text.Json.JsonDocument.Parse(text);
        Assert.False(document.RootElement.GetProperty("manageSystemDns").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, document.RootElement.GetProperty("singBox").ValueKind);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("netzapret-draft-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
