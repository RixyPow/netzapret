using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class IspLookupTests
{
    [Theory]
    [InlineData("95.165.10.20", "95.165.10.20")]
    [InlineData("  \"95.165.10.20\"\r\n", "95.165.10.20")]
    [InlineData("'77.88.8.8'", "77.88.8.8")]
    public void ParsePublicIpv4_accepts_plain_and_quoted_public_addresses(string input, string expected)
    {
        var ip = IspLookup.ParsePublicIpv4(input);
        Assert.Equal(IPAddress.Parse(expected), ip);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-ip")]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.5.1")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("198.18.4.62")]
    [InlineData("198.19.255.1")]
    [InlineData("224.0.0.1")]
    [InlineData("2001:4860:4860::8888")]
    public void ParsePublicIpv4_rejects_private_fakeip_and_invalid_values(string? input)
    {
        Assert.Null(IspLookup.ParsePublicIpv4(input));
    }

    [Theory]
    [InlineData("12389 | 95.165.0.0/16 | RU | ripencc | 2005-03-01", "AS12389", "RU")]
    [InlineData("8359 42610 | 213.87.0.0/16 | ru | ripencc | 2001-01-01", "AS8359", "RU")]
    [InlineData("15169 | 8.8.8.0/24 | | arin | 2000-03-30", "AS15169", null)]
    public void ParseOriginRecord_extracts_asn_and_country(string input, string expectedAsn, string? expectedCountry)
    {
        var parsed = IspLookup.ParseOriginRecord(input);
        Assert.NotNull(parsed);
        Assert.Equal(expectedAsn, parsed.Value.Asn);
        Assert.Equal(expectedCountry, parsed.Value.Country);
    }

    [Theory]
    [InlineData("12389 | RU | ripencc | 1999-03-08 | ROSTELECOM-AS, RU", "ROSTELECOM-AS")]
    [InlineData("8359 | RU | ripencc | 1997-01-01 | MTS  PJSC  MTS, RU", "MTS PJSC MTS")]
    [InlineData("41733 | RU | ripencc | 2006-10-18 | ERTH-PERM-AS", "ERTH-PERM-AS")]
    public void ParseAsnName_extracts_provider_name_without_country_suffix(string input, string expected)
    {
        Assert.Equal(expected, IspLookup.ParseAsnName(input));
    }

    [Fact]
    public void Format_combines_asn_name_and_country_without_any_ip()
    {
        Assert.Equal("AS12389 · ROSTELECOM-AS (RU)", new IspInfo("AS12389", "ROSTELECOM-AS", "RU").Format());
        Assert.Equal("AS12389 · ROSTELECOM-AS", new IspInfo("AS12389", "ROSTELECOM-AS", null).Format());
        Assert.Equal("AS12389 (RU)", new IspInfo("AS12389", "AS12389", "RU").Format());
    }

    [Fact]
    public async Task DetectAsync_skips_network_when_kill_switch_is_active()
    {
        var (info, reason) = await IspLookup.DetectAsync(killSwitchActive: true);
        Assert.Null(info);
        Assert.Contains("Kill switch", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IsUsableAnswer_rejects_errors_and_empty_payloads()
    {
        Assert.False(IspLookup.IsUsableAnswer(null, DnsWire.TypeTxt));
        Assert.False(IspLookup.IsUsableAnswer(new DnsWire.Answer(2, [], []), DnsWire.TypeTxt));
        Assert.False(IspLookup.IsUsableAnswer(new DnsWire.Answer(3, [], []), DnsWire.TypeTxt));
        Assert.False(IspLookup.IsUsableAnswer(new DnsWire.Answer(0, [], []), DnsWire.TypeTxt));
        Assert.False(IspLookup.IsUsableAnswer(new DnsWire.Answer(0, [], ["123 | ..."]), DnsWire.TypeA));
        Assert.True(IspLookup.IsUsableAnswer(new DnsWire.Answer(0, [], ["123 | ..."]), DnsWire.TypeTxt));
        Assert.True(IspLookup.IsUsableAnswer(new DnsWire.Answer(0, [IPAddress.Parse("1.1.1.1")], []), DnsWire.TypeA));
    }

    [Fact]
    public void ParseSystemDnsServers_filters_invalid_and_prioritizes_ipv4()
    {
        var parsed = IspLookup.ParseSystemDnsServers(
        [
            "127.0.0.1/32",
            "172.19.0.2/32",
            "fdfe:dcba:9876::2/128",
            "198.18.0.2/32",
            "fec0:0:0:ffff::1/128",
            "2620:fe::fe/128",
            "9.9.9.9/32",
            "185.222.222.222/32",
            "9.9.9.9/32",
            "8.8.4.4/32",
            "1.1.1.1/32",
        ]);

        Assert.Equal(["9.9.9.9", "185.222.222.222", "8.8.4.4"], parsed);
    }

    [Fact]
    public async Task LookupViaUdpAsync_resolves_asn_and_provider_over_local_udp_dns()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var responder = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                var req = await server.ReceiveAsync(cts.Token);
                var qname = ReadDnsQuestionName(req.Buffer);
                var txt = qname.Contains(".origin.asn.cymru.com", StringComparison.OrdinalIgnoreCase)
                    ? "12389 | 95.165.0.0/16 | RU | ripencc | 2005-03-01"
                    : "12389 | RU | ripencc | 1999-03-08 | ROSTELECOM-AS, RU";

                var reply = BuildTxtDnsResponse(req.Buffer, txt);
                await server.SendAsync(reply, req.RemoteEndPoint, cts.Token);
            }
        }, cts.Token);

        var info = await IspLookup.LookupViaUdpAsync(IPAddress.Parse("95.165.10.20"), ["127.0.0.1"], port, cts.Token);
        await responder;

        Assert.NotNull(info);
        Assert.Equal("AS12389", info.Asn);
        Assert.Equal("ROSTELECOM-AS", info.Name);
        Assert.Equal("RU", info.Country);
    }

    private static string ReadDnsQuestionName(byte[] packet)
    {
        var labels = new List<string>();
        int pos = 12;
        while (pos < packet.Length && packet[pos] != 0)
        {
            int len = packet[pos++];
            labels.Add(Encoding.ASCII.GetString(packet, pos, len));
            pos += len;
        }

        return string.Join('.', labels);
    }

    private static byte[] BuildTxtDnsResponse(byte[] query, string txt)
    {
        int qEnd = 12;
        while (qEnd < query.Length && query[qEnd] != 0)
            qEnd += query[qEnd] + 1;
        qEnd += 5; // 0-terminator + QTYPE(2) + QCLASS(2)

        var txtBytes = Encoding.ASCII.GetBytes(txt);
        using var ms = new MemoryStream();
        ms.Write(query, 0, 2); // Transaction ID
        ms.Write([0x81, 0x80]); // Standard response, NOERROR
        ms.Write([0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00]); // QD=1, AN=1
        ms.Write(query, 12, qEnd - 12); // Original question
        ms.Write([0xC0, 0x0C]); // Name pointer to offset 12
        ms.Write([0x00, 0x10, 0x00, 0x01]); // TYPE=TXT, CLASS=IN
        ms.Write([0x00, 0x00, 0x00, 0x3C]); // TTL=60
        ushort rdLen = (ushort)(txtBytes.Length + 1);
        ms.Write([(byte)(rdLen >> 8), (byte)(rdLen & 0xFF)]);
        ms.WriteByte((byte)txtBytes.Length);
        ms.Write(txtBytes, 0, txtBytes.Length);
        return ms.ToArray();
    }
}
