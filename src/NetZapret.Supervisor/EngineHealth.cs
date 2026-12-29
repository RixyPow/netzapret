namespace NetZapret.Supervisor;

/// <summary>Компактный чип дополнительной службы в строке движков на «Главной».</summary>
public sealed record ExtraServiceChip(
    string Key,
    string Label,
    ServiceHealth Health,
    int? ProcessId,
    int RestartCount,
    string Detail,
    string? TargetSection);

/// <summary>
/// Поднялись ли движки на самом деле.
/// </summary>
/// <remarks>
/// <para>
/// Отдельно от запуска движков потому, что отвечает на другой
/// вопрос. Тот — «запустить», и успехом там считается порождённый процесс
/// супервизора: дальше он живёт своей жизнью и может пять раз не поднять
/// sing-box, после чего сдаться. Здесь — «работает ли обход прямо сейчас».
/// </para>
/// <para>
/// Различие стоило жалобы 19.09: «трей запускается, программа запускается,
/// а движки нужно поднимать кнопкой». В журнале при этом семь раз подряд
/// стояло «автозапуск: движки подняты с попытки 1» — и стояло правдиво
/// по той мерке, какой мерили.
/// </para>
/// </remarks>
public static class EngineHealth
{
    /// <summary>
    /// Работают ли все службы.
    /// </summary>
    /// <remarks>
    /// Пустой список служб здоровьем не считается: супервизор, которому
    /// нечего сторожить, — это не работающий обход, а недособранная настройка.
    /// Так выглядит запуск без пресета: sing-box поднят, winws2 не заведён,
    /// и десинка нет вовсе.
    /// </remarks>
    public static bool AllHealthy(SupervisorState? state) =>
        state is not null
        && state.IsSupervisorAlive()
        && Bypass(state).Any()
        && Bypass(state).All(s => s.Health == ServiceHealth.Healthy);

    /// <summary>
    /// Службы, без которых обхода нет, — всё, кроме прокси Telegram и служб модов.
    /// </summary>
    /// <remarks>
    /// Прокси Telegram (TgWsProxyService) и внешние службы сторонних модов (<c>mod:*</c>) —
    /// довески: не поднялись они — десинк и туннель от этого не хуже.
    /// Считай их наравне с основными движками, и автозапуск, ждущий <see cref="Running"/>,
    /// снимал бы и поднимал все движки по кругу из-за сбойного мода или занятого порта Telegram.
    /// В жалобах (<see cref="Complaint"/>) и файле состояния они видны, как прежде.
    /// </remarks>
    public static IEnumerable<ServiceState> Bypass(SupervisorState state) =>
        state.Services.Where(s =>
            !string.Equals(s.Name, TgWsProxyService.ServiceName, StringComparison.Ordinal)
            && !s.Name.StartsWith("mod:", StringComparison.Ordinal));

    /// <summary>
    /// Движки подняты — пусть даже наружу не доходит.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отличается от <see cref="AllHealthy"/> тем, что <c>Degraded</c> здесь
    /// считается успехом. Разница решающая для автозапуска: его дело —
    /// поднять движки, а не починить чужую подписку. Служба, чей процесс
    /// жив и которую супервизор сторожит, поднята, и снимать её незачем.
    /// </para>
    /// <para>
    /// Исправление регрессии, внесённой мной же в 0.6.2. Автозапуск ждал
    /// именно <see cref="AllHealthy"/>, а у владельца из девяти серверов
    /// подписки отвечали двое — sing-box оставался вечно «жив, но проверку
    /// не проходит». Автозапуск ждал семьдесят пять секунд, снимал движки,
    /// поднимал заново, и так трижды: около четырёх минут, в течение
    /// которых туннель рвался и вставал. До 0.6.2 запуск был один.
    /// </para>
    /// </remarks>
    public static bool Running(SupervisorState? state) =>
        state is not null
        && state.IsSupervisorAlive()
        && Bypass(state).Any()
        && Bypass(state).All(s => s.Health is ServiceHealth.Healthy or ServiceHealth.Degraded);

    /// <summary>
    /// Чем кончилось — словами самих служб.
    /// </summary>
    /// <remarks>
    /// Берётся у службы, а не сочиняется: «sing-box: не запустился — процесс
    /// завершился с кодом 1» говорит больше, чем «не получилось», и именно
    /// эта строка нужна тому, кто утром читает журнал.
    /// </remarks>
    public static string Complaint(SupervisorState? state)
    {
        if (state is null)
            return "супервизор не оставил состояния";

        if (!state.IsSupervisorAlive())
            return "супервизор не дожил — он сдаётся после пяти неудачных перезапусков";

        if (state.Services.Count == 0)
            return "супервизор не получил ни одной службы — проверьте пресет";

        var sick = state.Services
            .Where(s => s.Health != ServiceHealth.Healthy)
            .Select(Describe)
            .ToList();

        return sick.Count == 0
            ? "движки не поднялись, причина не записана"
            : string.Join("; ", sick);
    }

    /// <summary>
    /// Состояние службы словами — для окна, трея и nz status одинаково.
    /// </summary>
    /// <remarks>
    /// Причина — словами надзора, а не «запущен, но не отвечает»: у sing-box
    /// это почти всегда мёртвые выходы подписки, и сказать это надо прямо.
    /// Время начала — у всего, что не «работает» (26.09): «с 23:30» отличает
    /// затяжную беду от минутной.
    /// </remarks>
    public static string Status(ServiceState service)
    {
        if (service.Health == ServiceHealth.Healthy)
        {
            var works = service.ProcessId is { } pid ? $"работает, процесс {pid}" : "работает";

            return service.Remark is { Length: > 0 } remark ? $"{works} · {remark}" : works;
        }

        var code = service.LastErrorCode is { Length: > 0 } c ? $"[{c}] " : string.Empty;

        var text = service.Health switch
        {
            ServiceHealth.Degraded => service.LastError is { Length: > 0 } error ? code + error : code + "запущен, но не отвечает",
            ServiceHealth.Dead => service.LastError is { Length: > 0 } died ? $"процесс умер: {code}{died}" : $"процесс умер{(code.Length > 0 ? $": {code.TrimEnd()}" : string.Empty)}",
            ServiceHealth.Faulted => service.LastError is { Length: > 0 } last
                ? $"не поднимается, попытки исчерпаны: {code}{last}"
                : $"не поднимается: попытки перезапуска исчерпаны{(code.Length > 0 ? $" ({code.TrimEnd()})" : string.Empty)}",
            _ => "остановлен",
        };

        if (service.Health != ServiceHealth.Stopped && service.HealthSince is { } since)
            text += $" · с {since.ToLocalTime():HH:mm}";

        return text;
    }

    private static string Describe(ServiceState service) =>
        service.LastError is { Length: > 0 } error
            ? $"{service.Name}: {error}"
            : $"{service.Name}: {Name(service.Health)}";

    /// <summary>
    /// Состояние одним-двумя словами — для отметки в карточке движка.
    /// </summary>
    /// <remarks>
    /// Отметка короткая по макету «Главной» (владелец, 30.09): причина надзора
    /// в неё не влезает и идёт строкой ниже, из <see cref="Status"/>.
    /// </remarks>
    public static string Word(ServiceHealth health) => health switch
    {
        ServiceHealth.Healthy => "работает",
        ServiceHealth.Degraded => "проверку не проходит",
        ServiceHealth.Dead => "процесс умер",
        ServiceHealth.Faulted => "не поднимается",
        _ => "остановлен",
    };

    /// <summary>Короткая подпись PID и числа перезапусков движка для подробного вида «Главной».</summary>
    public static string EnginePidSummary(int? processId, int restartCount, bool advanced)
    {
        if (!advanced)
            return string.Empty;

        string pid = processId is { } id ? $"№{id}" : string.Empty;
        if (restartCount <= 0)
            return pid;

        string restarts = $"перез. {restartCount}";
        return pid.Length > 0 ? $"{pid} · {restarts}" : restarts;
    }

    /// <summary>Подсказка к PID и перезапускам движка.</summary>
    public static string? EnginePidTooltip(int? processId, int restartCount, bool advanced)
    {
        if (!advanced)
            return null;

        if (processId is null && restartCount <= 0)
            return null;

        var parts = new List<string>(2);
        if (processId is { } id)
            parts.Add($"Процесс {id} — так его ищут в диспетчере задач");

        if (restartCount > 0)
            parts.Add($"Перезапускался за сеанс: {restartCount}");

        return string.Join("\n", parts);
    }

    /// <summary>Дополнительные активные службы (сверх Десинка и Туннеля) для строки движков.</summary>
    public static IReadOnlyList<ExtraServiceChip> ExtraHomeServices(
        SupervisorState? state,
        bool running,
        bool tgProxyKeeperRunning,
        Func<string, string?>? modNameResolver = null)
    {
        var result = new List<ExtraServiceChip>();
        bool hasTg = false;

        if (running && state is not null)
        {
            foreach (var service in state.Services)
            {
                if (string.Equals(service.Name, "winws2", StringComparison.Ordinal)
                    || string.Equals(service.Name, "sing-box", StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(service.Name, TgWsProxyService.ServiceName, StringComparison.Ordinal))
                    hasTg = true;

                var (label, section) = DescribeExtraService(service.Name, modNameResolver);
                var detail = Status(service);
                if (service.RestartCount > 0)
                    detail += $" (перезапусков: {service.RestartCount})";

                result.Add(new ExtraServiceChip(
                    service.Name,
                    label,
                    service.Health,
                    service.ProcessId,
                    service.RestartCount,
                    detail,
                    section));
            }
        }

        if (tgProxyKeeperRunning && !hasTg)
        {
            result.Add(new ExtraServiceChip(
                "tg-ws-proxy-keeper",
                "TG Proxy",
                ServiceHealth.Healthy,
                ProcessId: null,
                RestartCount: 0,
                Detail: "TG Proxy работает без движков (держит окно)",
                TargetSection: "tgproxy"));
        }

        return result;
    }

    private static (string Label, string? Section) DescribeExtraService(
        string serviceName,
        Func<string, string?>? modNameResolver)
    {
        if (string.Equals(serviceName, Proxy.DnsEngine.ServiceName, StringComparison.Ordinal))
            return ("DNS-движок", "dns");

        if (string.Equals(serviceName, DnsCryptService.ServiceName, StringComparison.Ordinal))
            return ("DNSCrypt", "dns");

        if (string.Equals(serviceName, TgWsProxyService.ServiceName, StringComparison.Ordinal))
            return ("TG Proxy", "tgproxy");

        if (serviceName.StartsWith("mod:", StringComparison.Ordinal))
        {
            var rest = serviceName["mod:".Length..];
            int sep = rest.IndexOf(':');
            var modId = sep > 0 ? rest[..sep] : rest;
            var resolved = modNameResolver?.Invoke(modId);
            var label = !string.IsNullOrWhiteSpace(resolved)
                ? resolved
                : modId.Length > 0
                    ? char.ToUpperInvariant(modId[0]) + modId[1..]
                    : serviceName;
            return (label, "mod:" + modId);
        }

        return (serviceName, null);
    }

    private static string Name(ServiceHealth health) => health switch
    {
        ServiceHealth.Healthy => "работает",
        ServiceHealth.Degraded => "жив, но проверку не проходит",
        ServiceHealth.Dead => "процесс умер",
        ServiceHealth.Stopped => "не запускался",
        _ => health.ToString(),
    };
}
