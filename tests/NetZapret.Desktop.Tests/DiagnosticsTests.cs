using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class DiagnosticsTests
{
    [Theory]
    [InlineData("example.test", "https://example.test/")]
    [InlineData("example.test:8443/path", "https://example.test:8443/path")]
    [InlineData("http://127.0.0.1:8080/test", "http://127.0.0.1:8080/test")]
    public void ParsesHostnamesAndExplicitWebUrls(string input, string expected)
    {
        Assert.Equal(expected, DiagnosticsViewModel.ParseAddress(input)?.AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://user:pass@example.test/")]
    [InlineData("https://exa mple.test/")]
    [InlineData("file:///tmp/input")]
    [InlineData("socks5://example.test:1080")]
    public void RejectsUnsupportedAndCredentialBearingInput(string input)
    {
        Assert.Null(DiagnosticsViewModel.ParseAddress(input));
    }

    [Fact]
    public async Task ChecksRealHttpStatusFromLoopback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var respond = RespondWithForbiddenAsync(listener, deadline.Token);

        var reply = await DiagnosticsViewModel.ProbeAsync(new Uri($"http://127.0.0.1:{port}/"), deadline.Token);
        await respond;

        Assert.Contains("127.0.0.1", reply);
        Assert.Contains("HTTP 403", reply);
    }

    [Fact]
    public async Task WindowsLogShowsTheLatestLinesAndHidesCredentials()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("netzapret-log-test-");
        try
        {
            var runtime = folder.CreateSubdirectory("runtime");
            await File.WriteAllTextAsync(Path.Combine(runtime.FullName, "supervisor.log"),
                "старое начало\n" + new string('a', 100_000) + "\nновая строка token=sekret\n", token);

            var output = await DiagnosticsViewModel.ReadWindowsLogAsync(folder.FullName, token);

            Assert.DoesNotContain("старое начало", output);
            Assert.DoesNotContain("sekret", output);
            Assert.Contains("новая строка", output);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static async Task RespondWithForbiddenAsync(TcpListener listener, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }

        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
    }
}
