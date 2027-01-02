using NetZapret.Core;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetZapret.Zapret;

/// <summary>
/// Драйвер перехвата WinDivert: выгрузить, когда он больше никому не нужен.
/// </summary>
/// <remarks>
/// <para>
/// WinDivert ставит себя службой ядра при первом открытии и после выхода
/// winws2 остаётся загруженным — до перезагрузки или явной остановки
/// службы. Пока он загружен, Windows держит его файл, и папку программы
/// не удалить: жалоба пользователя 23.09 — «Monkey64.sys не удаляется даже
/// после остановки программы». Замер на машине владельца в тот же вечер:
/// движки опущены, а служба <c>Monkey</c> в состоянии RUNNING с путём
/// в build\engines\zapret\exe\Monkey64.sys.
/// </para>
/// <para>
/// Имя службы — <c>Monkey</c>, а не <c>WinDivert</c>: сборка движка
/// из Zapret переименовывает драйвер. Сценарий удаления до 23.09
/// останавливал <c>Monkey64</c> — службы с таким именем нет, и драйвер
/// переживал удаление.
/// </para>
/// <para>
/// Драйвер общий с Zapret GUI: у него тот же Monkey64.sys и то же имя
/// службы. Поэтому выгружается только при отсутствии живых winws и winws2 —
/// любых, не только наших. Остановить занятый драйвер Windows и так
/// не даст, но и просить её об этом незачем.
/// </para>
/// <para>
/// И только свой: служба останавливается, лишь если её драйвер лежит в нашей
/// папке <c>engines</c> (с 22.10). До того останавливались обе службы по имени,
/// а под исходным именем <c>WinDivert</c> свой драйвер держат GoodbyeDPI и
/// другие обходы — их процессов среди <see cref="Users"/> нет. Обсуждение №33:
/// рядом работал GoodbyeDPI, после остановки перед обновлением до 1.0.0 наш
/// winws2 шесть раз подряд падал с кодом 433 («A device which does not exist
/// was specified»). Что виновата именно эта остановка, не доказано, но чужой
/// драйвер трогать незачем в любом случае: занятый, он не выгружается, а лишь
/// откладывает выгрузку, и новые открытия его устройства Windows отвергает.
/// </para>
/// </remarks>
/// <summary>Распознанная ошибка драйвера WinDivert / WFP.</summary>
/// <param name="Code">Короткий стабильный код для окна и отчёта (например, <c>NZ-WD-433</c>).</param>
/// <param name="Title">Краткое название причины для сводки и <c>errors.txt</c>.</param>
/// <param name="Advice">Понятное пояснение и совет для человека.</param>
/// <param name="Permanent">Не чинится повторным запуском процесса — супервизору достаточно 1 повтора.</param>
public sealed record WinDivertDiagnosis(string Code, string Title, string Advice, bool Permanent);

public static class WinDivertDriver
{
    /// <summary>Имена службы: нынешнее и исходное WinDivert.</summary>
    public static IReadOnlyList<string> ServiceNames { get; } = ["Monkey", "WinDivert"];

    /// <summary>ERROR_FILE_NOT_FOUND (2): файл драйвера не найден или образ застрял в памяти ядра (04.12).</summary>
    public const int FileNotFound = 2;

    /// <summary>ERROR_ACCESS_DENIED (5): нет прав администратора или доступ к драйверу заблокирован.</summary>
    public const int AccessDenied = 5;

    /// <summary>ERROR_INVALID_PARAMETER (87): неверный синтаксис фильтра WinDivert.</summary>
    public const int InvalidParameter = 87;

    /// <summary>ERROR_NO_SUCH_DEVICE (433): устройство WinDivert недоступно (чаще всего занято другим обходом).</summary>
    public const int NoSuchDevice = 433;

    /// <summary>ERROR_INVALID_IMAGE_HASH (577): Windows не проверила цифровую подпись драйвера.</summary>
    public const int InvalidImageHash = 577;

    /// <summary>ERROR_DRIVER_FAILED_PRIOR_UNLOAD (654): прежняя версия драйвера ещё в памяти ядра.</summary>
    public const int PriorUnloadFailed = 654;

    /// <summary>ERROR_SERVICE_DISABLED (1058): служба драйвера или базовая служба фильтрации отключена.</summary>
    public const int ServiceDisabled = 1058;

    /// <summary>ERROR_SERVICE_MARKED_FOR_DELETE (1072): служба драйвера помечена на удаление до перезагрузки.</summary>
    public const int ServiceMarkedForDelete = 1072;

    /// <summary>ERROR_DRIVER_BLOCKED (1275): загрузка драйвера заблокирована политикой Windows / HVCI.</summary>
    public const int DriverBlocked = 1275;

    /// <summary>EPT_S_NOT_REGISTERED (1753): остановлена или отключена системная служба базовой фильтрации (BFE).</summary>
    public const int EndpointNotRegistered = 1753;

    /// <summary>FWP_E_CALLOUT_NOT_FOUND (0x80320001): не найден callout фильтра WFP.</summary>
    public const int CalloutNotFound = unchecked((int)0x80320001);

    /// <summary>FWP_E_FILTER_NOT_FOUND (0x80320003): не найден объект фильтра WFP.</summary>
    public const int FilterNotFound = unchecked((int)0x80320003);

    /// <summary>FWP_E_LAYER_NOT_FOUND (0x80320004): не найден слой фильтра WFP.</summary>
    public const int LayerNotFound = unchecked((int)0x80320004);

    /// <summary>FWP_E_ALREADY_EXISTS (0x80320009): фильтр WFP с таким идентификатором уже существует.</summary>
    public const int FilterAlreadyExists = unchecked((int)0x80320009);

    /// <summary>
    /// FWP_E_IN_USE (0x8032000A): объекты фильтрации Windows (WFP) ещё заняты (обсуждение №47, 29.10).
    /// </summary>
    public const int FilterInUse = unchecked((int)0x8032000A);

    /// <summary>Принадлежит ли строка вывода winws2 именно ошибке открытия WinDivert.</summary>
    public static bool IsDriverFailureLine(string? line) =>
        line is not null
        && line.Contains("windivert:", StringComparison.OrdinalIgnoreCase)
        && line.Contains("error", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Распознаёт код выхода winws2 как ошибку WinDivert/WFP; <c>null</c> — код неизвестен
    /// или малый код (2/5/87) пришёл не от WinDivert (<paramref name="fromDriver"/> == <c>false</c>).
    /// </summary>
    public static WinDivertDiagnosis? Diagnose(
        int exitCode,
        IReadOnlyList<Core.Diagnostics.OtherBypass>? nearby = null,
        bool driverFilePresent = false,
        Core.Diagnostics.VanguardState? vanguard = null,
        bool? fromDriver = null,
        bool afterDriverReset = false,
        IReadOnlyList<string>? runningForeignDrivers = null,
        IReadOnlyList<string>? stoppingDrivers = null,
        Architecture? osArchitecture = null)
    {
        // Малые коды Win32 (2, 5, 87) пересекаются с обычными кодами выхода CLI-программ:
        // если winws2 не печатал «windivert: … error», не приписываем отказ драйверу.
        if (fromDriver == false && exitCode is FileNotFound or AccessDenied or InvalidParameter)
            return null;

        if (exitCode == FileNotFound)
        {
            if (!driverFilePresent)
            {
                return new WinDivertDiagnosis(
                    "NZ-WD-002",
                    "WinDivert: не найден файл Monkey64.sys (код 2)",
                    "файл драйвера WinDivert (Monkey64.sys) не найден — возможно, его удалил антивирус. "
                        + "Добавьте папку программы в исключения Defender и распакуйте архив заново",
                    Permanent: false);
            }

            if (vanguard?.Present == true)
            {
                return new WinDivertDiagnosis(
                    "NZ-WD-002",
                    "WinDivert: драйвер заблокирован в памяти / Riot Vanguard (код 2)",
                    "драйвер перехвата WinDivert (Monkey64.sys) на месте, но Windows не дала его открыть — "
                        + "рядом обнаружен Riot Vanguard. После запуска Valorant античит может не давать "
                        + "перезагрузить драйвер: нужна полная перезагрузка компьютера "
                        + "(именно «Перезагрузка», не «Завершение работы»)",
                    Permanent: true);
            }

            return new WinDivertDiagnosis(
                "NZ-WD-002",
                "WinDivert: драйвер не открылся при наличии Monkey64.sys (код 2)",
                "драйвер перехвата WinDivert (Monkey64.sys) на месте, но Windows не дала его открыть — "
                    + "прежняя копия драйвера могла застрять в памяти после остановки. "
                    + "Поможет полная перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)",
                Permanent: true);
        }

        if (exitCode == AccessDenied)
        {
            return new WinDivertDiagnosis(
                "NZ-WD-005",
                "WinDivert: отказано в доступе (код 5)",
                "нет доступа к драйверу перехвата WinDivert: убедитесь, что NetZapret запущен от имени "
                    + "администратора, а антивирус не блокирует winws2.exe и Monkey64.sys",
                Permanent: true);
        }

        if (exitCode == InvalidParameter)
        {
            return new WinDivertDiagnosis(
                "NZ-WD-087",
                "WinDivert: неверный фильтр перехвата (код 87)",
                "WinDivert отклонил строку фильтра перехвата — проверьте выбранный пресет или пользовательский фильтр",
                Permanent: true);
        }

        if (exitCode == InvalidImageHash)
        {
            return new WinDivertDiagnosis(
                "NZ-WD-577",
                "WinDivert: Windows отклонила подпись драйвера (код 577)",
                "Windows не смогла проверить цифровую подпись Monkey64.sys — файл драйвера мог быть повреждён "
                    + "или заблокирован политикой безопасности (Secure Boot). Перераспакуйте архив NetZapret "
                    + "и перезагрузите компьютер",
                Permanent: true);
        }

        if (exitCode == PriorUnloadFailed)
        {
            var hint = vanguard?.Present == true
                ? "прежняя версия драйвера WinDivert застряла в памяти ядра — рядом обнаружен Riot Vanguard. "
                    + "Нужна полная перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)"
                : "прежняя версия драйвера WinDivert осталась в памяти ядра и не выгрузилась. "
                    + "Поможет полная перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)";

            return new WinDivertDiagnosis(
                "NZ-WD-654",
                "WinDivert: прежняя версия драйвера осталась в памяти (код 654)",
                hint,
                Permanent: true);
        }

        if (exitCode == ServiceDisabled)
        {
            return new WinDivertDiagnosis(
                "NZ-WD-1058",
                "WinDivert: служба драйвера или BFE отключена (код 1058)",
                "служба драйвера Monkey/WinDivert или системная служба фильтрации Windows (BFE) отключена — "
                    + "включите службу базовой фильтрации (BFE) и перезагрузите компьютер",
                Permanent: true);
        }

        if (exitCode == ServiceMarkedForDelete)
        {
            var hint = vanguard?.Present == true
                ? "служба драйвера WinDivert помечена на удаление, но прежний экземпляр ещё держится в памяти "
                    + "(рядом обнаружен Riot Vanguard). Нужна полная перезагрузка компьютера "
                    + "(именно «Перезагрузка», не «Завершение работы»)"
                : "служба драйвера WinDivert помечена на удаление, но прежний экземпляр ещё держится в памяти. "
                    + "Закройте сторонние обходы и сделайте полную перезагрузку компьютера "
                    + "(именно «Перезагрузка», не «Завершение работы»)";

            return new WinDivertDiagnosis(
                "NZ-WD-1072",
                "WinDivert: служба драйвера помечена на удаление (код 1072)",
                hint,
                Permanent: true);
        }

        if (exitCode == DriverBlocked)
        {
            if ((osArchitecture ?? RuntimeInformation.OSArchitecture) == Architecture.Arm64)
            {
                return new WinDivertDiagnosis(
                    "NZ-WD-1275",
                    "WinDivert: драйвер x64 не поддерживается на Windows ARM64 (код 1275)",
                    "в поставке NetZapret идёт драйвер перехвата Monkey64.sys только под архитектуру x64 — "
                        + "на Windows ARM64 (Snapdragon или Apple Silicon в виртуальной машине) ядро Windows "
                        + "блокирует его загрузку. Десинк winws2 на этой архитектуре не заработает — "
                        + "переключите режим работы на «Туннель» (VPN)",
                    Permanent: true);
            }

            return new WinDivertDiagnosis(
                "NZ-WD-1275",
                "WinDivert: загрузка драйвера заблокирована Windows (код 1275)",
                "загрузка драйвера Monkey64.sys заблокирована системой безопасности Windows "
                    + "(защита ядра / «Целостность памяти» HVCI, список уязвимых драйверов или антивирус)",
                Permanent: true);
        }

        if (exitCode == EndpointNotRegistered)
        {
            return new WinDivertDiagnosis(
                "NZ-WD-1753",
                "WinDivert: остановлена служба базовой фильтрации BFE (код 1753)",
                "в Windows остановлена или отключена «Служба базовой фильтрации» (BFE), без которой WinDivert "
                    + "не работает — запустите службу BFE в services.msc и повторите запуск движков",
                Permanent: true);
        }

        if (exitCode == FilterInUse || exitCode == FilterAlreadyExists)
        {
            var competingRunning = nearby?.Where(b => b.Running).ToList() ?? [];
            var competingServices = nearby?.Where(b => !b.Running).ToList() ?? [];
            bool hasCompeting = competingRunning.Count > 0 || competingServices.Count > 0;
            bool hasForeignDrivers = runningForeignDrivers is { Count: > 0 };
            var foreignDriversText = hasForeignDrivers ? string.Join(", ", runningForeignDrivers!) : string.Empty;

            string DescribeCompeting()
            {
                if (competingRunning.Count > 0)
                {
                    var runNames = string.Join(", ", competingRunning.Select(b => b.Name).Distinct());
                    var runWhere = string.Join(", ", competingRunning.Select(b => b.Where));
                    var part = $"{runNames} ({runWhere})";
                    if (competingServices.Count > 0)
                        part += $" и автозапуск {string.Join(", ", competingServices.Select(b => b.Where))}";
                    return part;
                }

                var svcNames = string.Join(", ", competingServices.Select(b => b.Name).Distinct());
                var svcWhere = string.Join(", ", competingServices.Select(b => b.Where));
                return $"{svcNames} ({svcWhere})";
            }

            if (vanguard?.Present == true)
            {
                var extra = string.Empty;
                if (hasForeignDrivers)
                    extra += $". В системе также загружен чужой драйвер перехвата: {foreignDriversText}";
                if (hasCompeting)
                {
                    extra += $". Кроме того, в системе найден другой обход — {DescribeCompeting()}: "
                        + "остановите и отключите его службу перед перезагрузкой";
                }

                return new WinDivertDiagnosis(
                    "NZ-WD-WFP-INUSE",
                    "WinDivert: фильтр WFP занят / Riot Vanguard (0x8032000A/09)",
                    "Windows не дала драйверу перехвата WinDivert открыть фильтр: прежний объект WFP остался "
                        + "занят в драйвере Monkey, рядом обнаружен Riot Vanguard. Античит может не давать "
                        + "выгрузить или заново открыть драйвер: нужна полная перезагрузка компьютера "
                        + "(именно «Перезагрузка», не «Завершение работы»)" + extra,
                    Permanent: true);
            }

            // В ядре загружен чужой драйвер перехвата (например WinDivert64.sys от службы «zapret» —
            // отчёт NZ-41D7F9, 18.12): он занимает те же GUID объектов WFP, что и наш Monkey64.sys,
            // поэтому повторные запуски winws2 не помогут до остановки чужого обхода и перезагрузки.
            if (hasForeignDrivers)
            {
                string detail;
                if (competingRunning.Count > 0)
                {
                    detail = $"в системе загружен чужой драйвер перехвата {foreignDriversText} и работает другой обход — "
                        + $"{DescribeCompeting()}. Он занимает те же объекты WFP, что и драйвер NetZapret — "
                        + "повторные запуски не помогут. Закройте другой обход, отключите его службу автозапуска "
                        + "и выполните полную перезагрузку компьютера (именно «Перезагрузка», не «Завершение работы»)";
                }
                else if (competingServices.Count > 0)
                {
                    detail = $"в системе остался загруженным чужой драйвер перехвата {foreignDriversText} "
                        + $"(найден другой обход — {DescribeCompeting()}). Он занимает те же объекты WFP, "
                        + "что и драйвер NetZapret — повторные запуски не помогут. Отключите службу другого обхода "
                        + "(в services.msc или удалите ту сборку) и выполните полную перезагрузку компьютера "
                        + "(именно «Перезагрузка», не «Завершение работы»)";
                }
                else
                {
                    detail = $"в системе остался загруженным чужой драйвер перехвата {foreignDriversText} "
                        + "(обычно от другого Zapret или GoodbyeDPI). Он занимает те же объекты WFP, что и драйвер "
                        + "NetZapret — повторные запуски не помогут. Закройте другой обход и выполните полную "
                        + "перезагрузку компьютера (именно «Перезагрузка», не «Завершение работы»)";
                }

                return new WinDivertDiagnosis(
                    "NZ-WD-WFP-INUSE",
                    "WinDivert: фильтр WFP занят чужим драйвером (0x8032000A/09)",
                    detail,
                    Permanent: true);
            }

            if (afterDriverReset)
            {
                if (hasCompeting)
                {
                    var detail = competingRunning.Count > 0
                        ? $"рядом работает другой обход — {DescribeCompeting()}. "
                            + "Закройте его, отключите службу автозапуска и выполните полную перезагрузку компьютера "
                            + "(именно «Перезагрузка», не «Завершение работы»)"
                        : $"в системе найден другой обход — {DescribeCompeting()}, который запускается вместе "
                            + "с Windows и может конфликтовать с объектами WFP. Отключите его службу (в services.msc "
                            + "или удалите ту сборку) и выполните полную перезагрузку компьютера "
                            + "(именно «Перезагрузка», не «Завершение работы»)";

                    return new WinDivertDiagnosis(
                        "NZ-WD-WFP-INUSE",
                        "WinDivert: подсистема WFP / BFE занята, найден другой обход (0x8032000A/09)",
                        "драйвер Monkey был выгружен, но Windows (подсистема WFP / служба BFE) всё равно не даёт "
                            + "открыть фильтр — " + detail,
                        Permanent: true);
                }

                return new WinDivertDiagnosis(
                    "NZ-WD-WFP-INUSE",
                    "WinDivert: подсистема WFP / BFE занята даже после выгрузки драйвера (0x8032000A/09)",
                    "драйвер Monkey был выгружен, но Windows (подсистема WFP / служба BFE) всё равно не даёт "
                        + "открыть фильтр — повторные запуски не помогут. Нужна полная перезагрузка компьютера "
                        + "(именно «Перезагрузка», не «Завершение работы»)",
                    Permanent: true);
            }

            if (hasCompeting)
            {
                var detail = competingRunning.Count > 0
                    ? $"рядом работает другой обход — {DescribeCompeting()}. "
                        + "Закройте его, отключите службу автозапуска и перезагрузите компьютер"
                    : $"прежний ещё не освобождён; в системе найден другой обход — {DescribeCompeting()}, "
                        + "который запускается вместе с Windows и может мешать WFP. Отключите его службу (services.msc), "
                        + "остановите движки и перезагрузите компьютер";

                return new WinDivertDiagnosis(
                    "NZ-WD-WFP-INUSE",
                    "WinDivert: фильтр WFP занят, найден другой обход (0x8032000A/09)",
                    "Windows не дала драйверу перехвата WinDivert открыть фильтр: " + detail,
                    Permanent: false);
            }

            return new WinDivertDiagnosis(
                "NZ-WD-WFP-INUSE",
                "WinDivert: фильтр WFP занят прежним запуском (0x8032000A/09)",
                "Windows не дала драйверу перехвата WinDivert открыть фильтр: прежний ещё не освобождён. "
                    + "Остановите движки, подождите секунд десять и запустите снова; не поможет — перезагрузите компьютер",
                Permanent: false);
        }

        if (exitCode is CalloutNotFound or FilterNotFound or LayerNotFound)
        {
            return new WinDivertDiagnosis(
                "NZ-WD-WFP-LAYER",
                "WinDivert: отсутствует слой или callout WFP",
                "драйвер WinDivert не нашёл нужный слой фильтрации Windows (WFP) — остановите движки, "
                    + "подождите несколько секунд и запустите снова; если повторяется — перезагрузите компьютер",
                Permanent: false);
        }

        if (exitCode != NoSuchDevice)
            return null;

        var running = nearby?.Where(b => b.Running).ToList() ?? [];
        var services = nearby?.Where(b => !b.Running).ToList() ?? [];

        // Драйвер WinDivert застрял в SCM в состоянии SERVICE_STOP_PENDING («останавливается») —
        // Windows отклоняет открытие устройства с кодом 433 до полной перезагрузки ПК (отчёт NZ-221A3F, 20.12).
        if (stoppingDrivers is { Count: > 0 })
        {
            var stuckNames = string.Join(", ", stoppingDrivers);
            var extra = string.Empty;

            if (running.Count > 0)
            {
                var runNames = string.Join(", ", running.Select(b => b.Name).Distinct());
                var runWhere = string.Join(", ", running.Select(b => b.Where));
                extra = $" Также рядом работает другой обход — {runNames} ({runWhere}): закройте его перед перезагрузкой.";
            }
            else if (services.Count > 0)
            {
                extra = $" Также в системе найдена служба другого обхода ({string.Join(", ", services.Select(b => b.Where))}) — её стоит отключить.";
            }

            return new WinDivertDiagnosis(
                "NZ-WD-433",
                "WinDivert: драйвер застрял при выгрузке (STOP_PENDING, код 433)",
                $"драйвер перехвата WinDivert ({stuckNames}) застрял в состоянии «останавливается» (STOP_PENDING) "
                    + "после предыдущей остановки — Windows не завершила его выгрузку, повторные запуски не помогут. "
                    + "Нужна полная перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)"
                    + extra,
                Permanent: true);
        }

        if (running.Count == 0)
        {
            return new WinDivertDiagnosis(
                "NZ-WD-433",
                "WinDivert: устройство недоступно / занято другим обходом (код 433)",
                "драйвер перехвата WinDivert не открылся. Так бывает, когда рядом работает "
                    + "другой обход на WinDivert (GoodbyeDPI, Zapret) или драйвер завис после остановки: "
                    + "закройте другой обход, перезагрузите компьютер и запустите снова",
                Permanent: false);
        }

        var names = string.Join(", ", running.Select(b => b.Name).Distinct());
        var where = string.Join(", ", running.Select(b => b.Where));

        var text = $"драйвер перехвата WinDivert занят: рядом работает {names} ({where}). "
            + "Закройте его и запустите снова; не поможет — перезагрузите компьютер";

        if (services.Count > 0)
        {
            text += $". После перезагрузки его поднимет {string.Join(", ", services.Select(b => b.Where))} — "
                + "её стоит отключить";
        }

        return new WinDivertDiagnosis(
            "NZ-WD-433",
            "WinDivert: устройство занято другим обходом (код 433)",
            text,
            Permanent: false);
    }

    /// <summary>Процессы, которые держат драйвер: наш движок и движок Zapret GUI.</summary>
    public static IReadOnlyList<string> Users { get; } = ["winws2", "winws"];

    /// <summary>
    /// Результат попытки выгрузить драйвер WinDivert.
    /// <paramref name="AlreadyStopped"/> означает, что процессы winws не держат драйвер,
    /// ошибок выгрузки не было и в ядре не осталось ни нашего, ни чужого работающего драйвера
    /// (отчёт NZ-5CC0D7, 14.12): можно подождать освобождения WFP и повторить запуск.
    /// <paramref name="RunningForeignDrivers"/> перечисляет чужие драйверы перехвата, реально
    /// загруженные в ядре (например <c>WinDivert (WinDivert64.sys)</c>, отчёт NZ-41D7F9, 18.12).
    /// </summary>
    public readonly record struct UnloadResult(
        bool Unloaded,
        string Message,
        bool AlreadyStopped = false,
        IReadOnlyList<string>? RunningForeignDrivers = null);

    private static readonly IReadOnlyList<string> ForeignProbeServiceNames = ["Monkey", "WinDivert", "WinDivert14"];

    /// <summary>
    /// Выгружает драйвер, если им никто не пользуется.
    /// </summary>
    /// <returns>Что сделано — одной строкой для журнала.</returns>
    /// <remarks>
    /// Нужны права администратора. Окно их имеет всегда, а без них
    /// <c>sc stop</c> вернёт отказ, и мы честно его назовём.
    /// </remarks>
    public static async Task<string> TryUnloadAsync(CancellationToken cancellationToken) =>
        (await TryUnloadDetailedAsync(cancellationToken).ConfigureAwait(false)).Message;

    /// <summary>
    /// Выгружает наш драйвер WinDivert и возвращает признак, удалось ли реально остановить службу.
    /// </summary>
    public static async Task<UnloadResult> TryUnloadDetailedAsync(CancellationToken cancellationToken)
    {
        // Драйвер перехвата WinDivert существует только в Windows: на других ОС
        // не опрашиваем процессы, реестр служб и sc.exe.
        if (!OperatingSystem.IsWindows())
            return new UnloadResult(false, "Драйвер перехвата WinDivert используется только в Windows.");

        // Движок, которого только что погасили, может ещё завершаться:
        // убит супервизор вместе с деревом, а ждали только его самого.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        while (Running().Count > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(200, cancellationToken);

        var alive = Running();

        if (alive.Count > 0)
            return new UnloadResult(false, $"Драйвер перехвата оставлен: им пользуется {string.Join(", ", alive)}.");

        var engines = Path.Combine(AppPaths.ProgramDirectory, ZapretPaths.BundleDirectory);
        var stopped = new List<string>();
        var stoppingPending = new List<string>();
        var alreadyStoppedDetails = new List<string>();
        var foreign = new List<string>();
        var runningForeign = new List<string>();
        var errors = new List<string>();

        foreach (var name in ForeignProbeServiceNames)
        {
            // Службы нет — останавливать нечего; драйвер не из нашей папки — не наш.
            if (ImagePath(name) is not { } image)
                continue;

            bool inManaged = ServiceNames.Contains(name, StringComparer.OrdinalIgnoreCase);

            if (!inManaged || !IsOurs(image, engines))
            {
                var file = Path.GetFileName(DriverFile(image));
                var label = string.IsNullOrWhiteSpace(file) ? name : $"{name} ({file})";
                foreign.Add(label);
                if (IsServiceActive(name))
                    runningForeign.Add(label);
                continue;
            }

            var (code, output) = await ScAsync(["stop", name], cancellationToken);

            // 1060 — службы нет, 1062 — уже остановлена: для нас это успех.
            // При коде 0 sc.exe возвращает управление, как только SCM принял команду STOP:
            // проверяем, не застрял ли драйвер в SERVICE_STOP_PENDING (отчёт NZ-221A3F, 20.12).
            if (code == 0)
            {
                if (QueryServiceState(name) == ScmNative.ServiceStopPending)
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);

                if (QueryServiceState(name) == ScmNative.ServiceStopPending)
                    stoppingPending.Add(name);
                else
                    stopped.Add(name);
            }
            else if (code is 1060 or 1062)
            {
                alreadyStoppedDetails.Add($"{name}: {code}");
            }
            else
            {
                errors.Add($"Драйвер {name} не выгружен: sc stop вернул {code}. {output.Trim()}");
            }
        }

        if (errors.Count > 0)
            return new UnloadResult(false, string.Join(" ", errors), RunningForeignDrivers: runningForeign.Count > 0 ? runningForeign : null);

        var message = FormatUnloadMessage(stopped, alreadyStoppedDetails, foreign, stoppingPending);
        bool alreadyStopped = stopped.Count == 0 && stoppingPending.Count == 0 && runningForeign.Count == 0;
        return new UnloadResult(
            stopped.Count > 0,
            message,
            alreadyStopped,
            runningForeign.Count > 0 ? runningForeign : null);
    }

    public static string FormatUnloadMessage(
        IReadOnlyList<string> stopped,
        IReadOnlyList<string> alreadyStoppedDetails,
        IReadOnlyList<string> foreign,
        IReadOnlyList<string>? stoppingPending = null)
    {
        var others = foreign.Count > 0 ? $" Чужие драйверы не тронуты: {string.Join(", ", foreign)}." : string.Empty;
        var pending = stoppingPending is { Count: > 0 }
            ? $" Драйвер остался в состоянии STOP_PENDING (останавливается): {string.Join(", ", stoppingPending)} — Windows не завершила выгрузку."
            : string.Empty;

        string main;
        if (stopped.Count > 0)
            main = $"Драйвер перехвата выгружен ({string.Join(", ", stopped)}): файлы движка свободны.";
        else if (stoppingPending is { Count: > 0 })
            return pending.TrimStart() + others;
        else if (alreadyStoppedDetails.Count > 0)
            main = $"Драйвер перехвата не был загружен ({string.Join(", ", alreadyStoppedDetails)}).";
        else if (foreign.Count == 0)
            main = "Драйвер перехвата не был загружен (служб в реестре нет).";
        else
            main = "Драйвер перехвата не был загружен.";

        return main + pending + others;
    }

    /// <summary>Путь драйвера службы из реестра (только чтение); <c>null</c> — службы нет.</summary>
    private static string? ImagePath(string service)
    {
        // Реестр служб существует только в Windows; проверка закрывает CA1416.
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
            return key?.GetValue("ImagePath") as string;
        }
        catch (Exception)
        {
            // Не прочли — не знаем, чей он, и не трогаем.
            return null;
        }
    }

    /// <summary>
    /// Файл драйвера по записи службы: «\??\C:\…», «\SystemRoot\…» и «System32\drivers\…».
    /// </summary>
    public static string? DriverFile(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return null;

        var path = imagePath.Trim().Trim('"');
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            return path[4..];

        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(windows, path[@"\SystemRoot\".Length..]);

        return Path.IsPathRooted(path) ? path : Path.Combine(windows, path);
    }

    /// <summary>Лежит ли драйвер службы в нашей папке движков.</summary>
    public static bool IsOurs(string? imagePath, string engines)
    {
        if (DriverFile(imagePath) is not { } file || string.IsNullOrWhiteSpace(engines))
            return false;

        try
        {
            if (!OperatingSystem.IsWindows() && (LooksLikeWindowsPath(file) || LooksLikeWindowsPath(engines)))
            {
                // На Linux Path.GetFullPath приклеивает к C:\... текущий рабочий каталог,
                // поэтому Windows-пути драйверов сравниваем нормализованно по '/'.
                var normFile = NormalizeWindowsPath(file);
                var normRoot = NormalizeWindowsPath(engines);
                if (normRoot.Length == 0)
                    return false;

                var prefix = normRoot.EndsWith('/') ? normRoot : normRoot + "/";
                return normFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }

            var root = Path.GetFullPath(engines).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(file).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool LooksLikeWindowsPath(string path)
    {
        var trimmed = path.Trim();
        return (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            || trimmed.Contains('\\');
    }

    private static string NormalizeWindowsPath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        string prefix;
        string rest;
        bool rooted;

        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            if (normalized.Length >= 3 && normalized[2] == '/')
            {
                prefix = normalized[..3];
                rest = normalized[3..];
                rooted = true;
            }
            else
            {
                prefix = normalized[..2];
                rest = normalized[2..];
                rooted = false;
            }
        }
        else if (normalized.StartsWith("//", StringComparison.Ordinal))
        {
            prefix = "//";
            rest = normalized[2..];
            rooted = true;
        }
        else if (normalized.StartsWith('/'))
        {
            prefix = "/";
            rest = normalized[1..];
            rooted = true;
        }
        else
        {
            prefix = string.Empty;
            rest = normalized;
            rooted = false;
        }

        var parts = new List<string>();
        foreach (var part in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;

            if (part == "..")
            {
                if (parts.Count > 0 && parts[^1] != "..")
                    parts.RemoveAt(parts.Count - 1);
                else if (!rooted)
                    parts.Add("..");
                continue;
            }

            parts.Add(part);
        }

        return prefix + string.Join('/', parts);
    }

    /// <summary>
    /// Драйверы WinDivert, застрявшие в SCM в состоянии <c>SERVICE_STOP_PENDING</c> («останавливается»).
    /// Только чтение; используется для точной диагностики кода 433 (отчёт NZ-221A3F, 20.12).
    /// </summary>
    public static IReadOnlyList<string> FindStoppingDrivers()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        var stuck = new List<string>();
        foreach (var name in ForeignProbeServiceNames)
        {
            if (QueryServiceState(name) == ScmNative.ServiceStopPending)
                stuck.Add(name);
        }

        return stuck;
    }

    /// <summary>Активна ли служба драйвера ядра в SCM (RUNNING / START_PENDING / STOP_PENDING).</summary>
    private static bool IsServiceActive(string serviceName) =>
        QueryServiceState(serviceName) is ScmNative.ServiceStartPending
            or ScmNative.ServiceStopPending
            or ScmNative.ServiceRunning;

    private static uint? QueryServiceState(string serviceName)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var scm = ScmNative.OpenSCManagerW(null, null, ScmNative.ScManagerConnect);
        if (scm == IntPtr.Zero)
            return null;

        try
        {
            var svc = ScmNative.OpenServiceW(scm, serviceName, ScmNative.ServiceQueryStatus);
            if (svc == IntPtr.Zero)
                return null;

            try
            {
                return ScmNative.QueryServiceStatus(svc, out var status) ? status.CurrentState : null;
            }
            finally
            {
                ScmNative.CloseServiceHandle(svc);
            }
        }
        finally
        {
            ScmNative.CloseServiceHandle(scm);
        }
    }

    private static class ScmNative
    {
        public const uint ScManagerConnect = 0x0001;
        public const uint ServiceQueryStatus = 0x0004;
        public const uint ServiceStartPending = 2;
        public const uint ServiceStopPending = 3;
        public const uint ServiceRunning = 4;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct ServiceStatus
        {
            public uint ServiceType;
            public uint CurrentState;
            public uint ControlsAccepted;
            public uint Win32ExitCode;
            public uint ServiceSpecificExitCode;
            public uint CheckPoint;
            public uint WaitHint;
        }

        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        public static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        public static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool CloseServiceHandle(IntPtr handle);
    }

    private static List<string> Running()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        if (!Core.ProcessSnapshot.TryList(out var processes))
        {
            // Перечисление могло отказать — тогда не выгружаем вслепую.
            return [.. Users.Select(name => name + ".exe (не проверено)")];
        }

        var live = new HashSet<string>(processes.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        return [.. Users.Where(live.Contains).Select(name => name + ".exe")];
    }

    private static readonly System.Text.Encoding? OemEncoding = ResolveOemEncoding();

    private static System.Text.Encoding? ResolveOemEncoding()
    {
        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            int cp = System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
            return System.Text.Encoding.GetEncoding(cp > 0 ? cp : 866);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<(int Code, string Output)> ScAsync(string[] arguments, CancellationToken cancellationToken)
    {
        // Утилита управления службами sc.exe существует только в Windows.
        if (!OperatingSystem.IsWindows())
            return (-1, "sc.exe доступен только в Windows");

        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = OemEncoding,
            StandardErrorEncoding = OemEncoding,
        };

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start);

            if (process is null)
                return (-1, "sc.exe не запустился");

            // Единый таймаут на чтение stdout/stderr и завершение процесса:
            // прежде ReadToEndAsync ждал без таймаута, а stderr не читался вовсе.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(15));

            var stdoutTask = process.StandardOutput.ReadToEndAsync(limit.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(limit.Token);

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(limit.Token)).ConfigureAwait(false);
                return (process.ExitCode, await stdoutTask.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }

                if (cancellationToken.IsCancellationRequested)
                    throw;

                return (-1, "sc.exe не ответил за 15 с");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, ex.GetBaseException().Message);
        }
    }
}
