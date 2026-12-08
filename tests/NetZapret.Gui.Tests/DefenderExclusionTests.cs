using System.Diagnostics;
using System.Text;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Проверка исключений Windows Defender для папок с кириллицей в пути.
/// </summary>
public sealed class DefenderExclusionTests
{
    [Fact]
    public void Exclusion_query_switches_powershell_stdout_to_utf8()
    {
        var start = MoreView.BuildExclusionQueryStartInfo();

        Assert.Equal("powershell", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.True(start.RedirectStandardOutput);
        Assert.NotNull(start.StandardOutputEncoding);
        Assert.Equal(Encoding.UTF8.CodePage, start.StandardOutputEncoding!.CodePage);

        var command = string.Join(' ', start.ArgumentList);
        Assert.Contains("[Console]::OutputEncoding = [Text.Encoding]::UTF8", command, StringComparison.Ordinal);
        Assert.Contains("(Get-MpPreference).ExclusionPath", command, StringComparison.Ordinal);
    }

    [Fact]
    public void Contains_exclusion_path_matches_cyrillic_case_insensitively_and_ignores_trailing_slash()
    {
        const string output = "C:\\Program Files\\Other\r\nC:\\Users\\Иван\\Рабочий стол\\NetZapret\\\r\nD:\\Игры\\Tool\r\n";

        Assert.True(MoreView.ContainsExclusionPath(output, @"C:\Users\Иван\Рабочий стол\NetZapret"));
        Assert.True(MoreView.ContainsExclusionPath(output, @"c:\users\иван\рабочий стол\netzapret\"));
        Assert.False(MoreView.ContainsExclusionPath(output, @"C:\Users\Пётр\Рабочий стол\NetZapret"));
    }

    [Fact]
    public void Powershell_with_utf8_console_encoding_preserves_cyrillic_path()
    {
        const string target = @"C:\Users\Иван\Рабочий стол\NetZapret";
        var template = MoreView.BuildExclusionQueryStartInfo();

        var start = new ProcessStartInfo
        {
            FileName = template.FileName,
            ArgumentList =
            {
                "-NoProfile",
                "-Command",
                $"[Console]::OutputEncoding = [Text.Encoding]::UTF8; '{target}'",
            },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = template.StandardOutputEncoding,
        };

        using var process = Process.Start(start);
        Assert.NotNull(process);

        var output = process!.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(10_000));
        Assert.Equal(0, process.ExitCode);
        Assert.True(MoreView.ContainsExclusionPath(output, target));
    }
}
