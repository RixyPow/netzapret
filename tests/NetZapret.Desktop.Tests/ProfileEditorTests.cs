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

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("netzapret-draft-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
