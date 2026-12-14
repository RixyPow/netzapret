using System.Net;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Подмену DNS провайдера видно без эталона: у проверочных имён адрес есть всегда.
/// </summary>
/// <remarks>
/// Вики zapret.moe: резолвер НСДИ на youtube.com, rutracker.org, www.instagram.com
/// отвечает NXDOMAIN (28.08 и 08.10.2026), а в «Десинке» имена спрашивает Windows.
/// </remarks>
public sealed class SystemDnsCheckTests
{
    private static DnsWire.Answer Answer(int code, params string[] addresses) =>
        new(code, addresses.Select(IPAddress.Parse).ToList(), []);

    [Fact]
    public void No_such_name_on_a_name_that_exists_is_forged() =>
        Assert.True(SystemDnsCheck.LooksForged(Answer(3)));

    [Fact]
    public void An_empty_answer_is_forged() =>
        Assert.True(SystemDnsCheck.LooksForged(Answer(0)));

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.1")]
    [InlineData("10.10.34.35")]
    public void A_stub_address_is_forged(string address) =>
        Assert.True(SystemDnsCheck.LooksForged(Answer(0, address)));

    [Fact]
    public void Real_addresses_are_honest() =>
        Assert.False(SystemDnsCheck.LooksForged(Answer(0, "142.250.74.46", "173.194.222.100")));

    /// <summary>SERVFAIL и REFUSED даёт и просто сломанный резолвер — не повод звать его цензором.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void A_server_failure_is_not_called_forgery(int code) =>
        Assert.False(SystemDnsCheck.LooksForged(Answer(code)));

    [Fact]
    public void Applies_only_when_windows_resolves_names()
    {
        static AppSettings Desync(DnsRoute via, string? preset = "Universal V12 Lite") =>
            new AppSettings { PresetName = preset, DnsVia = via }.With(new EngineChoice { Desync = true, Tunnel = false });

        Assert.True(SystemDnsCheck.Applies(Desync(DnsRoute.Auto)));
        Assert.True(SystemDnsCheck.Applies(Desync(DnsRoute.Direct)));
        Assert.False(SystemDnsCheck.Applies(Desync(DnsRoute.Tunnel)));
        Assert.False(SystemDnsCheck.Applies(Desync(DnsRoute.Auto, preset: null)));
    }

    [Fact]
    public void The_advice_names_the_resolver_and_the_names()
    {
        var text = SystemDnsCheck.Advice(new(SystemDnsKind.Forged, "192.168.1.1", ["www.youtube.com", "rutracker.org"]));

        Assert.Contains("192.168.1.1", text);
        Assert.Contains("www.youtube.com, rutracker.org", text);
        Assert.Contains("«через туннель»", text);
    }

    [Fact]
    public void FindLeadingIpV6Resolver_detects_global_ipv6_ahead_of_ipv4()
    {
        // Сценарий Mathias Duke (13.12): 2400:3200::1 стоит перед 1.1.1.1.
        Assert.Equal("2400:3200::1", SystemDnsCheck.FindLeadingIpV6Resolver(
            ["2400:3200::1/128", "2400:3200:baba::1/128", "1.1.1.1/32", "1.0.0.1/32"]));

        // Заглушки Windows и link-local пропускаются; IPv4 впереди — не жалуемся.
        Assert.Equal("2400:3200::1", SystemDnsCheck.FindLeadingIpV6Resolver(
            ["fec0:0:0:ffff::1/128", "fe80::1/128", "2400:3200::1/128", "1.1.1.1/32"]));
        Assert.Null(SystemDnsCheck.FindLeadingIpV6Resolver(["1.1.1.1/32", "2400:3200::1/128"]));
        Assert.Null(SystemDnsCheck.FindLeadingIpV6Resolver(["fec0:0:0:ffff::1/128", "fe80::1/128", "1.1.1.1/32"]));
    }

    [Fact]
    public void Doctor_FormatSystemDns_adds_warning_when_leading_ipv6_is_dead()
    {
        var lines = NetZapret.Supervisor.Doctor.FormatSystemDns(
            new SystemDnsVerdict(SystemDnsKind.Honest, "1.1.1.1", [], DeadIpV6Resolver: "2400:3200::1"));

        Assert.Equal(2, lines.Count);
        Assert.Equal(NetZapret.Supervisor.DoctorLevel.Ok, lines[0].Level);
        Assert.Equal(NetZapret.Supervisor.DoctorLevel.Warn, lines[1].Level);
        Assert.Contains("2400:3200::1", lines[1].Text);
    }

    [Fact]
    public void Evaluate_detects_silent_drop_when_all_probes_timeout_and_control_is_alive()
    {
        var timedOut = SystemDnsCheck.Probes
            .Select(name => (name, (DnsWire.Answer?)null))
            .ToList();

        // Резолвер молчит на закрытые домены, но отвечает на контрольные (Таттелеком, NZ-511935).
        var dropped = SystemDnsCheck.Evaluate("192.168.31.1", timedOut, controlAlive: true);
        Assert.Equal(SystemDnsKind.Forged, dropped.Kind);
        Assert.True(dropped.SilentDrop);
        Assert.Equal(SystemDnsCheck.Probes, dropped.Names);

        var advice = SystemDnsCheck.Advice(dropped);
        Assert.Contains("192.168.31.1", advice);
        Assert.Contains("таймаутом", advice);
        Assert.Contains("«через туннель»", advice);

        // Если и контрольные молчат — резолвер просто недоступен, а не обязательно цензурный.
        var unknown = SystemDnsCheck.Evaluate("192.168.31.1", timedOut, controlAlive: false);
        Assert.Equal(SystemDnsKind.Unknown, unknown.Kind);
    }

    [Fact]
    public void Evaluate_detects_shared_public_ip_stub_across_unrelated_probes()
    {
        // Интерсвязь (NZ-0D843B): публичный IP-заглушка на rutracker.org и www.instagram.com.
        var results = new (string Name, DnsWire.Answer? Answer)[]
        {
            ("www.youtube.com", Answer(0, "142.251.13.93")),
            ("rutracker.org", Answer(0, "78.29.1.40")),
            ("www.instagram.com", Answer(0, "78.29.1.40")),
        };

        var verdict = SystemDnsCheck.Evaluate("64.6.64.6", results, controlAlive: true);
        Assert.Equal(SystemDnsKind.Forged, verdict.Kind);
        Assert.True(verdict.SharedStub);
        Assert.Equal(["rutracker.org", "www.instagram.com"], verdict.Names);

        var advice = SystemDnsCheck.Advice(verdict);
        Assert.Contains("64.6.64.6", advice);
        Assert.Contains("адрес-заглушку", advice);
        Assert.Contains("«через туннель»", advice);

        // Разные публичные IP у всех трёх доменов — честный резолвер.
        var honest = SystemDnsCheck.Evaluate(
            "1.1.1.1",
            [
                ("www.youtube.com", Answer(0, "142.251.13.93")),
                ("rutracker.org", Answer(0, "104.21.32.39")),
                ("www.instagram.com", Answer(0, "157.240.205.174")),
            ],
            controlAlive: true);
        Assert.Equal(SystemDnsKind.Honest, honest.Kind);
        Assert.False(honest.SharedStub);
    }

    [Fact]
    public void Doctor_FormatSystemDns_warns_when_fresh_survey_marks_resolver_udp_spoofed()
    {
        var now = new DateTime(2026, 12, 14, 23, 7, 0);
        var freshVerdicts = new Dictionary<string, ResolverVerdict>
        {
            ["64.6.64.6"] = new(ResolverVerdictKind.UdpSpoofed, "5/5", now.AddMinutes(-33)),
            ["8.8.4.4"] = new(ResolverVerdictKind.UdpSpoofed, "5/5", now.AddHours(-2)),
        };

        // Прямой ключ (VeriSign 64.6.64.6 из отчёта NZ-0D843B).
        var lines = NetZapret.Supervisor.Doctor.FormatSystemDns(
            new SystemDnsVerdict(SystemDnsKind.Honest, "64.6.64.6", []),
            freshVerdicts,
            now);
        Assert.Single(lines);
        Assert.Equal(NetZapret.Supervisor.DoctorLevel.Warn, lines[0].Level);
        Assert.Contains("64.6.64.6", lines[0].Text);
        Assert.Contains("5/5", lines[0].Text);

        // Альтернативный UDP-адрес того же провайдера (8.8.8.8 -> ключ 8.8.4.4).
        var googleLines = NetZapret.Supervisor.Doctor.FormatSystemDns(
            new SystemDnsVerdict(SystemDnsKind.Honest, "8.8.8.8", []),
            freshVerdicts,
            now);
        Assert.Single(googleLines);
        Assert.Equal(NetZapret.Supervisor.DoctorLevel.Warn, googleLines[0].Level);

        // Устаревший вердикт (> 7 дней) не перебивает живую честную пробу.
        var stale = new Dictionary<string, ResolverVerdict>
        {
            ["64.6.64.6"] = new(ResolverVerdictKind.UdpSpoofed, "5/5", now.AddDays(-8)),
        };
        var okLines = NetZapret.Supervisor.Doctor.FormatSystemDns(
            new SystemDnsVerdict(SystemDnsKind.Honest, "64.6.64.6", []),
            stale,
            now);
        Assert.Single(okLines);
        Assert.Equal(NetZapret.Supervisor.DoctorLevel.Ok, okLines[0].Level);
    }
}
