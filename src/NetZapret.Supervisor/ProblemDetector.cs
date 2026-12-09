using System.Text;
using NetZapret.Core;

namespace NetZapret.Supervisor;

/// <summary>
/// Описание обнаруженной проблемы для всплывающего уведомления
/// с кнопкой сбора и отправки отчёта разработчику.
/// </summary>
/// <param name="Key">Стабильный ключ дедупликации (одна проблема — не чаще раза за сеанс).</param>
/// <param name="Title">Короткий заголовок для карточки в окне и уведомления в трее (до 63 знаков).</param>
/// <param name="Body">Краткое пояснение проблемы с предложением отправить отчёт.</param>
/// <param name="SuggestedDescription">Предзаполняемый текст для поля описания в форме отправки.</param>
/// <param name="FromEngineState">Проблема пришла из текущего состояния движков и может скрыться сама, когда движки оживут.</param>
public sealed record ProblemNotice(
    string Key,
    string Title,
    string Body,
    string SuggestedDescription,
    bool FromEngineState = false);

/// <summary>
/// Определяет реальные сбои программы, при которых стоит предложить пользователю
/// собрать и отправить отчёт разработчику.
/// </summary>
/// <remarks>
/// Сознательно отсеивает штатные состояния (остановка, запуск, отмена запуска
/// остановкой, кратковременный одиночный перезапуск службы и временную недоступность
/// серверов подписки без ошибки самого движка), чтобы уведомление не превращалось в шум.
/// </remarks>
public static class ProblemDetector
{
    /// <summary>
    /// Ищет устойчивую проблему в текущем снимке состояния движков.
    /// </summary>
    public static ProblemNotice? DetectFromState(SupervisorState? state, bool supervisorAlive)
    {
        if (state is null || !supervisorAlive || state.Services.Count == 0)
            return null;

        // 1. Сначала основные службы обхода (winws2, sing-box, dnscrypt), затем вспомогательные.
        var ordered = state.Services
            .OrderByDescending(IsPrimaryService)
            .ToList();

        // Служба сдалась (попытки перезапуска исчерпаны).
        var faulted = ordered.FirstOrDefault(s => s.Health == ServiceHealth.Faulted);
        if (faulted is not null)
            return FromFaultedService(faulted);

        // Основная служба падает повторно (одиночный сбой супервизор часто чинит сам).
        var crashing = ordered.FirstOrDefault(s =>
            IsPrimaryService(s) && s.Health == ServiceHealth.Dead && s.RestartCount >= 2);
        if (crashing is not null)
            return FromCrashingService(crashing);

        // Резолвер движка перестал отвечать полностью.
        var dnsDown = ordered.FirstOrDefault(s => s.DnsDown);
        if (dnsDown is not null)
        {
            var detail = Trim(dnsDown.DnsNotice, 130);
            var body = detail is not null
                ? $"{detail} Отправить отчёт разработчику?"
                : "Движок перестал разрешать имена сайтов. Отправить отчёт разработчику?";
            var suggested = detail is not null
                ? $"DNS движка ({dnsDown.Name}) перестал отвечать: {detail}"
                : $"DNS движка ({dnsDown.Name}) перестал отвечать.";

            return new ProblemNotice(
                Key: "service:dns-down",
                Title: "DNS движка не отвечает",
                Body: body,
                SuggestedDescription: suggested,
                FromEngineState: true);
        }

        return null;
    }

    /// <summary>
    /// Сбой при явном запуске, перезапуске или автозапуске движков.
    /// Отмена пользователем (остановкой) проблемой не считается.
    /// </summary>
    public static ProblemNotice? FromEngineStartFailure(string title, string? message)
    {
        var detail = Trim(message, 150);
        if (detail is not null && IsCancelledMessage(detail))
            return null;

        var safeTitle = Trim(title, 60) ?? "Не удалось запустить движки";
        var body = detail is not null
            ? $"{EnsureSentence(detail)} Отправить отчёт разработчику?"
            : "Произошла ошибка при запуске движков. Отправить отчёт разработчику?";
        var suggested = detail is not null
            ? $"{safeTitle}: {detail}"
            : safeTitle;

        return new ProblemNotice(
            Key: "engine-start:" + NormalizeKey(detail ?? safeTitle),
            Title: safeTitle,
            Body: body,
            SuggestedDescription: suggested,
            FromEngineState: true);
    }

    /// <summary>Необработанное исключение интерфейса, после которого окно продолжило работу.</summary>
    public static ProblemNotice FromUnhandledException(Exception error)
    {
        var type = error.GetType().Name;
        var msg = Trim(error.GetBaseException().Message, 140);
        var body = msg is not null
            ? $"Сбой интерфейса ({type}): {EnsureSentence(msg)} Отправить отчёт разработчику?"
            : $"Произошёл сбой интерфейса ({type}). Отправить отчёт разработчику?";
        var suggested = msg is not null
            ? $"Сбой окна ({type}): {msg}"
            : $"Сбой окна ({type}).";

        return new ProblemNotice(
            Key: "gui:" + type,
            Title: "Произошёл сбой окна",
            Body: body,
            SuggestedDescription: suggested,
            FromEngineState: false);
    }

    /// <summary>Часть файлов не заменилась при установке обновления.</summary>
    public static ProblemNotice? FromUpdateFailure(IReadOnlyList<string> failedFiles)
    {
        if (failedFiles.Count == 0)
            return null;

        var sample = Trim(string.Join(", ", failedFiles.Take(3)), 100);
        var body = sample is not null
            ? $"При обновлении не заменились файлы ({failedFiles.Count}): {sample}. Отправить отчёт разработчику?"
            : $"При обновлении не удалось заменить файлов: {failedFiles.Count}. Отправить отчёт разработчику?";
        var suggested = sample is not null
            ? $"Обновление не смогло заменить файлы ({failedFiles.Count}): {sample}"
            : $"Обновление не смогло заменить файлы ({failedFiles.Count}).";

        return new ProblemNotice(
            Key: "update-failed",
            Title: "Обновление применилось не полностью",
            Body: body,
            SuggestedDescription: suggested,
            FromEngineState: false);
    }

    /// <summary>Красная поломка, найденная в разделе «Диагностика».</summary>
    public static ProblemNotice? FromDoctor(IReadOnlyList<DoctorSection> sections)
    {
        foreach (var section in sections)
        {
            var bad = section.Lines.FirstOrDefault(l => l.Level == DoctorLevel.Bad);
            if (bad is null)
                continue;

            var detail = Trim(bad.Text, 140);
            var title = Trim($"Диагностика: {section.Title}", 60) ?? "Диагностика нашла поломку";
            var body = detail is not null
                ? $"{EnsureSentence(detail)} Отправить отчёт разработчику?"
                : "Диагностика обнаружила поломку. Отправить отчёт разработчику?";
            var suggested = detail is not null
                ? $"Диагностика ({section.Title}): {detail}"
                : $"Диагностика нашла поломку в разделе «{section.Title}».";

            return new ProblemNotice(
                Key: $"doctor:{NormalizeKey(section.Title)}:{NormalizeKey(detail ?? "bad")}",
                Title: title,
                Body: body,
                SuggestedDescription: suggested,
                FromEngineState: false);
        }

        return null;
    }

    private static ProblemNotice FromFaultedService(ServiceState service)
    {
        var label = ServiceDisplayName(service.Name);
        var code = string.IsNullOrWhiteSpace(service.LastErrorCode) ? null : service.LastErrorCode.Trim();
        var detail = Trim(service.LastError, 130);
        var title = Trim($"{label} не поднимается", 60) ?? "Движок не поднимается";

        var prefix = code is not null ? $"[{code}] " : string.Empty;
        var body = detail is not null
            ? $"{prefix}{EnsureSentence(detail)} Отправить отчёт разработчику?"
            : $"{prefix}Попытки перезапуска исчерпаны. Отправить отчёт разработчику?";
        var suggested = detail is not null
            ? $"{label} не поднимается: {prefix}{detail}"
            : $"{label} не поднимается{(code is not null ? $" [{code}]" : string.Empty)}.";

        return new ProblemNotice(
            Key: $"service:{service.Name}:{code ?? "faulted"}",
            Title: title,
            Body: body,
            SuggestedDescription: suggested,
            FromEngineState: true);
    }

    private static ProblemNotice FromCrashingService(ServiceState service)
    {
        var label = ServiceDisplayName(service.Name);
        var code = string.IsNullOrWhiteSpace(service.LastErrorCode) ? null : service.LastErrorCode.Trim();
        var detail = Trim(service.LastError, 130);
        var title = Trim($"{label} постоянно падает", 60) ?? "Движок падает";

        var prefix = code is not null ? $"[{code}] " : string.Empty;
        var times = Ru.Count(service.RestartCount, "раз", "раза", "раз");
        var restarts = Ru.Count(service.RestartCount, "перезапуск", "перезапуска", "перезапусков");
        var body = detail is not null
            ? $"{prefix}{EnsureSentence(detail)} Отправить отчёт разработчику?"
            : $"{prefix}Служба перезапускалась уже {times}. Отправить отчёт разработчику?";
        var suggested = detail is not null
            ? $"{label} падает ({restarts}): {prefix}{detail}"
            : $"{label} падает ({restarts}){(code is not null ? $" [{code}]" : string.Empty)}.";

        return new ProblemNotice(
            Key: $"service:{service.Name}:{code ?? "dead"}",
            Title: title,
            Body: body,
            SuggestedDescription: suggested,
            FromEngineState: true);
    }

    private static bool IsPrimaryService(ServiceState service) =>
        !string.Equals(service.Name, TgWsProxyService.ServiceName, StringComparison.Ordinal)
        && !service.Name.StartsWith("mod:", StringComparison.Ordinal);

    private static string ServiceDisplayName(string name) => name switch
    {
        "winws2" => "Десинк (winws2)",
        "sing-box" => "Туннель (sing-box)",
        var n when n == Proxy.DnsEngine.ServiceName => "DNS-движок",
        var n when n == DnsCryptService.ServiceName => "dnscrypt-proxy",
        var n when n == TgWsProxyService.ServiceName => "Прокси Telegram",
        var n when n.StartsWith("mod:", StringComparison.Ordinal) => $"Служба мода ({n["mod:".Length..]})",
        _ => name,
    };

    private static bool IsCancelledMessage(string message) =>
        message.Contains("отменён", StringComparison.OrdinalIgnoreCase)
        || message.Contains("отменен", StringComparison.OrdinalIgnoreCase);

    private static string EnsureSentence(string text) =>
        text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?') || text.EndsWith('…')
            ? text
            : text + ".";

    private static string? Trim(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var compact = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (compact.Contains("  ", StringComparison.Ordinal))
            compact = compact.Replace("  ", " ", StringComparison.Ordinal);

        return compact.Length <= max ? compact : compact[..(max - 1)].TrimEnd() + "…";
    }

    private static string NormalizeKey(string text)
    {
        var sb = new StringBuilder(Math.Min(text.Length, 48));
        foreach (var ch in text)
        {
            if (sb.Length >= 48)
                break;

            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }

        return sb.ToString().Trim('-');
    }
}

/// <summary>
/// Защита от повторов и спама для всплывающих уведомлений о проблемах:
/// одну и ту же проблему (по <see cref="ProblemNotice.Key"/>) пропускает не чаще раза за сеанс,
/// а между разными фоновыми проблемами держит паузу.
/// </summary>
public sealed class ProblemOfferGate
{
    private readonly object _sync = new();
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _cooldown;
    private readonly Func<DateTimeOffset> _clock;
    private DateTimeOffset _lastShownAt = DateTimeOffset.MinValue;

    public ProblemOfferGate(TimeSpan? cooldown = null, Func<DateTimeOffset>? clock = null)
    {
        _cooldown = cooldown ?? TimeSpan.FromMinutes(3);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Решает, можно ли показать уведомление сейчас.
    /// При <paramref name="immediateUserAction"/> пауза между разными проблемами не блокирует
    /// свежую ошибку, вызванную прямым действием пользователя (например, нажатием «Запустить»).
    /// </summary>
    public bool TryAccept(ProblemNotice notice, bool immediateUserAction = false)
    {
        if (string.IsNullOrWhiteSpace(notice.Key))
            return false;

        lock (_sync)
        {
            if (_seen.Contains(notice.Key))
                return false;

            var now = _clock();
            if (!immediateUserAction && _lastShownAt != DateTimeOffset.MinValue && now - _lastShownAt < _cooldown)
                return false;

            _seen.Add(notice.Key);
            _lastShownAt = now;
            return true;
        }
    }
}
