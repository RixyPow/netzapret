using System.Net;
using NetZapret.Core.Connections;
using NetZapret.Etw;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка разбора и фильтрации снимка уже открытых TCP-соединений (<see cref="ActiveTcpConnections"/>).
/// </summary>
public sealed class ActiveTcpConnectionsTests
{
    private const int ChromePid = 4242;
    private const int OtherPid = 4243;
    private const string ChromePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
    private const string GoogleIp = "142.250.185.78";
    private const string LocalIp = "192.168.1.20";

    private static readonly DateTimeOffset FixedNow =
        new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BuildEvents_keeps_only_established_rows_by_default()
    {
        TcpRow[] rows =
        [
            Row(GoogleIp, 443, state: 2),  // LISTEN
            Row(GoogleIp, 443, state: 3),  // SYN_SENT
            Row(GoogleIp, 443, state: 11), // TIME_WAIT
            Row(GoogleIp, 443, state: ActiveTcpConnections.StateEstablished),
        ];

        var events = ActiveTcpConnections.BuildEvents(rows, ResolveImage, now: FixedNow);

        Assert.Single(events);
        Assert.Equal(443, events[0].RemotePort);
        Assert.Equal(ChromePid, events[0].ProcessId);
        Assert.Equal(ProtocolKind.Tcp, events[0].Protocol);
        Assert.Equal(ConnectionDirection.Outbound, events[0].Direction);
        Assert.Equal(ObservedVerdict.Allowed, events[0].Verdict);
        Assert.Equal(FixedNow, events[0].Timestamp);
    }

    [Fact]
    public void BuildEvents_honors_custom_allowed_states()
    {
        TcpRow[] rows = [Row(GoogleIp, 443, state: 3)];

        Assert.Empty(ActiveTcpConnections.BuildEvents(rows, ResolveImage));

        var events = ActiveTcpConnections.BuildEvents(rows, ResolveImage, allowedStates: new HashSet<int> { 3, 5 });
        Assert.Single(events);
    }

    [Fact]
    public void BuildEvents_skips_zero_port_unspecified_and_loopback_when_requested()
    {
        TcpRow[] rows =
        [
            Row("0.0.0.0", 0, local: "0.0.0.0", localPort: 0),
            Row("::", 443),
            Row("127.0.0.1", 55443),
        ];

        Assert.Empty(ActiveTcpConnections.BuildEvents(rows, ResolveImage, skipLoopback: true));

        var withLoopback = ActiveTcpConnections.BuildEvents(rows, ResolveImage, skipLoopback: false);
        Assert.Single(withLoopback);
        Assert.True(withLoopback[0].IsLoopback);
        Assert.Equal(IPAddress.Parse("127.0.0.1"), withLoopback[0].RemoteAddress);
    }

    [Fact]
    public void BuildEvents_normalizes_ipv4_mapped_ipv6_and_resolves_hostname_from_dns_cache()
    {
        var cache = new DnsNameCache();
        cache.Record(IPAddress.Parse(GoogleIp), "rr2---sn-5go7yner.googlevideo.com");

        TcpRow[] rows =
        [
            new(
                IPAddress.Parse("::ffff:192.168.1.20"),
                49152,
                IPAddress.Parse("::ffff:142.250.185.78"),
                443,
                ActiveTcpConnections.StateEstablished,
                ChromePid),
        ];

        var events = ActiveTcpConnections.BuildEvents(rows, ResolveImage, cache, now: FixedNow);

        Assert.Single(events);
        Assert.Equal(IPAddress.Parse(LocalIp), events[0].LocalAddress);
        Assert.Equal(IPAddress.Parse(GoogleIp), events[0].RemoteAddress);
        Assert.Equal("rr2---sn-5go7yner.googlevideo.com", events[0].Hostname);
        Assert.Equal(ChromePath, events[0].ExecutablePath);
    }

    [Fact]
    public void BuildEvents_deduplicates_parallel_sockets_and_enforces_max_entries()
    {
        TcpRow[] rows =
        [
            Row(GoogleIp, 443, processId: ChromePid, localPort: 49152),
            Row(GoogleIp, 443, processId: ChromePid, localPort: 49153),
            Row("::ffff:142.250.185.78", 443, processId: ChromePid, localPort: 49154),
            Row(GoogleIp, 443, processId: OtherPid, localPort: 49155),
        ];

        var deduped = ActiveTcpConnections.BuildEvents(rows, ResolveImage);
        Assert.Equal(2, deduped.Count);

        var many = Enumerable.Range(1, 10).Select(i => Row($"10.0.0.{i}", 443, processId: 4000 + i)).ToList();
        Assert.Equal(3, ActiveTcpConnections.BuildEvents(many, ResolveImage, maxEntries: 3).Count);
        Assert.Empty(ActiveTcpConnections.BuildEvents(many, ResolveImage, maxEntries: 0));
    }

    [Fact]
    public void BuildEvents_degrades_gracefully_for_protected_or_zero_pid()
    {
        int calls = 0;
        TcpRow[] rows =
        [
            Row(GoogleIp, 443, processId: 9999),
            Row(GoogleIp, 443, processId: 0),
        ];

        var events = ActiveTcpConnections.BuildEvents(rows, _ => { calls++; return null; });

        Assert.Equal(2, events.Count);
        Assert.Equal(9999, events[0].ProcessId);
        Assert.Null(events[0].ExecutablePath);
        Assert.Null(events[1].ProcessId);
        Assert.Null(events[1].ExecutablePath);
        Assert.Equal(1, calls);
    }

    private static TcpRow Row(
        string remote,
        int remotePort,
        int state = ActiveTcpConnections.StateEstablished,
        int processId = ChromePid,
        string local = LocalIp,
        int localPort = 49152) =>
        new(IPAddress.Parse(local), (ushort)localPort, IPAddress.Parse(remote), (ushort)remotePort, state, processId);

    private static string? ResolveImage(int pid) => pid == ChromePid ? ChromePath : null;
}
