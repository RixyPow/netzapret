namespace NetZapret.Core.Rules;

/// <summary>Итоги разового перевода маршрутов по программам в единую модель (<see cref="ProgramRoutesMigration"/>).</summary>
public sealed record ProgramMigrationResult(
    IReadOnlyList<string> MigratedBypass,
    IReadOnlyList<string> MigratedFolders,
    IReadOnlyList<string> KeptMixed)
{
    public bool AnyChanged => MigratedBypass.Count > 0 || MigratedFolders.Count > 0;
}

/// <summary>
/// Разовый перевод раздвоенных настроек программ (<see cref="AppSettings.TunnelBypassPrograms"/>
/// и папок <see cref="AppSettings.ProgramRoutes"/>) на единые правила по процессу
/// (<see cref="MatchKind.Process"/>, 17.12).
/// </summary>
/// <remarks>
/// <para>
/// С появлением в <c>winws2 v1.0.9</c> быстрого фильтра по процессам (<c>--applist</c>
/// поверх слоя <c>WinDivert SOCKET</c>) пути «напрямую» и «десинк» работают нативно
/// в обоих движках без списков доменов/подсетей и ETW, а «через VPN» в «Туннеле» —
/// нативно через <c>sing-box</c>.
/// </para>
/// <para>
/// Миграция бережёт ручную работу пользователя:
/// </para>
/// <list type="bullet">
/// <item><see cref="AppSettings.TunnelBypassPrograms"/> переносятся в <c>rules.user.yaml</c>
/// как <c>match: process, mode: direct</c> (защищая программу и от VPN, и от десинка).</item>
/// <item>Папки <see cref="AppSettings.ProgramRoutes"/>, где оба списка («Домены» и «Адреса»)
/// ведут в один и тот же путь (или один из списков выключен), сворачиваются в единое правило
/// <c>match: process</c> с сохранением рецепта и пула серверов; при <c>mode: proxy</c>
/// накопленные файлы <c>*.domains.txt</c> и <c>*.addresses.txt</c> на диске остаются, чтобы
/// выборочный захват в «Гибриде» сразу работал без повторного обучения.</item>
/// <item>Смешанные папки (например, домены «через VPN», а адреса «напрямую», или разные пулы)
/// не склеиваются насильно — остаются прежними двумя списками, чтобы не сломать разделение.</item>
/// </list>
/// </remarks>
public static class ProgramRoutesMigration
{
    public static ProgramMigrationResult MigrateOnce(
        string settingsPath,
        string rulesPath,
        string? root = null)
    {
        var settings = AppSettings.Load(settingsPath);

        if (settings.ProgramRoutesV2Migrated == true)
            return new ProgramMigrationResult([], [], []);

        var rules = UserRulesFile.Load(rulesPath);
        bool rulesChanged = false;

        var migratedBypass = new List<string>();
        var migratedFolders = new List<string>();
        var keptMixed = new List<string>();

        // 1. «Программы мимо VPN» → единое правило «напрямую» (process → direct).
        var bypassList = TunnelBypassPrograms.Clean(settings.TunnelBypassPrograms);
        foreach (var program in bypassList)
        {
            if (!HasProcessRule(rules, program))
            {
                rules.Set(MatchKind.Process, program, RoutingMode.Direct);
                MoveProcessToTop(rules, program);
                rulesChanged = true;
            }

            migratedBypass.Add(program);
        }

        // 2. Папки ProgramRoutes → сворачиваем однозначные, смешанные не трогаем.
        var keptProgramRoutes = new List<ProgramRoute>();

        foreach (var route in settings.ProgramRoutes)
        {
            var domainsPath = ProgramRoutes.DomainsPath(route.Program);
            var addressesPath = ProgramRoutes.AddressesPath(route.Program);

            var domainsEntry = FindHostList(rules, domainsPath);
            var addressesEntry = FindHostList(rules, addressesPath);

            bool hasDomainsActive = IsActive(domainsEntry);
            bool hasAddressesActive = IsActive(addressesEntry);

            // Уже создано правило по процессу (например, из TunnelBypassPrograms на шаге 1).
            if (HasProcessRule(rules, route.Program))
            {
                bool allOffOrDirect =
                    (!hasDomainsActive || domainsEntry!.Mode == RoutingMode.Direct)
                    && (!hasAddressesActive || addressesEntry!.Mode == RoutingMode.Direct);

                if (allOffOrDirect)
                {
                    if (RemovePair(rules, domainsPath, addressesPath))
                        rulesChanged = true;

                    // Оставляем запись ProgramRoute только если пользователь явно выключал AutoFill.
                    if (!route.AutoFill)
                        keptProgramRoutes.Add(route);
                }
                else
                {
                    // В папке были нетривиальные активные списки поверх исключения VPN — оставляем их.
                    keptProgramRoutes.Add(route);
                    keptMixed.Add(route.Program);
                }

                continue;
            }

            // Оба списка выключены или отсутствуют → единое выключенное правило по процессу.
            if (!hasDomainsActive && !hasAddressesActive)
            {
                rules.SetOff(MatchKind.Process, route.Program);
                MoveProcessToTop(rules, route.Program);
                RemovePair(rules, domainsPath, addressesPath);
                rulesChanged = true;
                migratedFolders.Add(route.Program);

                if (!route.AutoFill)
                    keptProgramRoutes.Add(route);

                continue;
            }

            // Проверяем, однозначен ли активный путь у пары списков.
            if (TryUnify(domainsEntry, addressesEntry, out var unifiedMode, out var unifiedRecipe, out var unifiedServer))
            {
                rules.Set(MatchKind.Process, route.Program, unifiedMode, recipe: unifiedRecipe, server: unifiedServer);
                MoveProcessToTop(rules, route.Program);
                RemovePair(rules, domainsPath, addressesPath);
                rulesChanged = true;
                migratedFolders.Add(route.Program);

                // При «через VPN» файлы *.domains.txt и *.addresses.txt на диске намеренно
                // сохраняем: в «Гибриде» выборочный TUN продолжит использовать выученные адреса.
                // Запись AutoFill сохраняем, если человек её выключал или для VPN-программы.
                if (unifiedMode == RoutingMode.Proxy || !route.AutoFill)
                    keptProgramRoutes.Add(route);
            }
            else
            {
                // Смешанный случай (например, домены → VPN, адреса → напрямую) — не ломаем.
                keptProgramRoutes.Add(route);
                keptMixed.Add(route.Program);
            }
        }

        if (rulesChanged)
            rules.Save();

        // Старый флаг ProgramRulesRemoved фиксируем в true и очищаем давнее уведомление 04.10.
        (settings with
        {
            TunnelBypassPrograms = [],
            ProgramRoutes = keptProgramRoutes,
            ProgramRoutesV2Migrated = true,
            ProgramRulesRemoved = true,
            RemovedProgramRules = null,
        }).Save(settingsPath);

        return new ProgramMigrationResult(migratedBypass, migratedFolders, keptMixed);
    }

    private static bool TryUnify(
        UserRuleEntry? domains,
        UserRuleEntry? addresses,
        out RoutingMode mode,
        out string? recipe,
        out string? server)
    {
        mode = RoutingMode.Direct;
        recipe = null;
        server = null;

        bool dOn = IsActive(domains);
        bool aOn = IsActive(addresses);

        if (!dOn && !aOn)
            return false;

        if (dOn && !string.IsNullOrWhiteSpace(domains!.Dns))
            return false;

        if (dOn && aOn)
        {
            if (domains!.Mode != addresses!.Mode)
                return false;

            // Разные пулы/серверы (включая «явный пул» против «по умолчанию») считаем смешанным случаем.
            if (domains.Mode == RoutingMode.Proxy
                && !string.Equals(domains.Server?.Trim() ?? string.Empty, addresses.Server?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Разные явно заданные рецепты у доменов и адресов не сливаем молча.
            if (domains.Mode == RoutingMode.Desync
                && !string.IsNullOrWhiteSpace(domains.Recipe)
                && !string.IsNullOrWhiteSpace(addresses.Recipe)
                && !string.Equals(domains.Recipe.Trim(), addresses.Recipe.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            mode = domains.Mode;
            recipe = mode == RoutingMode.Desync ? domains.Recipe ?? addresses.Recipe : null;
            server = mode == RoutingMode.Proxy ? domains.Server : null;
            return true;
        }

        var only = dOn ? domains! : addresses!;
        mode = only.Mode;
        recipe = mode == RoutingMode.Desync ? only.Recipe : null;
        server = mode == RoutingMode.Proxy ? only.Server : null;
        return true;
    }

    private static bool IsActive(UserRuleEntry? entry) =>
        entry is { Enabled: true, Off: false };

    private static bool HasProcessRule(UserRulesFile rules, string program) =>
        rules.Entries.Any(e => e.Match == MatchKind.Process && ProgramRoutes.Same(e.Value, program));

    private static UserRuleEntry? FindHostList(UserRulesFile rules, string path) =>
        rules.Entries.FirstOrDefault(e => e.Match == MatchKind.HostList && e.Matches(path));

    private static bool RemovePair(UserRulesFile rules, string domainsPath, string addressesPath)
    {
        bool r1 = rules.Remove(MatchKind.HostList, domainsPath);
        bool r2 = rules.Remove(MatchKind.HostList, addressesPath);
        return r1 || r2;
    }

    private static void MoveProcessToTop(UserRulesFile rules, string program)
    {
        for (int i = 0; i < rules.Entries.Count; i++)
        {
            if (rules.Entries[i].Match == MatchKind.Process && ProgramRoutes.Same(rules.Entries[i].Value, program))
            {
                if (i > 0)
                    rules.Move(i, 0);
                return;
            }
        }
    }
}
