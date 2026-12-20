using NetZapret.Core.Rules;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class RouteShadowingTests
{
    private static RuleSet MakeRuleSet(params RoutingRule[] rules) => new()
    {
        DefaultMode = RoutingMode.Direct,
        Rules = rules,
    };

    private static RoutingRule DomainRule(
        string value,
        RoutingMode mode,
        int ordinal,
        string? dns = null,
        string? server = null,
        string? recipe = null,
        RuleSource source = RuleSource.User) =>
        new()
        {
            Match = MatchKind.Domain,
            Value = value,
            Mode = mode,
            Ordinal = ordinal,
            Dns = dns,
            Server = server,
            Recipe = recipe,
            Source = source,
        };

    private static RoutingRule OwnListRule(
        string name,
        string[] domains,
        RoutingMode mode,
        int ordinal,
        string? dns = null,
        string? server = null,
        string? recipe = null)
    {
        var rule = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = OwnLists.PathFor(name),
            Mode = mode,
            Ordinal = ordinal,
            Dns = dns,
            Server = server,
            Recipe = recipe,
            Source = RuleSource.User,
        };
        rule.LoadHostList(domains);
        return rule;
    }

    private static RoutingRule CatalogListRule(
        string listPath,
        string[] domains,
        RoutingMode mode,
        int ordinal,
        RuleSource source = RuleSource.User)
    {
        var rule = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = listPath,
            Mode = mode,
            Ordinal = ordinal,
            Source = source,
        };
        rule.LoadHostList(domains);
        return rule;
    }

    [Fact]
    public void Detects_subdomain_shadowed_by_parent_with_different_mode()
    {
        var rules = MakeRuleSet(
            DomainRule("*.osu.ppy.sh", RoutingMode.Proxy, 0),
            DomainRule("*.bm1.osu.ppy.sh", RoutingMode.Direct, 1));

        var report = RouteShadowing.Analyze(rules);

        Assert.True(report.HasConflicts);
        Assert.True(report.CanAutoFix);
        var conflict = Assert.Single(report.Conflicts);
        Assert.Equal(RouteShadowKind.Subdomain, conflict.Kind);
        Assert.Equal(2, conflict.ShadowedPosition);
        Assert.Equal(1, conflict.BlockerPosition);
        Assert.Equal("bm1.osu.ppy.sh", conflict.SampleDomain);
        Assert.Equal("osu.ppy.sh", conflict.BlockerDomain);
        Assert.True(conflict.SameTier);
        Assert.True(conflict.CanAutoFix);
    }

    [Fact]
    public void Detects_subdomain_shadowed_when_mode_is_same_but_dns_differs()
    {
        var rules = MakeRuleSet(
            DomainRule("*.example.com", RoutingMode.Direct, 0, dns: "direct"),
            DomainRule("*.api.example.com", RoutingMode.Direct, 1, dns: "tunnel"));

        var report = RouteShadowing.Analyze(rules);

        var conflict = Assert.Single(report.Conflicts);
        Assert.Equal(RouteShadowKind.Subdomain, conflict.Kind);
        Assert.True(conflict.CanAutoFix);
    }

    [Fact]
    public void Ignores_subdomain_when_mode_dns_server_and_recipe_match()
    {
        var rules = MakeRuleSet(
            DomainRule("*.example.com", RoutingMode.Direct, 0, dns: "direct"),
            DomainRule("*.api.example.com", RoutingMode.Direct, 1, dns: "direct"));

        var report = RouteShadowing.Analyze(rules);

        Assert.False(report.HasConflicts);
        Assert.Empty(report.Cycles);
    }

    [Fact]
    public void Detects_exact_under_wildcard_and_exact_overlap()
    {
        var exactUnderWildcard = MakeRuleSet(
            DomainRule("*.example.com", RoutingMode.Proxy, 0),
            DomainRule("example.com", RoutingMode.Direct, 1));

        var r1 = RouteShadowing.Analyze(exactUnderWildcard);
        var c1 = Assert.Single(r1.Conflicts);
        Assert.Equal(RouteShadowKind.ExactUnderWildcard, c1.Kind);
        Assert.True(c1.CanAutoFix);

        var exactOverlap = MakeRuleSet(
            OwnListRule("list-a", ["example.com"], RoutingMode.Proxy, 0),
            OwnListRule("list-b", ["example.com"], RoutingMode.Direct, 1));

        var r2 = RouteShadowing.Analyze(exactOverlap);
        var c2 = Assert.Single(r2.Conflicts);
        Assert.Equal(RouteShadowKind.ExactOverlap, c2.Kind);
        Assert.False(c2.CanAutoFix);
    }

    [Fact]
    public void Marks_cross_tier_shadowing_as_non_autofixable()
    {
        var rules = MakeRuleSet(
            DomainRule("*.discord.com", RoutingMode.Proxy, 0),
            CatalogListRule("config/lists/discord.txt", ["cdn.discord.com"], RoutingMode.Desync, 1));

        var report = RouteShadowing.Analyze(rules);

        var conflict = Assert.Single(report.Conflicts);
        Assert.False(conflict.SameTier);
        Assert.False(conflict.CanAutoFix);
    }

    [Fact]
    public void Ignores_own_domain_override_over_catalog_and_catalog_to_catalog_exact_overlaps()
    {
        var rules = MakeRuleSet(
            DomainRule("*.instagram.com", RoutingMode.Proxy, 0),
            CatalogListRule("config/lists/youtube.txt", ["ggpht.com"], RoutingMode.Desync, 1),
            CatalogListRule("config/lists/google.txt", ["ggpht.com"], RoutingMode.Direct, 2),
            CatalogListRule("config/lists/instagram.txt", ["instagram.com"], RoutingMode.Desync, 3));

        var report = RouteShadowing.Analyze(rules);

        Assert.False(report.HasConflicts);
        Assert.Empty(report.Cycles);
    }

    [Fact]
    public void Excludes_bulk_lists_and_fallback_as_shadowed_targets()
    {
        var rules = MakeRuleSet(
            DomainRule("*.example.com", RoutingMode.Proxy, 0),
            CatalogListRule("config/lists/russia-blacklist.txt", ["sub.example.com"], RoutingMode.Desync, 1, RuleSource.Base),
            DomainRule("*.sub.example.com", RoutingMode.Direct, 2, source: RuleSource.Fallback));

        var report = RouteShadowing.Analyze(rules);

        Assert.False(report.HasConflicts);
    }

    [Fact]
    public void FixOrder_lifts_specific_rules_preserves_unrelated_order_and_is_idempotent()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-shadow-fix-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var file = UserRulesFile.Load(rulesPath);
            file.Set(MatchKind.Domain, "*.unrelated-first.org", RoutingMode.Direct);
            file.Set(MatchKind.Domain, "*.osu.ppy.sh", RoutingMode.Proxy);
            file.Set(MatchKind.Process, "game.exe", RoutingMode.Desync);
            file.Set(MatchKind.Domain, "*.unrelated-mid.org", RoutingMode.Direct);
            file.Set(MatchKind.Domain, "*.bm1.osu.ppy.sh", RoutingMode.Direct);
            file.Set(MatchKind.Ip, "203.0.113.0/24", RoutingMode.Proxy);
            file.Set(MatchKind.Domain, "*.unrelated-last.org", RoutingMode.Direct);

            var ruleSet = new RuleSet
            {
                DefaultMode = RoutingMode.Direct,
                Rules = file.Entries.Select((e, i) => new RoutingRule
                {
                    Match = e.Match,
                    Value = e.Value,
                    Mode = e.Mode,
                    Ordinal = i,
                    Source = RuleSource.User,
                }).ToList(),
            };

            var res = RouteShadowing.FixOrder(file, ruleSet);

            Assert.True(res.MovedCount > 0);
            Assert.Empty(res.RemainingConflicts);
            Assert.Empty(res.Cycles);

            var values = file.Entries.Select(e => e.Value).ToList();
            Assert.True(values.IndexOf("*.bm1.osu.ppy.sh") < values.IndexOf("*.osu.ppy.sh"));
            Assert.True(values.IndexOf("*.unrelated-first.org") < values.IndexOf("*.unrelated-mid.org"));
            Assert.True(values.IndexOf("*.unrelated-mid.org") < values.IndexOf("*.unrelated-last.org"));
            // Процессы и IP остались строго на своих индексах.
            Assert.Equal("game.exe", values[2]);
            Assert.Equal("203.0.113.0/24", values[5]);

            // Повторный вызов идемпотентен.
            var rebuilt = new RuleSet
            {
                DefaultMode = RoutingMode.Direct,
                Rules = file.Entries.Select((e, i) => new RoutingRule
                {
                    Match = e.Match,
                    Value = e.Value,
                    Mode = e.Mode,
                    Ordinal = i,
                    Source = RuleSource.User,
                }).ToList(),
            };
            var second = RouteShadowing.FixOrder(file, rebuilt);
            Assert.Equal(0, second.MovedCount);
            Assert.Empty(second.RemainingConflicts);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Detects_mutual_cycle_between_two_hostlists_and_fixes_non_cycle_rules_without_looping()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-shadow-cycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var file = UserRulesFile.Load(rulesPath);
            var listA = OwnLists.PathFor("list-a");
            var listB = OwnLists.PathFor("list-b");

            file.Set(MatchKind.HostList, listA, RoutingMode.Proxy);
            file.Set(MatchKind.HostList, listB, RoutingMode.Direct);
            file.Set(MatchKind.Domain, "*.parent.test", RoutingMode.Proxy);
            file.Set(MatchKind.Domain, "*.sub.parent.test", RoutingMode.Direct);

            var ruleSet = MakeRuleSet(
                OwnListRule("list-a", ["osu.ppy.sh", "sub.example.com"], RoutingMode.Proxy, 0),
                OwnListRule("list-b", ["bm1.osu.ppy.sh", "example.com"], RoutingMode.Direct, 1),
                DomainRule("*.parent.test", RoutingMode.Proxy, 2),
                DomainRule("*.sub.parent.test", RoutingMode.Direct, 3));

            var report = RouteShadowing.Analyze(ruleSet, file.Entries);
            Assert.NotEmpty(report.Cycles);
            Assert.Contains(report.Cycles, c => c.Kind == RouteShadowKind.MutualCycle && !c.CanAutoFix);

            var fix = RouteShadowing.FixOrder(file, ruleSet);

            // Цикл остался нетронутым и сообщён, но нециклическая пара sub.parent.test / parent.test починилась!
            Assert.True(fix.MovedCount > 0);
            Assert.NotEmpty(fix.Cycles);

            var values = file.Entries.Select(e => e.Value).ToList();
            Assert.Equal(listA, values[0]);
            Assert.Equal(listB, values[1]);
            Assert.True(values.IndexOf("*.sub.parent.test") < values.IndexOf("*.parent.test"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void UserRulesFile_prepend_inserts_new_at_top_and_keeps_existing_in_place()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-prepend-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var file = UserRulesFile.Load(Path.Combine(dir, "rules.user.yaml"));
            file.Set(MatchKind.Domain, "*.first.example", RoutingMode.Direct);
            file.Set(MatchKind.Domain, "*.second.example", RoutingMode.Proxy);

            // Новое правило с prepend: true встаёт на индекс 0.
            file.Set(MatchKind.Domain, "*.top.example", RoutingMode.Desync, prepend: true);
            Assert.Equal("*.top.example", file.Entries[0].Value);
            Assert.Equal("*.first.example", file.Entries[1].Value);
            Assert.Equal("*.second.example", file.Entries[2].Value);

            // Повторная запись существующего правила с prepend: true обновляет его НА МЕСТЕ.
            file.Set(MatchKind.Domain, "*.second.example", RoutingMode.Direct, prepend: true);
            Assert.Equal("*.top.example", file.Entries[0].Value);
            Assert.Equal("*.first.example", file.Entries[1].Value);
            Assert.Equal("*.second.example", file.Entries[2].Value);
            Assert.Equal(RoutingMode.Direct, file.Entries[2].Mode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RouteListInput_write_prepend_orders_subdomains_before_parent_and_keeps_dns()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-list-prepend-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var file = UserRulesFile.Load(Path.Combine(dir, "rules.user.yaml"));
            file.Set(MatchKind.Domain, "*.existing.example", RoutingMode.Direct);

            var plan = RouteListInput.Plan("osu.ppy.sh\nbm1.osu.ppy.sh\n203.0.113.0/24", engine: null, file.Entries, RoutingMode.Direct, toSite: false);
            RouteListInput.Write(plan, RoutingMode.Direct, file, prepend: true, dns: "direct:1.1.1.1");

            // В начале файла: сначала поддомен, потом родитель, потом подсеть, и только затем прежнее правило.
            Assert.Equal("*.bm1.osu.ppy.sh", file.Entries[0].Value);
            Assert.Equal("direct:1.1.1.1", file.Entries[0].Dns);
            Assert.Equal("*.osu.ppy.sh", file.Entries[1].Value);
            Assert.Equal("direct:1.1.1.1", file.Entries[1].Dns);
            Assert.Equal("203.0.113.0/24", file.Entries[2].Value);
            Assert.Null(file.Entries[2].Dns);
            Assert.Equal("*.existing.example", file.Entries[3].Value);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RouteListInput_suggests_unique_name_and_writes_or_appends_hostlist()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-hostlist-add-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var plan = RouteListInput.Plan("osu.ppy.sh\nbm1.osu.ppy.sh\n203.0.113.0/24", engine: null, [], RoutingMode.Proxy, toSite: false);

            // Общий суффикс для osu.ppy.sh + bm1.osu.ppy.sh → osu.ppy.sh.
            var suggested = RouteListInput.SuggestListName(plan, root: dir);
            Assert.Equal("osu.ppy.sh", suggested);

            // Имя из импортированного .txt файла имеет приоритет.
            Assert.Equal("epic-games", RouteListInput.SuggestListName(plan, folder: "Игры", sourceFileName: "Epic Games.txt", root: dir));

            var file = UserRulesFile.Load(Path.Combine(dir, "rules.user.yaml"));
            file.Set(MatchKind.Domain, "*.existing.example", RoutingMode.Direct);

            var created = RouteListInput.WriteAsHostList(plan, suggested, RoutingMode.Proxy, file, dns: "tunnel", prepend: true, root: dir);
            Assert.NotNull(created);
            Assert.False(created!.AppendedToExisting);
            Assert.Equal(3, created.AddedEntries);
            Assert.Equal(OwnLists.PathFor("osu.ppy.sh"), created.Path);

            // Новое правило списка встало на индекс 0 с выбранным DNS.
            Assert.Equal(MatchKind.HostList, file.Entries[0].Match);
            Assert.Equal(created.Path, file.Entries[0].Value);
            Assert.Equal(RoutingMode.Proxy, file.Entries[0].Mode);
            Assert.Equal("tunnel", file.Entries[0].Dns);

            // Повторный SuggestListName для того же плана подбирает свободный суффикс -2.
            Assert.Equal("osu.ppy.sh-2", RouteListInput.SuggestListName(plan, root: dir));

            // Допись в существующий список не плодит дубли и добавляет только новое.
            var plan2 = RouteListInput.Plan("bm1.osu.ppy.sh\nbm2.osu.ppy.sh", engine: null, [], RoutingMode.Proxy, toSite: false);
            var appended = RouteListInput.WriteAsHostList(plan2, suggested, RoutingMode.Proxy, file, dns: "tunnel", prepend: true, root: dir);
            Assert.NotNull(appended);
            Assert.True(appended!.AppendedToExisting);
            Assert.Equal(1, appended.AddedEntries);

            var lines = OwnLists.Names(created.Path, dir);
            Assert.Contains("osu.ppy.sh", lines);
            Assert.Contains("bm1.osu.ppy.sh", lines);
            Assert.Contains("bm2.osu.ppy.sh", lines);
            Assert.Contains("203.0.113.0/24", lines);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
