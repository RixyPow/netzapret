using System.Runtime.InteropServices;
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

/// <summary>Готовый текст окна ошибки интерфейса и признак, нужно ли предлагать отправку отчёта.</summary>
public sealed record GuiExceptionPresentation(
    string DialogText,
    string DeduplicationKey,
    bool OfferReport);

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

        // Служба сдалась (попытки перезапуска исчерпаны). Конфликты со сторонним VPN,
        // залипшим WFP или занятым чужой программой портом с готовой инструкцией
        // не должны дёргать всплывающее предложение отправить отчёт.
        var faulted = ordered.FirstOrDefault(s =>
            s.Health == ServiceHealth.Faulted && !IsExternalConflict(s.LastErrorCode, s.LastError));
        if (faulted is not null)
            return FromFaultedService(faulted);

        // Основная служба падает повторно (одиночный сбой супервизор часто чинит сам).
        var crashing = ordered.FirstOrDefault(s =>
            IsPrimaryService(s) && s.Health == ServiceHealth.Dead && s.RestartCount >= 2
            && !IsExternalConflict(s.LastErrorCode, s.LastError));
        if (crashing is not null)
            return FromCrashingService(crashing);

        // Резолвер движка перестал отвечать полностью (кроме локальной блокировки брандмауэром /
        // сторонним VPN вроде Cloudflare WARP [NZ-FW-BLOCKED], полного обрыва прямого интернета
        // [NZ-NO-INTERNET], режима «белых списков» / сбоя зарубежных IP [NZ-FOREIGN-BLOCKED]
        // и поднятого рядом чужого VPN-туннеля — отчёты NZ-CB0469, NZ-DA0B43, NZ-0B7883, NZ-F20869).
        var dnsDown = ordered.FirstOrDefault(s =>
            s.DnsDown
            && (s.DnsNotice is null
                || (!s.DnsNotice.Contains(DnsLadder.FirewallBlockedCode, StringComparison.OrdinalIgnoreCase)
                    && !s.DnsNotice.Contains(DnsLadder.NoInternetCode, StringComparison.OrdinalIgnoreCase)
                    && !s.DnsNotice.Contains(DnsLadder.ForeignBlockedCode, StringComparison.OrdinalIgnoreCase)
                    && !s.DnsNotice.Contains(DnsLadder.ForeignTunnelMarker, StringComparison.OrdinalIgnoreCase))));
        if (dnsDown is not null)
        {
            var scrubbedDns = dnsDown.DnsNotice is null ? null : LogSecrets.Scrub(dnsDown.DnsNotice);
            var bodyDetail = Trim(scrubbedDns, 130);
            var fullDetail = Trim(scrubbedDns, DescriptionDetailLimit);
            var body = bodyDetail is not null
                ? $"{EnsureSentence(bodyDetail)} Отправить отчёт разработчику?"
                : "Движок перестал разрешать имена сайтов. Отправить отчёт разработчику?";
            var suggested = fullDetail is not null
                ? $"DNS движка ({dnsDown.Name}) перестал отвечать: {fullDetail}"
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
    /// Префикс ошибки запуска/перезапуска, когда выбран режим с туннелем без подписки,
    /// ключей, WARP и транспортных модов (отчёт NZ-DA0A32, 18.12).
    /// </summary>
    public const string NoTunnelExitErrorPrefix = "Ни подписки, ни WARP";

    /// <summary>
    /// Сообщает ли ошибка запуска о том, что у пользователя не задан выход VPN.
    /// </summary>
    public static bool IsMissingTunnelExitMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && message.Contains(NoTunnelExitErrorPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Сообщает ли ошибка запуска о неполной распаковке архива (вынесен один NetZapret.exe
    /// без <c>config\rules.yaml</c> и <c>engines\</c> — отчёт NZ-749961, 27.12).
    /// </summary>
    public static bool IsIncompleteInstallMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        if (message.Contains(InstallRoot.IncompleteInstallMarker, StringComparison.OrdinalIgnoreCase))
            return true;

        return message.Contains("rules.yaml", StringComparison.OrdinalIgnoreCase)
            && (message.Contains("Could not find file", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Could not find a part of the path", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Не удалось найти файл", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Не удалось найти часть пути", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Сообщает ли ошибка запуска о том, что панель подписки вместо рабочих VPN-серверов
    /// прислала только сообщения-заглушки (например, лимит устройств по HWID — отчёт NZ-771601, 28.12).
    /// </summary>
    public static bool IsPanelStubsOnlyMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && message.Contains(Proxy.SingBoxConfigCompiler.PanelStubsErrorMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Сбой при явном запуске, перезапуске или автозапуске движков.
    /// Отмена пользователем (остановкой), неверно вставленная HTML-страница вместо подписки,
    /// неполная распаковка архива, режим туннеля без настроенного выхода VPN и сообщения-заглушки
    /// панели (лимит устройств / истёкшая подписка) не должны поднимать всплывающее предложение
    /// отправить отчёт (отчёты NZ-B990A9, NZ-DA0A32, NZ-749961, NZ-771601).
    /// </summary>
    public static ProblemNotice? FromEngineStartFailure(string title, string? message)
    {
        var scrubbedMessage = message is null ? null : LogSecrets.Scrub(message);
        var fullDetail = Trim(scrubbedMessage, DescriptionDetailLimit);
        if (fullDetail is not null
            && (IsCancelledMessage(fullDetail)
                || fullDetail.Contains(Subscriptions.SubscriptionParser.HtmlBodyError, StringComparison.OrdinalIgnoreCase)
                || IsMissingTunnelExitMessage(fullDetail)
                || IsIncompleteInstallMessage(fullDetail)
                || IsPanelStubsOnlyMessage(fullDetail)))
        {
            return null;
        }

        var bodyDetail = Trim(scrubbedMessage, 150);
        var safeTitle = Trim(LogSecrets.Scrub(title), 60) ?? "Не удалось запустить движки";
        var body = bodyDetail is not null
            ? $"{EnsureSentence(bodyDetail)} Отправить отчёт разработчику?"
            : "Произошла ошибка при запуске движков. Отправить отчёт разработчику?";
        var suggested = fullDetail is not null
            ? $"{safeTitle}: {fullDetail}"
            : safeTitle;

        return new ProblemNotice(
            Key: "engine-start:" + NormalizeKey(fullDetail ?? safeTitle),
            Title: safeTitle,
            Body: body,
            SuggestedDescription: suggested,
            FromEngineState: true);
    }

    /// <summary>
    /// Распознаёт системный сбой кэша шрифтов Windows / DirectWrite в WPF
    /// (<c>FileNotFoundException</c> или <c>COMException 0xFFFFFC18</c> из
    /// <c>MS.Internal.Text.TextInterface</c> — отчёты NZ-F923C5, NZ-D670AC, NZ-8DDC8B, 22–23.12).
    /// Файлы NetZapret при этом не пропали: проблема в кэше шрифтов самой Windows.
    /// </summary>
    public static bool IsDirectWriteFontError(Exception error)
    {
        bool hasFontExceptionKind = false;
        bool hasDirectWriteStack = false;

        for (var e = error; e is not null; e = e.InnerException)
        {
            uint hr = unchecked((uint)e.HResult);
            if (e is FileNotFoundException or COMException or UnauthorizedAccessException or IOException
                || (hr & 0xFFFFF000u) == 0x88985000u)
            {
                hasFontExceptionKind = true;
            }

            if (ContainsDirectWriteMarker(e.StackTrace))
                hasDirectWriteStack = true;
        }

        if (!hasDirectWriteStack && ContainsDirectWriteMarker(error.ToString()))
            hasDirectWriteStack = true;

        return hasFontExceptionKind && hasDirectWriteStack;
    }

    /// <summary>
    /// Готовит текст диалога и решение о предложении отчёта для необработанного исключения окна.
    /// Для сбоев кэша шрифтов DirectWrite показывает спокойное объяснение с шагами починки
    /// и не дёргает всплывающее предложение прислать отчёт.
    /// </summary>
    public static GuiExceptionPresentation DescribeGuiException(Exception error, bool fatal, string safeMessage)
    {
        var cleanMessage = LogSecrets.Scrub(safeMessage);

        if (IsDirectWriteFontError(error))
        {
            var header = fatal
                ? "Сбой кэша шрифтов Windows (DirectWrite), окно закроется — файлы NetZapret на месте, это ошибка отрисовки шрифта в самой Windows.\n\n"
                : "Сбой кэша шрифтов Windows (DirectWrite) — файлы NetZapret на месте, это ошибка отрисовки шрифта в самой Windows.\n\n";
            var advice =
                "Что помогает:\n"
                + "• перезапустите окно NetZapret;\n"
                + "• выберите другой шрифт в разделе «Оформление»;\n"
                + "• если повторяется — перезапустите службу «Служба кэша шрифтов Windows» (FontCache) или перезагрузите компьютер.\n\n"
                + $"Детали: {error.GetType().Name}: {cleanMessage}";

            return new GuiExceptionPresentation(header + advice, "gui:directwrite-font", OfferReport: false);
        }

        var text = fatal
            ? "Произошёл сбой, и окно закроется.\n\n"
            : "Произошёл сбой. Окно продолжит работу, но этот раздел мог не досчитать.\n\n";

        text += error.GetType().Name + ": " + cleanMessage;

        // Место в коде — в конце и мелочью. Человеку оно ни к чему, а нам
        // без него остаётся гадать по одному сообщению.
        if (error.StackTrace is { } stack)
            text += "\n\n" + LogSecrets.Scrub(string.Join('\n', stack.Split('\n').Take(4)).TrimEnd());

        return new GuiExceptionPresentation(
            text,
            error.GetType().Name + ": " + cleanMessage,
            OfferReport: !fatal);
    }

    private static bool ContainsDirectWriteMarker(string? text) =>
        !string.IsNullOrEmpty(text)
        && (text.Contains("MS.Internal.Text.TextInterface.", StringComparison.Ordinal)
            || text.Contains("MS.Internal.FontCache.", StringComparison.Ordinal)
            || text.Contains("System.Windows.Media.GlyphTypeface", StringComparison.Ordinal)
            || text.Contains("MS.Internal.Shaping.", StringComparison.Ordinal));

    /// <summary>Необработанное исключение интерфейса, после которого окно продолжило работу.</summary>
    public static ProblemNotice FromUnhandledException(Exception error)
    {
        var type = error.GetType().Name;
        // Вычищаем секреты ДО обрезки, чтобы в предзаполненном описании и уведомлении не обрезался ключ/ссылка.
        var rawMsg = LogSecrets.Scrub(error.GetBaseException().Message);
        var bodyMsg = Trim(rawMsg, 140);
        var fullMsg = Trim(rawMsg, DescriptionDetailLimit);
        var body = bodyMsg is not null
            ? $"Сбой интерфейса ({type}): {EnsureSentence(bodyMsg)} Отправить отчёт разработчику?"
            : $"Произошёл сбой интерфейса ({type}). Отправить отчёт разработчику?";
        var suggested = fullMsg is not null
            ? $"Сбой окна ({type}): {fullMsg}"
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

        var bodySample = Trim(LogSecrets.Scrub(string.Join(", ", failedFiles.Take(3))), 100);
        var fullSample = Trim(LogSecrets.Scrub(string.Join(", ", failedFiles.Take(10))), DescriptionDetailLimit);
        var body = bodySample is not null
            ? $"При обновлении не заменились файлы ({failedFiles.Count}): {bodySample}. Отправить отчёт разработчику?"
            : $"При обновлении не удалось заменить файлов: {failedFiles.Count}. Отправить отчёт разработчику?";
        var suggested = fullSample is not null
            ? $"Обновление не смогло заменить файлы ({failedFiles.Count}): {fullSample}"
            : $"Обновление не смогло заменить файлы ({failedFiles.Count}).";

        return new ProblemNotice(
            Key: "update-failed",
            Title: "Обновление применилось не полностью",
            Body: body,
            SuggestedDescription: suggested,
            FromEngineState: false);
    }

    /// <summary>Красная поломка программы или движков, найденная в разделе «Диагностика».</summary>
    /// <remarks>
    /// Строки с <see cref="DoctorCheck.OfferReport"/> == <c>false</c> (особенности сети
    /// провайдера, сторонний VPN/обход, отсутствие подписки, пустые свои списки) в окне
    /// остаются красными с готовой инструкцией, но не дёргают предложение прислать отчёт.
    /// </remarks>
    public static ProblemNotice? FromDoctor(IReadOnlyList<DoctorSection> sections)
    {
        foreach (var section in sections)
        {
            var bad = section.Lines.FirstOrDefault(l => l.Level == DoctorLevel.Bad && l.OfferReport);
            if (bad is null)
                continue;

            var scrubbedBad = LogSecrets.Scrub(bad.Text);
            var bodyDetail = Trim(scrubbedBad, 140);
            var fullDetail = Trim(scrubbedBad, DescriptionDetailLimit);
            var title = Trim($"Диагностика: {section.Title}", 60) ?? "Диагностика нашла поломку";
            var body = bodyDetail is not null
                ? $"{EnsureSentence(bodyDetail)} Отправить отчёт разработчику?"
                : "Диагностика обнаружила поломку. Отправить отчёт разработчику?";
            var suggested = fullDetail is not null
                ? $"Диагностика ({section.Title}): {fullDetail}"
                : $"Диагностика нашла поломку в разделе «{section.Title}».";

            return new ProblemNotice(
                Key: $"doctor:{NormalizeKey(section.Title)}:{NormalizeKey(fullDetail ?? "bad")}",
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
        var scrubbedError = service.LastError is null ? null : LogSecrets.Scrub(service.LastError);
        var bodyDetail = Trim(scrubbedError, 130);
        var fullDetail = Trim(scrubbedError, DescriptionDetailLimit);
        var title = Trim($"{label} не поднимается", 60) ?? "Движок не поднимается";

        var prefix = code is not null ? $"[{code}] " : string.Empty;
        var body = bodyDetail is not null
            ? $"{prefix}{EnsureSentence(bodyDetail)} Отправить отчёт разработчику?"
            : $"{prefix}Попытки перезапуска исчерпаны. Отправить отчёт разработчику?";
        var suggested = fullDetail is not null
            ? $"{label} не поднимается: {prefix}{fullDetail}"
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
        var scrubbedError = service.LastError is null ? null : LogSecrets.Scrub(service.LastError);
        var bodyDetail = Trim(scrubbedError, 130);
        var fullDetail = Trim(scrubbedError, DescriptionDetailLimit);
        var title = Trim($"{label} постоянно падает", 60) ?? "Движок падает";

        var prefix = code is not null ? $"[{code}] " : string.Empty;
        var times = Ru.Count(service.RestartCount, "раз", "раза", "раз");
        var restarts = Ru.Count(service.RestartCount, "перезапуск", "перезапуска", "перезапусков");
        var body = bodyDetail is not null
            ? $"{prefix}{EnsureSentence(bodyDetail)} Отправить отчёт разработчику?"
            : $"{prefix}Служба перезапускалась уже {times}. Отправить отчёт разработчику?";
        var suggested = fullDetail is not null
            ? $"{label} падает ({restarts}): {prefix}{fullDetail}"
            : $"{label} падает ({restarts}){(code is not null ? $" [{code}]" : string.Empty)}.";

        return new ProblemNotice(
            Key: $"service:{service.Name}:{code ?? "dead"}",
            Title: title,
            Body: body,
            SuggestedDescription: suggested,
            FromEngineState: true);
    }

    /// <summary>
    /// Коды внешних и системных конфликтов, где программа уже дала исчерпывающую инструкцию
    /// (чужой VPN на адресе TUN, залипшая подсистема WFP/BFE, резерв порта Windows/Hyper-V,
    /// локальный порт, занятый сторонней программой, или таймаут старта sing-box при поднятом
    /// чужом VPN-туннеле — отчёты NZ-C2BC4E, NZ-539467, NZ-57F360, NZ-31F204, NZ-6AB1F0):
    /// красная строка в «Диагностике» остаётся, но всплывающий тост «Отправить отчёт?» не показывается.
    /// </summary>
    internal static bool IsExternalConflict(string? code, string? lastError = null)
    {
        if (code?.Trim() is not { Length: > 0 } trimmed)
            return false;

        if (string.Equals(trimmed, "NZ-SB-TUN-ADDR-INUSE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "NZ-WD-WFP-INUSE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "NZ-PORT-FORBIDDEN", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(trimmed, "NZ-PORT-INUSE", StringComparison.OrdinalIgnoreCase))
            return IsForeignPortOccupierError(lastError);

        if (string.Equals(trimmed, EngineErrors.StartTimeout, StringComparison.OrdinalIgnoreCase))
            return IsForeignTunnelTimeoutError(lastError);

        return false;
    }

    /// <summary>
    /// Подтверждает, что <c>NZ-START-TIMEOUT</c> у <c>sing-box</c> сопровождался активным
    /// сторонним VPN-туннелем (<see cref="SingBoxService.ForeignTunnelConflictMarker"/> —
    /// отчёт NZ-6AB1F0, 20.12).
    /// </summary>
    internal static bool IsForeignTunnelTimeoutError(string? lastError) =>
        !string.IsNullOrWhiteSpace(lastError)
        && lastError.Contains(SingBoxService.ForeignTunnelConflictMarker, StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> OwnProcessNames = new(
        ["tg-ws-proxy", "sing-box", "dnscrypt-proxy", "winws2", "winws", "NetZapret", "nz"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Подтверждает, что в сообщении <c>NZ-PORT-INUSE</c> названа именно сторонняя программа
    /// (вроде <c>zapret-telegram (PID 12060)</c> или <c>TgWsProxy_windows (PID 17276)</c>),
    /// а не наш зависший движок и не неизвестный владелец.
    /// </summary>
    internal static bool IsForeignPortOccupierError(string? lastError)
    {
        if (string.IsNullOrWhiteSpace(lastError))
            return false;

        const string marker = "занят программой ";
        int start = lastError.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return false;

        start += marker.Length;
        int end = lastError.IndexOf(" (PID ", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0)
            end = lastError.IndexOf(" —", start, StringComparison.Ordinal);
        if (end < 0)
            end = lastError.Length;

        var name = lastError[start..end].Trim();
        if (name.Length == 0 || name == "?")
            return false;

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];

        return name.Length > 0 && !OwnProcessNames.Contains(name);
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

    /// <summary>
    /// Предел текста ошибки для предзаполненного описания отчёта: компактный <c>Body</c>
    /// карточки/трея режется короче (130–150 знаков), а в форму отправки отчёта идёт
    /// полная ошибка, чтобы не обрывалась на полуслове (отчёт NZ-44CD96, 09.12).
    /// </summary>
    private const int DescriptionDetailLimit = 500;

    private static string? Trim(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var sb = new StringBuilder(Math.Min(text.Length, max + 16));
        bool inSpace = true;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is ' ' or '\r' or '\n' or '\t')
            {
                if (!inSpace)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                inSpace = false;
            }
        }

        while (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        if (sb.Length == 0)
            return null;

        var compact = sb.ToString();
        if (compact.Length <= max)
            return compact;

        int cut = max - 1;
        int space = compact.LastIndexOf(' ', cut);
        if (space >= max / 2)
            cut = space;

        return compact[..cut].TrimEnd(' ', ',', ':', ';', '(', '/', '-', '—') + "…";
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
