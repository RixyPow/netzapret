using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Kill switch (владелец 27.10): правила и раскладка структур WFP.
/// </summary>
/// <remarks>
/// Ставить фильтры тест не смеет — без прав администратора не выйдет, а с ними
/// (CI) запер бы сеть машины. Пробный прогон отменяет транзакцию и сеть не трогает.
/// </remarks>
public sealed class KillSwitchTests
{
    private static readonly IPAddress TunV4 = IPAddress.Parse("172.19.0.1");
    private static readonly IPAddress TunV6 = IPAddress.Parse("fdfe:dcba:9876::1");

    private static IReadOnlyList<KillSwitchRule> Plan(IPAddress? v6 = null) =>
        KillSwitch.Plan([@"C:\NZ\exe\sing-box.exe", @"C:\NZ\NetZapret.exe"], TunV4, v6 ?? TunV6);

    /// <summary>Раскладка как в заголовках Windows SDK (x64): ошибись она — WFP получил бы мусор.</summary>
    [Fact]
    public void Native_structures_have_the_sizes_of_the_sdk()
    {
        Assert.Equal(16, Marshal.SizeOf<KillSwitch.Native.ByteBlob>());
        Assert.Equal(16, Marshal.SizeOf<KillSwitch.Native.Value>());
        Assert.Equal(40, Marshal.SizeOf<KillSwitch.Native.FilterCondition>());
        Assert.Equal(72, Marshal.SizeOf<KillSwitch.Native.Session>());
        Assert.Equal(72, Marshal.SizeOf<KillSwitch.Native.SubLayer>());
        Assert.Equal(200, Marshal.SizeOf<KillSwitch.Native.Filter>());

        Assert.Equal(96, (int)Marshal.OffsetOf<KillSwitch.Native.Filter>(nameof(KillSwitch.Native.Filter.Weight)));
        Assert.Equal(128, (int)Marshal.OffsetOf<KillSwitch.Native.Filter>(nameof(KillSwitch.Native.Filter.Action)));
        Assert.Equal(152, (int)Marshal.OffsetOf<KillSwitch.Native.Filter>(nameof(KillSwitch.Native.Filter.Context)));
        Assert.Equal(184, (int)Marshal.OffsetOf<KillSwitch.Native.Filter>(nameof(KillSwitch.Native.Filter.EffectiveWeight)));
    }

    [Fact]
    public void Everything_else_is_blocked_with_the_lowest_weight_on_both_families()
    {
        var rules = Plan();

        foreach (bool v6 in new[] { false, true })
        {
            var family = rules.Where(r => r.V6 == v6).ToList();
            var catchAll = Assert.Single(family, r => r.Condition is null);

            Assert.False(catchAll.Permit);
            Assert.Equal(0, catchAll.Weight);
            Assert.All(family.Where(r => r != catchAll), r => Assert.True(r.Weight > 0));
        }
    }

    [Fact]
    public void The_tunnel_the_engine_and_loopback_outrank_the_dns_block_and_the_dns_block_outranks_the_lan()
    {
        var rules = Plan().Where(r => !r.V6).ToList();

        byte Weight<T>() where T : KillSwitchCondition => rules.First(r => r.Condition is T).Weight;

        var dns = rules.Single(r => r.Condition is KillSwitchCondition.RemotePort { Port: 53 });
        Assert.False(dns.Permit);

        Assert.True(Weight<KillSwitchCondition.LocalAddress>() > dns.Weight);
        Assert.True(Weight<KillSwitchCondition.App>() > dns.Weight);
        Assert.True(Weight<KillSwitchCondition.Loopback>() > dns.Weight);
        Assert.True(Weight<KillSwitchCondition.RemoteAddress>() < dns.Weight);

        var tunnel = Assert.IsType<KillSwitchCondition.LocalAddress>(rules.Single(r => r.Condition is KillSwitchCondition.LocalAddress).Condition);
        Assert.Equal(TunV4, tunnel.Address);
        Assert.Equal(32, tunnel.Prefix);

        Assert.Equal(2, rules.Count(r => r.Condition is KillSwitchCondition.App && r.Permit));
    }

    [Fact]
    public void Without_ipv6_on_the_tun_ipv6_is_still_blocked_but_has_no_tunnel_permit()
    {
        var rules = KillSwitch.Plan([@"C:\NZ\exe\sing-box.exe"], TunV4, null);
        var v6 = rules.Where(r => r.V6).ToList();

        Assert.DoesNotContain(v6, r => r.Condition is KillSwitchCondition.LocalAddress);
        Assert.Contains(v6, r => r.Condition is null && !r.Permit);
    }

    [Theory]
    [InlineData(true, false, true, true)]    // «Туннель»
    [InlineData(true, true, false, false)]   // «Гибрид»
    [InlineData(false, true, false, false)]  // «Десинк»
    [InlineData(true, false, false, false)]  // «Туннель», kill switch выключен
    public void It_is_active_only_in_tunnel_mode_when_switched_on(bool tunnel, bool desync, bool killSwitch, bool active)
    {
        var settings = new AppSettings { TunnelEnabled = tunnel, DesyncEnabled = desync, KillSwitch = killSwitch };

        Assert.Equal(active, settings.KillSwitchActive);
    }

    [Fact]
    public void Dns_guard_blocks_only_port_53_and_leaves_all_other_traffic_untouched()
    {
        var rules = KillSwitch.PlanDns([@"C:\NZ\exe\sing-box.exe", @"C:\NZ\NetZapret.exe"], TunV4, TunV6);

        foreach (bool v6 in new[] { false, true })
        {
            var family = rules.Where(r => r.V6 == v6).ToList();

            // Общего запрета и правил по подсетям LAN здесь быть не должно: в «Гибриде»
            // и «Десинке» весь трафик, кроме порта 53, обязан проходить свободно.
            Assert.DoesNotContain(family, r => r.Condition is null);
            Assert.DoesNotContain(family, r => r.Condition is KillSwitchCondition.RemoteAddress);

            var dns = Assert.Single(family, r => !r.Permit);
            Assert.Equal(new KillSwitchCondition.RemotePort(53), dns.Condition);

            Assert.All(family.Where(r => r.Permit), r => Assert.True(r.Weight > dns.Weight));
        }
    }

    [Theory]
    [InlineData(true, false, DnsRoute.Auto, true, true)]     // «Туннель»
    [InlineData(true, true, DnsRoute.Auto, true, true)]      // «Гибрид» (при наличии выхода)
    [InlineData(false, true, DnsRoute.Auto, true, false)]    // «Десинк» без DNS-движка
    [InlineData(false, true, DnsRoute.Tunnel, true, true)]   // «Десинк» с DNS через движок
    [InlineData(true, true, DnsRoute.Auto, false, false)]    // защита выключена человеком
    public void Dns_guard_is_active_whenever_the_engine_handles_dns(bool tunnel, bool desync, DnsRoute via, bool guard, bool active)
    {
        var settings = new AppSettings
        {
            TunnelEnabled = tunnel,
            DesyncEnabled = desync,
            SubscriptionUrl = "https://example.invalid/sub",
            DnsVia = via,
            DnsLeakGuard = guard,
        };

        Assert.Equal(active, settings.DnsLeakGuardActive);
    }

    /// <summary>
    /// Пробный прогон через сам WFP: с правами администратора (CI) Windows обязана
    /// принять все правила; без них — отказ на входе, и проверять нечем.
    /// </summary>
    [Fact]
    public void Windows_accepts_the_rules_in_a_transaction_that_is_then_aborted()
    {
        // Пробная транзакция WFP (fwpuclnt.dll) работает только на Windows.
        if (!OperatingSystem.IsWindows())
            return;

        var self = Environment.ProcessPath!;
        var rules = KillSwitch.Plan([self], TunV4, TunV6);
        var dnsRules = KillSwitch.PlanDns([self], TunV4, TunV6);

        // С правами администратора отказ — поломка правил: тест обязан пройти
        // без исключения. Без них WFP отказывает на начале транзакции (код 5,
        // замер 27.10), и проверять нечем.
        if (IsAdministrator())
        {
            KillSwitch.DryRun(rules);
            KillSwitch.DryRun(dnsRules);
            return;
        }

        var denied = Assert.Throws<InvalidOperationException>(() => KillSwitch.DryRun(rules));
        Assert.Contains("0x00000005", denied.Message);
    }

    [Fact]
    public void Downcase_app_id_blob_returns_null_when_already_lowercase()
    {
        var ascii = Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\netzapret\netzapret.exe" + "\0");
        Assert.Null(KillSwitch.DowncaseAppIdBlob(ascii));
    }

    [Fact]
    public void Downcase_app_id_blob_folds_uppercase_cyrillic_and_keeps_nul_terminator()
    {
        var raw = Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\Проги(Не удалять)\ДС\netzapret.exe" + "\0");
        var lowered = KillSwitch.DowncaseAppIdBlob(raw);

        Assert.NotNull(lowered);
        Assert.Equal(raw.Length, lowered.Length);
        Assert.Equal(@"\device\harddiskvolume3\проги(не удалять)\дс\netzapret.exe" + "\0", Encoding.Unicode.GetString(lowered));
    }

    [Fact]
    public void Resolve_app_id_blobs_adds_lowercased_variant_for_uppercase_cyrillic_path()
    {
        // FwpmGetAppIdFromFileName0 (WFP) доступен только на Windows.
        if (!OperatingSystem.IsWindows())
            return;

        var asciiExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var asciiBlobs = KillSwitch.ResolveAppIdBlobs(asciiExe);
        Assert.Single(asciiBlobs);

        var dir = Path.Combine(Path.GetTempPath(), $"NetZapret_Тест_ДС_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "NetZapret.exe");
        File.WriteAllBytes(exe, []);

        try
        {
            var blobs = KillSwitch.ResolveAppIdBlobs(exe);
            Assert.Equal(2, blobs.Count);

            var first = Encoding.Unicode.GetString(blobs[0]);
            var second = Encoding.Unicode.GetString(blobs[1]);

            Assert.EndsWith("\0", first);
            Assert.EndsWith("\0", second);
            Assert.Contains(@"\netzapret_тест_дс_", first, StringComparison.Ordinal);
            Assert.Equal(first.ToLowerInvariant(), first);
            Assert.Contains("Тест_ДС", second, StringComparison.Ordinal);

            if (IsAdministrator())
                KillSwitch.DryRun(KillSwitch.PlanDns([exe], TunV4, TunV6));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    private static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}
