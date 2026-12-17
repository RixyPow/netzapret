using NetZapret.Core.Rules;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Миграция старых настроек DNS (<see cref="DnsRoute"/>) в модель Split-DNS,
/// сохранение дефолтных резолверов и валидация именованных профилей DNS.
/// </summary>
public sealed class DnsSettingsMigrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nz-dns-migration-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("Auto", DnsMode.Split, false)]
    [InlineData("Direct", DnsMode.Direct, false)]
    [InlineData("Tunnel", DnsMode.Tunnel, true)]
    public void Legacy_DnsVia_migrates_without_breaking_existing_configs(string legacyVia, DnsMode expectedMode, bool expectedDesyncEngine)
    {
        var path = Path.Combine(_dir, "netzapret.json");
        File.WriteAllText(path, $$"""{ "DnsVia": "{{legacyVia}}", "PresetName": "Universal V14 Lite" }""");

        var loaded = AppSettings.Load(path);

        Assert.Equal(expectedMode, loaded.EffectiveDnsMode);
        Assert.Equal(expectedDesyncEngine, loaded.EffectiveDnsEngineInDesync);
        Assert.Equal(AppSettings.GoogleDns, loaded.DnsServer);
        Assert.Equal(AppSettings.GoogleDns, loaded.EffectiveDirectDnsServer);
        Assert.Equal(AppSettings.GoogleDns, loaded.EffectiveTunnelDnsServer);
        Assert.False(loaded.AllowPlaintextTcpFallback);
        Assert.True(loaded.AutoDesyncDirectDoh);
        Assert.Equal(DesyncDnsRoute.Direct, loaded.DesyncDnsVia);
    }

    [Fact]
    public void Defaults_keep_original_NetZapret_resolver_and_disable_plaintext_tcp_fallback()
    {
        var fresh = AppSettings.Fresh;

        Assert.Equal(AppSettings.GoogleDns, fresh.DnsServer);
        Assert.Equal(AppSettings.GoogleDns, fresh.EffectiveDirectDnsServer);
        Assert.Equal(AppSettings.GoogleDns, fresh.EffectiveTunnelDnsServer);
        Assert.Equal(DnsMode.Split, fresh.EffectiveDnsMode);
        Assert.Equal(DesyncDnsRoute.Direct, fresh.DesyncDnsVia);
        Assert.False(fresh.AllowPlaintextTcpFallback);
        Assert.True(fresh.AutoDesyncDirectDoh);
        Assert.True(fresh.UseRouterForLocalZones);
    }

    [Fact]
    public void Explicit_DnsEngineInDesync_is_decoupled_from_DnsMode_and_controls_DnsLeakGuardActive()
    {
        var baseDesync = new AppSettings { PresetName = "Universal V14 Lite", DnsLeakGuard = true }
            .With(new EngineChoice { Desync = true, Tunnel = false });

        var enabled = baseDesync.WithDnsMode(DnsMode.Direct) with { DnsEngineInDesync = true };
        Assert.True(enabled.NeedsDnsEngine);
        Assert.True(enabled.DnsLeakGuardActive);

        var disabled = baseDesync.WithDnsMode(DnsMode.Tunnel) with { DnsEngineInDesync = false };
        Assert.False(disabled.NeedsDnsEngine);
        Assert.False(disabled.DnsLeakGuardActive);
    }

    [Fact]
    public void Separate_direct_and_tunnel_resolvers_and_profiles_round_trip()
    {
        var path = Path.Combine(_dir, "netzapret.json");

        var saved = AppSettings.Fresh.WithDnsMode(DnsMode.Split) with
        {
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
            DesyncDnsVia = DesyncDnsRoute.Tunnel,
            AllowPlaintextTcpFallback = false,
            AutoDesyncDirectDoh = true,
            DnsProfiles =
            [
                new DnsProfile
                {
                    Id = "quad9-tunnel",
                    Name = "Quad9 через VPN",
                    Server = "9.9.9.9",
                    Type = "https",
                    ServerName = "dns.quad9.net",
                    ViaTunnel = true,
                },
            ],
        };

        saved.Save(path);
        var loaded = AppSettings.Load(path);

        Assert.Equal(DnsMode.Split, loaded.EffectiveDnsMode);
        Assert.Equal("77.88.8.8", loaded.EffectiveDirectDnsServer);
        Assert.Equal("1.1.1.1", loaded.EffectiveTunnelDnsServer);
        Assert.Equal(DesyncDnsRoute.Tunnel, loaded.DesyncDnsVia);
        Assert.Single(loaded.DnsProfiles);
        Assert.Equal("quad9-tunnel", loaded.DnsProfiles[0].Id);
        Assert.True(loaded.DnsProfiles[0].ViaTunnel);
    }

    [Fact]
    public void Profile_validation_rejects_reserved_and_invalid_ids()
    {
        Assert.False(DnsProfiles.TryNormalize(new DnsProfile { Id = "direct", Name = "Direct", Server = "1.1.1.1" }, out _, out _));
        Assert.False(DnsProfiles.TryNormalize(new DnsProfile { Id = "bad id!", Name = "Bad", Server = "1.1.1.1" }, out _, out _));
        Assert.False(DnsProfiles.TryNormalize(new DnsProfile { Id = "test", Name = "Bad", Server = "not a host" }, out _, out _));

        Assert.True(DnsProfiles.TryNormalize(
            new DnsProfile { Id = "Yandex-DoH", Name = "Яндекс", Server = "77.88.8.8", Path = "dns-query" },
            out var ok,
            out var err));
        Assert.Null(err);
        Assert.NotNull(ok);
        Assert.Equal("yandex-doh", ok!.Id);
        Assert.Equal("/dns-query", ok.Path);
    }
}
