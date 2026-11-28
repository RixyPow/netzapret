using NetZapret.Linux;
using Xunit;

namespace NetZapret.Portable.Tests;

public sealed class RouteLeaseTests
{
    [Theory]
    [InlineData("14125: from all lookup 254", "[]", "[]")]
    [InlineData("1234: from all lookup 4122", "[]", "[]")]
    [InlineData("", """[{"ifindex":7,"ifname":"nz-test"}]""", "[]")]
    [InlineData("", "[]", """[{"dst":"203.0.113.0/24","table":"4122"}]""")]
    public async Task PreflightRejectsForeignStateWithoutMutation(string rules, string links, string routes)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var state = new TemporaryState();
        var ip = new IpFixture { Rules = rules, Links = links, Routes = routes };
        var lease = state.NewLease(ip);

        await Assert.ThrowsAsync<InvalidOperationException>(() => lease.EnsureFreeAsync(default));

        Assert.Empty(ip.Mutations);
        Assert.False(lease.HasJournal);
    }

    [Fact]
    public async Task CleanupMatchesDetachedRuleByItsFullSelectors()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var state = new TemporaryState();
        var ip = new IpFixture();
        var lease = state.NewLease(ip);
        await lease.EnsureFreeAsync(default);
        ip.Rules = "14124: from all iif nz-test goto 14132\n14132: from all nop";
        await lease.RecordAsync(default);
        Assert.True(lease.HasJournal);

        ip.Rules = "14124: from all iif nz-test [detached] goto 14132\n14132: from all nop";
        await state.NewLease(ip).CleanupAsync(default);

        Assert.Collection(ip.Mutations,
            rule => Assert.Equal("-4 rule delete priority 14124 from all iif nz-test goto 14132", rule),
            rule => Assert.Equal("-4 rule delete priority 14132 from all nop", rule));
        Assert.False(lease.HasJournal);
    }

    [Fact]
    public async Task CleanupLeavesForeignRuleAtTheSamePriorityAndKeepsJournal()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var state = new TemporaryState();
        var ip = new IpFixture();
        var lease = state.NewLease(ip);
        await lease.EnsureFreeAsync(default);
        ip.Rules = "14124: from all iif nz-test goto 14132";
        await lease.RecordAsync(default);
        ip.Rules += "\n14124: from all fwmark 0x40 lookup 254";

        await Assert.ThrowsAsync<InvalidOperationException>(() => state.NewLease(ip).CleanupAsync(default));

        Assert.Empty(ip.Mutations);
        Assert.True(lease.HasJournal);
    }

    [Fact]
    public async Task CleanupLeavesReplacementTunEvenWhenIndexWasReused()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var state = new TemporaryState();
        var ip = new IpFixture();
        var lease = state.NewLease(ip);
        await lease.EnsureFreeAsync(default);
        ip.Links = """[{"ifindex":7,"ifname":"nz-test","linkinfo":{"info_kind":"tun","info_data":{"type":"tun"}}}]""";
        await lease.RecordAsync(default);
        ip.Mutations.Clear();
        ip.Links = """[{"ifindex":7,"ifname":"nz-test","linkinfo":{"info_kind":"tun","info_data":{"type":"tun"}},"ifalias":"foreign"}]""";

        await Assert.ThrowsAsync<InvalidOperationException>(() => state.NewLease(ip).CleanupAsync(default));

        Assert.Empty(ip.Mutations);
        Assert.True(lease.HasJournal);
    }

    [Fact]
    public async Task CaptureRefusesTapWithTheExpectedName()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var state = new TemporaryState();
        var ip = new IpFixture();
        var lease = state.NewLease(ip);
        await lease.EnsureFreeAsync(default);
        ip.Links = """[{"ifindex":7,"ifname":"nz-test","linkinfo":{"info_kind":"tun","info_data":{"type":"tap"}}}]""";

        await Assert.ThrowsAsync<InvalidOperationException>(() => lease.RecordAsync(default));

        Assert.Empty(ip.Mutations);
        Assert.False(lease.HasJournal);
    }

    [Fact]
    public async Task CaptureRefusesUnexpectedRulesInTheReservedBlock()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var state = new TemporaryState();
        var ip = new IpFixture();
        var lease = state.NewLease(ip);
        await lease.EnsureFreeAsync(default);
        ip.Rules = "14124: from all fwmark 0x40 lookup 254";

        await Assert.ThrowsAsync<InvalidOperationException>(() => lease.RecordAsync(default));

        Assert.Empty(ip.Mutations);
        Assert.False(lease.HasJournal);
    }

    [Fact]
    public async Task CleanupKeepsJournalWhenDeletingAPreviouslyRecordedRuleFails()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var state = new TemporaryState();
        var ip = new IpFixture();
        var lease = state.NewLease(ip);
        await lease.EnsureFreeAsync(default);
        ip.Rules = "14132: from all nop";
        await lease.RecordAsync(default);
        ip.FailDelete = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => state.NewLease(ip).CleanupAsync(default));

        Assert.True(lease.HasJournal);
    }

    [Fact]
    public async Task CleanupWithoutJournalDoesNotTouchTheNetwork()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var state = new TemporaryState();
        var ip = new IpFixture { Rules = "14132: from all nop" };
        await state.NewLease(ip).CleanupAsync(default);

        Assert.Equal(0, ip.Calls);
    }

    private sealed class TemporaryState : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("nz-route-test-");

        public RouteLease NewLease(IpFixture ip) => new(_directory.FullName, "nz-test", 4122, 14122, ip.InvokeAsync);

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class IpFixture
    {
        public string Rules { get; set; } = "";
        public string Links { get; set; } = "[]";
        public string Routes { get; set; } = "[]";
        public bool FailDelete { get; set; }
        public List<string> Mutations { get; } = [];
        public int Calls { get; private set; }

        public Task<string> InvokeAsync(string[] arguments, CancellationToken cancellationToken)
        {
            Calls++;
            if (arguments.Contains("show"))
            {
                return Task.FromResult(arguments.Contains("rule") ? (arguments.Contains("-4") ? Rules : "")
                    : arguments.Contains("link") ? Links : Routes);
            }

            Mutations.Add(string.Join(' ', arguments));
            if (FailDelete)
                throw new InvalidOperationException("synthetic ip failure");

            var selector = string.Join(' ', arguments.Skip(5));
            Rules = string.Join('\n', Rules.Split('\n').Where(rule => !rule.EndsWith(selector, StringComparison.Ordinal)
                && !rule.Replace(" [detached]", "").EndsWith(selector, StringComparison.Ordinal)));
            return Task.FromResult("");
        }
    }
}
