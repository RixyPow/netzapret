using System.Text;
using System.Text.RegularExpressions;
using NetZapret.Core.Diagnostics;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Распознанный код ошибки движка или системы.</summary>
/// <param name="Code">Короткий стабильный код для окна, диагностики и отчёта (например, <c>NZ-SB-WINTUN-MEM</c>).</param>
/// <param name="Title">Краткое название причины для сводки и <c>errors.txt</c>.</param>
/// <param name="Advice">Понятное пояснение и что делать.</param>
/// <param name="Permanent">Повторными перезапусками процесса не чинится — супервизору достаточно 1 повтора.</param>
public sealed record EngineErrorMatch(string Code, string Title, string Advice, bool Permanent);

/// <summary>Найденный код ошибки при разборе состояния и журналов отчёта.</summary>
public sealed record ReportErrorFinding(
    string Code,
    string Title,
    string Advice,
    int Count,
    IReadOnlyList<string> Sources,
    string? Sample,
    DateTime? LastSeen = null,
    bool InLatestRun = true);

/// <summary>
/// Единый справочник и классификатор кодов ошибок движков для окна, диагностики и отчёта.
/// </summary>
/// <remarks>
/// <para>
/// Стабильный код вида <c>NZ-…</c> избавляет от гадания по сырым кодам Windows (вроде
/// <c>-2144206838</c>, <c>-1073741515</c>, <c>1753</c>) и однотипному «код 1» у sing-box:
/// один и тот же код попадает в состояние службы, «Диагностику», сводку <c>summary.txt</c>
/// и сводку ошибок <c>errors.txt</c> в архиве отчёта.
/// </para>
/// <para>
/// Историческое сканирование журналов в <see cref="ScanReport"/> позволяет увидеть сбой
/// даже тогда, когда пользователь уже перезагрузил компьютер и снял отчёт после восстановления
/// (как в отчёте 04.12 с Riot Vanguard: Wintun Code 38 + WinDivert код 2 + ERROR 32 в update.log).
/// </para>
/// </remarks>
public static class EngineErrors
{
    public const string EngineMissing = "NZ-ENGINE-MISSING";
    public const string StartFailed = "NZ-START-FAIL";
    public const string StartTimeout = "NZ-START-TIMEOUT";
    public const string ProcessStuckInKernel = "NZ-PROC-STUCK";

    // Системные NTSTATUS-коды запуска/падения любого процесса Windows.
    public const int StatusDllNotFound = unchecked((int)0xC0000135);
    public const int StatusAccessDenied = unchecked((int)0xC0000022);
    public const int StatusAccessViolation = unchecked((int)0xC0000005);
    public const int StatusHeapCorruption = unchecked((int)0xC0000374);
    public const int StatusStackBufferOverrun = unchecked((int)0xC0000409);

    // Внутренние SEH-коды исключений LuaJIT на Windows x64: 0xE24C4A00 | errcode
    // (байты 4C 4A = «LJ»; 0xE24C4A02 = LUA_ERRRUN вне lua_pcall, пойман в отчёте NZ-60EABA 11.12).
    private const uint LuaJitExceptionMask = 0xFFFFFF00u;
    private const uint LuaJitExceptionPrefix = 0xE24C4A00u;

    public static bool IsLuaJitPanic(int exitCode)
    {
        uint raw = unchecked((uint)exitCode);
        return (raw & LuaJitExceptionMask) == LuaJitExceptionPrefix && (raw & 0xFFu) <= 5u;
    }

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly Regex ExitCodeInLog = new(
        @"процесс завершился с кодом (?<code>-?\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex Error5InUpdateLog = new(
        @"\bERROR\s+5\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Форматирует код выхода процесса; для отрицательных NTSTATUS/HRESULT добавляет hex.</summary>
    public static string FormatExitCode(int code) =>
        code < 0 ? $"{code} (0x{unchecked((uint)code):X8})" : code.ToString();

    /// <summary>Общие системные коды выхода процессов Windows (DLL, права, падения памяти).</summary>
    public static EngineErrorMatch? DiagnoseSystemExit(int exitCode) => exitCode switch
    {
        StatusDllNotFound => new EngineErrorMatch(
            "NZ-SYS-DLL",
            "Отсутствует библиотека DLL (0xC0000135)",
            "не хватает системной или локальной библиотеки DLL (например, WinDivert.dll или компонентов Windows). "
                + "Проверьте карантин антивируса, добавьте папку NetZapret в исключения Defender и распакуйте архив заново",
            Permanent: true),

        StatusAccessDenied => new EngineErrorMatch(
            "NZ-SYS-ACCESS",
            "Система или антивирус запретили запуск движка (0xC0000022)",
            "Windows или антивирус заблокировали запуск исполняемого файла движка — добавьте папку NetZapret "
                + "в исключения Defender и запускайте программу от имени администратора",
            Permanent: true),

        StatusAccessViolation or StatusHeapCorruption or StatusStackBufferOverrun => new EngineErrorMatch(
            "NZ-SYS-CRASH",
            $"Аварийное падение процесса движка (0x{unchecked((uint)exitCode):X8})",
            "процесс движка аварийно завершился из-за ошибки памяти — попробуйте перезапустить движки; "
                + "если повторяется, пришлите отчёт для разбора",
            Permanent: false),

        _ => null,
    };

    /// <summary>Распознаёт причину выхода <c>winws2</c>.</summary>
    public static EngineErrorMatch? DiagnoseWinws(
        int exitCode,
        string? fatal,
        IReadOnlyList<OtherBypass>? nearby = null,
        bool driverFilePresent = false,
        VanguardState? vanguard = null,
        bool? fromDriver = null,
        bool afterDriverReset = false,
        IReadOnlyList<string>? runningForeignDrivers = null,
        IReadOnlyList<string>? stoppingDrivers = null)
    {
        if (DiagnoseSystemExit(exitCode) is { } system)
            return system;

        if (IsLuaJitPanic(exitCode))
        {
            return new EngineErrorMatch(
                "NZ-WD-LUA-PANIC",
                $"winws2: неперехваченная ошибка LuaJIT (0x{unchecked((uint)exitCode):X8})",
                "движок winws2 аварийно завершился из-за неперехваченной ошибки LuaJIT внутри движка — "
                    + "надзор перезапустит его автоматически; если падения частые, обновите NetZapret до сборки с исправленным winws2",
                Permanent: false);
        }

        if (fatal is not null && fatal.Contains("already running with the same filter", StringComparison.OrdinalIgnoreCase))
        {
            return new EngineErrorMatch(
                "NZ-WD-DUP",
                "WinDivert: уже запущена другая копия winws2 с тем же фильтром",
                "рядом уже работает другой процесс winws2 с тем же фильтром перехвата — "
                    + "остановите движки, закройте лишний winws2.exe в диспетчере задач (или Zapret GUI) и запустите снова",
                Permanent: false);
        }

        bool isDriver = fromDriver ?? (fatal is null ? (bool?)null : WinDivertDriver.IsDriverFailureLine(fatal)) ?? true;

        if (WinDivertDriver.Diagnose(exitCode, nearby, driverFilePresent, vanguard, isDriver, afterDriverReset, runningForeignDrivers, stoppingDrivers) is { } wd)
            return new EngineErrorMatch(wd.Code, wd.Title, wd.Advice, wd.Permanent);

        if (fatal is not null && IsWinwsConfigFailure(fatal))
        {
            return new EngineErrorMatch(
                "NZ-WD-CONFIG",
                "winws2: ошибка пресета, списка или параметра запуска",
                "winws2 не смог прочитать файл списка, Lua-модуль или параметр пресета — проверьте целостность "
                    + "папки установки (или выберите встроенный пресет)",
                Permanent: true);
        }

        return null;
    }

    /// <summary>Относится ли строка вывода winws2 к ошибке чтения списков, Lua или параметров.</summary>
    public static bool IsWinwsConfigFailure(string line) =>
        line.Contains("cannot open", StringComparison.OrdinalIgnoreCase)
        || line.Contains("could not open", StringComparison.OrdinalIgnoreCase)
        || line.Contains("error loading", StringComparison.OrdinalIgnoreCase)
        || line.Contains("invalid option", StringComparison.OrdinalIgnoreCase)
        || line.Contains("unrecognized option", StringComparison.OrdinalIgnoreCase)
        || line.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
        || line.Contains("already running with the same filter", StringComparison.OrdinalIgnoreCase);

    /// <summary>Распознаёт причину фатального выхода <c>sing-box</c>.</summary>
    public static EngineErrorMatch? DiagnoseSingBox(int exitCode, string? fatal, VanguardState? vanguard = null)
    {
        if (DiagnoseSystemExit(exitCode) is { } system)
            return system;

        if (string.IsNullOrWhiteSpace(fatal))
            return null;

        if (SingBoxService.IsDriverStuckInMemory(fatal))
        {
            var advice = SingBoxService.ExplainFatal(fatal, vanguard)
                ?? "драйвер туннеля Wintun застрял в памяти ядра — нужна полная перезагрузка компьютера";
            return new EngineErrorMatch(
                "NZ-SB-WINTUN-MEM",
                "sing-box: драйвер Wintun застрял в памяти ядра (Code 38)",
                advice,
                Permanent: true);
        }

        if (fatal.Contains("Cannot create a file when that file already exists", StringComparison.OrdinalIgnoreCase))
        {
            return new EngineErrorMatch(
                "NZ-SB-TUN-EXISTS",
                "sing-box: адаптер TUN уже занят (Cannot create a file when that file already exists)",
                "адаптер TUN ещё занят прежним процессом sing-box — остановите движки, проверьте в диспетчере задач "
                    + "оставшийся sing-box.exe и запустите снова",
                Permanent: false);
        }

        if (ContainsAny(fatal, "configure tun interface", "inbound/tun", "wintun"))
        {
            // Другой VPN-клиент (Happ, v2rayN, Hiddify и др.) или второй экземпляр NetZapret / sing-box.exe
            // (например, параллельно запущенные WPF и Avalonia) уже держит подсеть 172.19.0.1/30
            // (отчёт NZ-C2BC4E 12.12; живой случай 02.01.2027). Повторять старт бессмысленно.
            if (ContainsAny(fatal, "set ipv4 address", "set ipv6 address")
                && ContainsAny(fatal, "The object already exists", "already exists"))
            {
                return new EngineErrorMatch(
                    "NZ-SB-TUN-ADDR-INUSE",
                    "sing-box: адрес адаптера TUN (172.19.0.1/30) уже занят другим VPN или копией NetZapret",
                    "адрес адаптера TUN уже занят другим VPN (например, Happ, v2rayN или Hiddify) "
                        + "либо вторым запущенным экземпляром NetZapret / sing-box.exe — "
                        + "закройте второй NetZapret или отключите другой VPN-клиент и запустите движки снова",
                    Permanent: true);
            }

            // Нехватка привилегий Windows для установки/создания адаптера Wintun (ERROR_PRIVILEGE_NOT_HELD, 1314;
            // отчёт NZ-C5C628, 15.12: даже при правах администратора антивирус, политика или Vanguard могут
            // резать SeDebugPrivilege / SeLoadDriverPrivilege). Повторять старт бесконечно бессмысленно.
            if (ContainsAny(fatal, "privilege is not held", "не обладает требуемыми правами"))
            {
                var advice = vanguard is { Present: true }
                    ? "Windows не дала процессу привилегию для создания адаптера TUN (Wintun), рядом обнаружен Riot Vanguard — "
                        + "добавьте папку NetZapret в исключения антивируса, проверьте права SeDebugPrivilege / SeLoadDriverPrivilege "
                        + "и выполните полную перезагрузку компьютера"
                    : "Windows не дала процессу привилегию для создания адаптера TUN (Wintun) — добавьте папку NetZapret "
                        + "в исключения антивируса, проверьте права SeDebugPrivilege / SeLoadDriverPrivilege (whoami /priv) "
                        + "и перезагрузите компьютер";

                return new EngineErrorMatch(
                    "NZ-SB-WINTUN-LOAD",
                    "sing-box: не хватает привилегий Windows для адаптера Wintun (ERROR_PRIVILEGE_NOT_HELD)",
                    advice,
                    Permanent: true);
            }

            // Wintun не смог инициализировать виртуальный адаптер за 15 с (ERROR_NOT_READY, 21;
            // отчёты NZ-6FA90E / NZ-C86DAE, 16.12: воспроизводится даже после перезагрузки при активном ESET).
            if (ContainsAny(fatal, "device is not ready", "Устройство не готово"))
            {
                return new EngineErrorMatch(
                    "NZ-SB-WINTUN-LOAD",
                    "sing-box: виртуальный адаптер Wintun не готов к работе (ERROR_NOT_READY)",
                    "Windows не смогла поднять виртуальный адаптер TUN (Wintun) — часто этому мешает антивирус "
                        + "или сетевой фильтр (например, ESET / Kaspersky): добавьте папку NetZapret и sing-box.exe "
                        + "в исключения антивируса и выполните полную перезагрузку компьютера",
                    Permanent: true);
            }

            // Таймаут Windows PnP при создании/настройке Wintun (WAIT_TIMEOUT, 258; отчёт NZ-C86DAE, 16.12).
            // Может быть разовой задержкой PnP — повтор имеет смысл (Permanent: false).
            if (ContainsAny(fatal, "wait operation timed out", "Превышен таймаут ожидания"))
            {
                return new EngineErrorMatch(
                    "NZ-SB-WINTUN-LOAD",
                    "sing-box: превышено время ожидания адаптера Wintun (WAIT_TIMEOUT)",
                    "Windows не успела создать адаптер TUN (Wintun) за отведённое время — проверьте исключения "
                        + "антивируса и перезапустите движки; если повторяется — перезагрузите компьютер",
                    Permanent: false);
            }

            // Windows (CreateIpForwardEntry2 / Wintun) отвергла параметры маршрутов TUN (ERROR_INVALID_PARAMETER, 87;
            // отчёт NZ-3756A5, 26.12: неканонический или немаршрутизируемый CIDR в route_address либо сбой стека TUN).
            // Повторные 5 запусков с тем же конфигом ничего не изменят — Permanent: true.
            if (ContainsAny(fatal, "starting TUN interface", "addRouteList", "CreateIpForwardEntry2")
                && ContainsAny(fatal, "The parameter is incorrect", "Параметр задан неверно"))
            {
                return new EngineErrorMatch(
                    "NZ-SB-TUN-PARAM",
                    "sing-box: Windows отклонила параметры маршрутов TUN (ERROR_INVALID_PARAMETER)",
                    "Windows отвергла один из маршрутов адаптера TUN (часто из-за некорректной подсети в своих списках "
                        + "адресов или списках программ в «Гибриде») — проверьте свои списки адресов и маршруты программ "
                        + "на вкладке «Маршруты» либо временно переключитесь на режим «Туннель»",
                    Permanent: true);
            }

            if (ContainsAny(fatal, "Access is denied", "blocked from loading", "digital signature",
                "cannot find the file", "Failed to setup adapter", "The system cannot find"))
            {
                return new EngineErrorMatch(
                    "NZ-SB-WINTUN-LOAD",
                    "sing-box: не удалось поднять адаптер Wintun",
                    "Windows не дала создать адаптер TUN (Wintun) — проверьте права администратора, исключения антивируса "
                        + "и оставшиеся процессы sing-box.exe в диспетчере задач; если повторяется — перезагрузите компьютер",
                    Permanent: true);
            }
        }

        if (!IsOutboundSocketError(fatal) && ContainsAny(fatal, "address already in use", "Only one usage of each socket address"))
        {
            return new EngineErrorMatch(
                "NZ-SB-PORT-INUSE",
                "sing-box: локальный порт уже занят другой программой",
                "локальный порт туннеля (Clash API, прокси или DNS) занят другой программой — перезапустите движки "
                    + "для подбора свободного порта или закройте конфликтующую программу",
                Permanent: false);
        }

        if (ContainsAny(fatal, "forbidden by its access permissions", "os error 10013"))
        {
            if (IsOutboundSocketError(fatal))
                return OutboundBlockedMatch("sing-box");

            return new EngineErrorMatch(
                "NZ-SB-PORT-FORBIDDEN",
                "sing-box: порт зарезервирован Windows / Hyper-V / WinNAT (WSAEACCES)",
                "выбранный локальный порт зарезервирован системой (Hyper-V / WinNAT / брандмауэр) — перезапустите "
                    + "движки или смените порт в настройках",
                Permanent: false);
        }

        // Отчёт NZ-D670AC (23.12): при сетевом фильтре антивируса (Dr.Web WFP) или сбитой привязке
        // интерфейса connectex падает мгновенно с WSAEADDRNOTAVAIL (10049).
        if (IsOutboundSocketError(fatal) && IsAddressNotAvailableMessage(fatal))
            return OutboundAddressErrorMatch("sing-box");

        // Отчёт NZ-9B362D (27.12): в sing-box 1.14 при заблокированном другом экземпляром
        // runtime\engine-cache.db bbolt ждёт 10 с и падает с «initialize cache-file: timeout».
        if (ContainsAny(fatal, "initialize cache-file")
            && fatal.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return new EngineErrorMatch(
                "NZ-SB-CACHE",
                "sing-box: файл кэша (engine-cache.db) занят другим процессом (timeout)",
                "файл runtime\\engine-cache.db заблокирован прежним процессом sing-box — остановите движки и закройте "
                    + "оставшийся sing-box.exe в диспетчере задач; если процесс не закрывается (застрял в драйвере Wintun), "
                    + "поможет полная перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)",
                Permanent: false);
        }

        if (ContainsAny(fatal, "initialize cache-file", "open cache", "engine-cache.db", "bbolt"))
        {
            return new EngineErrorMatch(
                "NZ-SB-CACHE",
                "sing-box: ошибка файла кэша подставных адресов",
                "файл runtime\\engine-cache.db занят или повреждён — остановите движки, удалите runtime\\engine-cache.db "
                    + "и запустите снова",
                Permanent: false);
        }

        if (ContainsAny(fatal, "no available network interface", "default interface not found"))
        {
            return new EngineErrorMatch(
                "NZ-SB-NO-IFACE",
                "sing-box: не найден активный сетевой адаптер",
                "в системе нет активного сетевого подключения — проверьте Wi-Fi или кабель и запустите движки снова",
                Permanent: false);
        }

        if (ContainsAny(fatal, "decode config", "parse config", "initialize outbound", "initialize inbound",
            "initialize dns", "unknown outbound"))
        {
            return new EngineErrorMatch(
                "NZ-SB-CONFIG",
                "sing-box: ошибка конфигурации туннеля",
                "sing-box отклонил собранный конфиг (чаще всего из-за неподдерживаемого параметра сервера подписки "
                    + "или режима DNS) — проверьте вкладку VPN и DNS или пришлите отчёт",
                Permanent: true);
        }

        return null;
    }

    private static readonly Regex BindPortInLine = new(
        @"(?:bind|listen(?:\s+\w+)?)\s+(?:\[[^\]]+\]|[\d\.]+|localhost|\*):(?<port>\d{1,5})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Извлекает локальный порт из строки ошибки вроде <c>cannot bind 127.0.0.1:1443</c>.</summary>
    public static int? TryExtractBindPort(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        try
        {
            var m = BindPortInLine.Match(line);
            return m.Success && int.TryParse(m.Groups["port"].Value, out int port) && port is > 0 and <= 65535
                ? port
                : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Распознаёт общие причины выхода прочих служб (dnscrypt, tg-ws-proxy, моды).</summary>
    public static EngineErrorMatch? DiagnoseAuxService(
        string serviceName,
        int exitCode,
        string? fatal,
        string? portOccupier = null)
    {
        if (DiagnoseSystemExit(exitCode) is { } system)
            return system;

        if (string.IsNullOrWhiteSpace(fatal))
            return null;

        if (!IsOutboundSocketError(fatal) && ContainsAny(fatal, "address already in use", "Only one usage of each socket address", "os error 10048"))
        {
            var advice = !string.IsNullOrWhiteSpace(portOccupier)
                ? $"порт службы {serviceName} занят программой {portOccupier} — закройте её или смените порт в настройках"
                : $"порт службы {serviceName} занят другой программой — освободите порт или смените его в настройках";

            return new EngineErrorMatch(
                "NZ-PORT-INUSE",
                $"{serviceName}: локальный порт уже занят (WSAEADDRINUSE)",
                advice,
                Permanent: true);
        }

        if (ContainsAny(fatal, "forbidden by its access permissions", "os error 10013"))
        {
            if (IsOutboundSocketError(fatal))
                return OutboundBlockedMatch(serviceName);

            return new EngineErrorMatch(
                "NZ-PORT-FORBIDDEN",
                $"{serviceName}: порт зарезервирован Windows / Hyper-V (WSAEACCES)",
                $"порт службы {serviceName} зарезервирован системой (Hyper-V / WinNAT) — смените порт в настройках",
                Permanent: true);
        }

        if (IsOutboundSocketError(fatal) && IsAddressNotAvailableMessage(fatal))
            return OutboundAddressErrorMatch(serviceName);

        if (string.Equals(serviceName, DnsCryptService.ServiceName, StringComparison.OrdinalIgnoreCase)
            && ContainsAny(fatal, "No servers configured", "Unable to retrieve", "Failed to load", "cannot be resolved"))
        {
            return new EngineErrorMatch(
                "NZ-DNS-NO-SERVER",
                "dnscrypt-proxy: не удалось загрузить или проверить серверы DNS",
                "dnscrypt-proxy не смог получить список или сертификаты серверов — проверьте доступ в сеть "
                    + "или переключитесь на другой резолвер на вкладке DNS",
                Permanent: false);
        }

        return null;
    }

    /// <summary>Краткое описание по коду ошибки (для кодов из состояния или журналов).</summary>
    public static (string Title, string Advice) DescribeKnownCode(string code) => code switch
    {
        EngineMissing => (
            "Не найден исполняемый файл движка",
            "файл движка отсутствует в папке engines — проверьте карантин Defender и распакуйте архив заново"),
        StartFailed => (
            "Не удалось запустить процесс движка",
            "Windows не дала стартовать процесс — проверьте права администратора и исключения антивируса"),
        StartTimeout => (
            "Движок не прошёл проверку готовности за отведённое время",
            "служба запустилась, но не ответила вовремя — проверьте её журнал в отчёте"),
        ProcessStuckInKernel => (
            "Процесс движка застрял в ядре Windows и не завершился после Kill",
            "прежний процесс движка завис в драйвере ядра Windows (Wintun / WinDivert) и пережил принудительное "
                + "завершение — пока он висит, адаптер TUN и файл кэша заблокированы. Поможет только полная "
                + "перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)"),
        "NZ-SB-CACHE" => (
            "sing-box: ошибка или блокировка файла кэша подставных адресов (engine-cache.db)",
            "файл runtime\\engine-cache.db занят прежним процессом sing-box или повреждён — остановите движки, "
                + "закройте оставшийся sing-box.exe в диспетчере задач (если не закрывается — нужна полная перезагрузка) "
                + "или удалите runtime\\engine-cache.db и запустите снова"),
        "NZ-UPD-LOCKED" => (
            "Обновление: файл занят другим процессом (ERROR 32)",
            "файл движка или драйвера удерживался во время подмены — остановите движки (или перезагрузите ПК) и обновите снова"),
        "NZ-UPD-ACCESS" => (
            "Обновление: отказано в доступе при замене файла (ERROR 5)",
            "антивирус или нехватка прав помешали замене файлов — добавьте папку NetZapret в исключения Defender"),
        "NZ-UPD-FAILED" => (
            "Обновление завершилось с ошибкой",
            "часть файлов не заменилась — подробности в update.log и update-failed.log"),
        "NZ-GUI-CRASH" => (
            "Необработанное исключение окна NetZapret",
            "в logs/gui.log зафиксировано падение интерфейса — подробности в gui.log"),
        "NZ-FW-BLOCKED" => (
            "Брандмауэр или WFP заблокировал исходящее соединение (WSAEACCES / 10013)",
            "Windows, брандмауэр, антивирус или другой VPN-сервис (например, Cloudflare WARP) запретили исходящее подключение движка — "
                + "проверьте правила брандмауэра Windows, отключите сторонние VPN-службы и исключения антивируса"),
        "NZ-NO-INTERNET" => (
            "Нет прямого выхода в интернет (контрольные серверы не отвечают)",
            "контрольные узлы (Яндекс, 1.1.1.1, 8.8.8.8) не ответили по TCP мимо туннеля — "
                + "проверьте подключение к сети, Wi-Fi или сторонний файрвол/VPN"),
        "NZ-FOREIGN-BLOCKED" => (
            "Зарубежные серверы недоступны (российские отвечают — «белые списки» или сбой зарубежного канала)",
            "прямые зарубежные контрольные IP (1.1.1.1, 8.8.8.8) не ответили по TCP, пока российские (Яндекс) отвечают — "
                + "выберите российский резолвер (например, Яндекс 77.88.8.8) основным или запасным на вкладке DNS и перезапустите движки"),
        "NZ-SOCK-ADDR" => (
            "Windows отклонила адрес или привязку сокета (WSAEADDRNOTAVAIL / 10049)",
            "исходящее соединение движка отклонено системой ещё до отправки в сеть — часто так делает сетевой фильтр "
                + "антивируса (например, Dr.Web / ESET / Kaspersky) или устаревшая привязка адаптера: "
                + "добавьте папку NetZapret и sing-box.exe в исключения антивируса и перезапустите движки"),
        "NZ-WD-LUA-PANIC" => (
            "winws2: неперехваченная ошибка LuaJIT",
            "движок winws2 аварийно завершился из-за неперехваченной ошибки LuaJIT — обновите NetZapret до сборки с исправленным winws2"),
        "NZ-SB-TUN-ADDR-INUSE" => (
            "sing-box: адрес адаптера TUN (172.19.0.1/30) уже занят другим VPN или копией NetZapret",
            "адрес адаптера TUN уже занят другим VPN (например, Happ, v2rayN или Hiddify) "
                + "либо вторым запущенным экземпляром NetZapret / sing-box.exe — "
                + "закройте второй NetZapret или отключите другой VPN-клиент и запустите движки снова"),
        "NZ-SB-TUN-PARAM" => (
            "sing-box: Windows отклонила параметры маршрутов TUN (ERROR_INVALID_PARAMETER)",
            "Windows отвергла один из маршрутов адаптера TUN (часто из-за некорректной подсети в своих списках "
                + "адресов или списках программ в «Гибриде») — проверьте свои списки адресов и маршруты программ "
                + "на вкладке «Маршруты» либо временно переключитесь на режим «Туннель»"),
        "NZ-SB-IPV4-FWD" => (
            "sing-box: на сетевом адаптере включена пересылка IPv4 (IPv4 forwarding)",
            "на основном сетевом адаптере Windows включена пересылка IPv4 (обычно из-за «Мобильного хотспота» или "
                + "«Общего доступа к интернету» ICS) — Windows игнорирует привязку интерфейса и заворачивает трафик "
                + "sing-box обратно в TUN. Отключите «Мобильный хотспот» / ICS в Windows и перезапустите движки"),
        "NZ-WFP-INUSE" => (
            "WFP / BFE: Windows отклоняет правила фильтрации (0x8032000A)",
            "подсистема фильтрации Windows (WFP / служба BFE) залипла и не даёт применять правила "
                + "(«Защита DNS», Kill Switch, WinDivert) — нужна полная перезагрузка компьютера "
                + "(именно «Перезагрузка», не «Завершение работы»)"),
        _ => (code, string.Empty),
    };

    /// <summary>
    /// Максимальный возраст записи в накопительных журналах (<c>gui.log</c>, <c>supervisor*.log</c>,
    /// <c>update.log</c>, <c>update-failed.log</c>, <c>tg-ws-proxy*.log</c>, <c>dnscrypt-proxy*.log</c>,
    /// <c>sing-box*.log</c>), попадающей в коды ошибок отчёта: сами файлы уходят в архив целиком, но
    /// давние сбои не должны светить в шапке свежего отчёта (отчёты NZ-A4423C 09.12, NZ-847FEE и
    /// NZ-2BA8EB 10.12, NZ-7C5F6D 14.12, NZ-A6478C 25.12).
    /// </summary>
    public static readonly TimeSpan GuiLogFreshness = TimeSpan.FromDays(7);

    /// <summary>Синоним окна свежести журналов (<see cref="GuiLogFreshness"/>).</summary>
    public static readonly TimeSpan LogFreshness = GuiLogFreshness;

    private static readonly Regex DatedLogTimestamp = new(
        @"^(?<y>\d{4})[-./](?<m>\d{2})[-./](?<d>\d{2})(?<sep>[T ])(?<t>\d{2}:\d{2}:\d{2})(?:\.\d+)?(?<utc>Z)?(?:\s|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex SupervisorBannerTimestamp = new(
        @"^\[супервизор\] === запуск .+?\(PID \d+, (?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\) ===$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex SupervisorNoteTimestamp = new(
        @"^\[супервизор (?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\] ",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex SingBoxElapsedSeconds = new(
        @"^(?:FATAL|ERROR|WARN)\[(?<sec>\d+)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>
    /// Собирает список найденных кодов ошибок по состоянию надзора и выдержкам журналов отчёта.
    /// </summary>
    public static IReadOnlyList<ReportErrorFinding> ScanReport(
        SupervisorState? state,
        SupervisorState? tgState,
        IEnumerable<(string Name, string Text)> logs,
        DateTimeOffset? now = null,
        IReadOnlyList<string>? secrets = null)
    {
        var acc = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);

        void Record(
            string code,
            string title,
            string advice,
            string source,
            string? sample,
            DateTime? seenAt,
            bool inLatestRun)
        {
            if (!acc.TryGetValue(code, out var bucket))
            {
                bucket = new Accumulator(code, title, advice);
                acc[code] = bucket;
            }
            else
            {
                if (string.IsNullOrEmpty(bucket.Advice) && !string.IsNullOrEmpty(advice))
                    bucket.Advice = advice;
            }

            bucket.Count++;
            bucket.Sources.Add(source);

            if (inLatestRun)
                bucket.InLatestRun = true;

            if (seenAt is { } ts && (bucket.LastSeen is null || ts > bucket.LastSeen.Value))
                bucket.LastSeen = ts;

            // Сохраняем первый образец (первая ошибка — первопричина), а вычищаем
            // известные секреты и ключи ДО обрезки, чтобы обрезка не разрезала URL подписки или ключ пополам.
            if (string.IsNullOrEmpty(bucket.Sample) && !string.IsNullOrWhiteSpace(sample))
            {
                var cleaned = secrets is { Count: > 0 }
                    ? SupportReport.Redact(sample, secrets)
                    : LogSecrets.Scrub(sample);
                bucket.Sample = TrimSample(cleaned);
            }
        }

        var nowLocal = (now ?? DateTimeOffset.Now).LocalDateTime;

        // 1. Текущие ошибки из supervisor.state.json и tg-ws-proxy-state.json.
        foreach (var (source, st) in new[] { ("supervisor.state.json", state), ("tg-ws-proxy-state.json", tgState) })
        {
            if (st is null)
                continue;

            foreach (var svc in st.Services)
            {
                if (string.IsNullOrWhiteSpace(svc.LastErrorCode) && string.IsNullOrWhiteSpace(svc.LastError))
                    continue;

                var stateSeen = svc.HealthSince?.LocalDateTime ?? nowLocal;

                if (!string.IsNullOrWhiteSpace(svc.LastErrorCode))
                {
                    var (title, advice) = ResolveTitleAdvice(svc.LastErrorCode, svc.Name, svc.LastExitCode, svc.LastError);
                    var sample = svc.LastExitCode is { } ec
                        ? $"{svc.Name} (выход {FormatExitCode(ec)}): {svc.LastError}"
                        : $"{svc.Name}: {svc.LastError}";
                    Record(svc.LastErrorCode, title, advice, source, sample, stateSeen, inLatestRun: true);
                }
                else if (DiagnoseFromText(svc.Name, svc.LastExitCode, svc.LastError!) is { } inferred)
                {
                    Record(inferred.Code, inferred.Title, inferred.Advice, source, $"{svc.Name}: {svc.LastError}", stateSeen, inLatestRun: true);
                }
            }
        }

        var logCutoff = nowLocal - LogFreshness;

        // 2. Исторические ошибки из журналов отчёта (даже если после перезагрузки движки уже здоровы).
        foreach (var (name, text) in logs)
        {
            if (string.IsNullOrEmpty(text))
                continue;

            var lower = name.ToLowerInvariant();
            bool isRotated = lower.EndsWith(".1.log", StringComparison.Ordinal);
            bool isGuiLog = lower == "gui.log";
            bool isSingBox = lower.StartsWith("sing-box", StringComparison.Ordinal);
            bool isUpdateFailed = lower == "update-failed.log";
            bool filterByFreshness = isGuiLog
                || lower == "update.log"
                || isUpdateFailed
                || lower.StartsWith("supervisor", StringComparison.Ordinal)
                || lower.StartsWith("tg-ws-proxy", StringComparison.Ordinal)
                || lower.StartsWith("dnscrypt-proxy", StringComparison.Ordinal)
                || isSingBox;
            bool foundSpecificInUpdateFailed = false;
            bool skipOldEntry = false;
            bool inGuiEntry = false;
            string? firstUpdateFailedLine = null;
            DateTime? currentTimestamp = null;
            DateTime? currentBannerTimestamp = null;

            if (isGuiLog)
            {
                var rawLines = text.Split('\n');
                for (int i = 0; i < rawLines.Length; i++)
                {
                    var line = rawLines[i].Trim();
                    if (line.Length == 0)
                    {
                        inGuiEntry = false;
                        continue;
                    }

                    if (TryParseBannerTimestamp(line, out var bannerTs))
                    {
                        currentBannerTimestamp = bannerTs;
                        currentTimestamp = bannerTs;
                        skipOldEntry = bannerTs < logCutoff;
                    }
                    else if (TryParseDatedLogTimestamp(line, out var entryTime))
                    {
                        currentTimestamp = entryTime;
                        inGuiEntry = false;
                        skipOldEntry = entryTime < logCutoff;
                    }

                    if (skipOldEntry)
                        continue;

                    // Одна многострочная запись в gui.log (со стеком и «--->» внутренними исключениями)
                    // должна считаться одним сбоем, а не по числу кадров со словом Exception (NZ-8DDC8B, 23.12).
                    if (inGuiEntry)
                        continue;

                    if (IsHarmlessWpfExitNoise(rawLines, i))
                    {
                        inGuiEntry = true;
                        continue;
                    }

                    var match = MatchLogLine(lower, line);
                    if (match is null)
                        continue;

                    inGuiEntry = true;
                    Record(match.Code, match.Title, match.Advice, name, line, currentTimestamp, inLatestRun: !isRotated);
                }

                continue;
            }

            // Для крупных журналов (sing-box.log, winws2.log, supervisor.log до 4 МБ) обходим строки
            // по span без text.Split('\n') и отбрасываем штатные INFO-строки без аллокации подстрок.
            int lastLaunchOffset = isRotated ? -1 : FindLastLaunchOffset(lower, text);
            var span = text.AsSpan();
            int pos = 0;

            while (pos < span.Length)
            {
                int lineStart = pos;
                int nl = span[pos..].IndexOf('\n');
                var rawSpan = nl >= 0 ? span.Slice(pos, nl) : span[pos..];
                pos = nl >= 0 ? pos + nl + 1 : span.Length;

                var trimmedSpan = rawSpan.Trim();
                if (trimmedSpan.IsEmpty)
                    continue;

                char firstChar = trimmedSpan[0];
                if (firstChar == '[' || char.IsAsciiDigit(firstChar))
                {
                    var tsLine = trimmedSpan.ToString();
                    if (TryParseBannerTimestamp(tsLine, out var bannerTs))
                    {
                        currentBannerTimestamp = bannerTs;
                        currentTimestamp = bannerTs;
                        if (filterByFreshness)
                            skipOldEntry = bannerTs < logCutoff;
                    }
                    else if (TryParseDatedLogTimestamp(tsLine, out var entryTime))
                    {
                        currentTimestamp = entryTime;
                        if (filterByFreshness)
                            skipOldEntry = entryTime < logCutoff;
                    }

                    if (filterByFreshness && skipOldEntry)
                        continue;

                    if (isUpdateFailed && firstUpdateFailedLine is null)
                        firstUpdateFailedLine = tsLine;

                    if (isSingBox && !MayMatchSingBoxLine(trimmedSpan))
                        continue;

                    var match = MatchLogLine(lower, tsLine);
                    if (match is null)
                        continue;

                    if (isUpdateFailed)
                        foundSpecificInUpdateFailed = true;

                    DateTime? lineSeen = currentTimestamp;
                    if (isSingBox && currentBannerTimestamp is { } bts
                        && TryParseSingBoxElapsed(tsLine, out long elapsedSec))
                    {
                        lineSeen = bts.AddSeconds(elapsedSec);
                    }

                    bool inLatestRun = !isRotated && (lastLaunchOffset < 0 || lineStart >= lastLaunchOffset);
                    Record(match.Code, match.Title, match.Advice, name, tsLine, lineSeen, inLatestRun);
                    continue;
                }

                if (filterByFreshness && skipOldEntry)
                    continue;

                if (isSingBox && !MayMatchSingBoxLine(trimmedSpan))
                    continue;

                var line = trimmedSpan.ToString();

                if (isUpdateFailed && firstUpdateFailedLine is null)
                    firstUpdateFailedLine = line;

                var matched = MatchLogLine(lower, line);
                if (matched is null)
                    continue;

                if (isUpdateFailed)
                    foundSpecificInUpdateFailed = true;

                DateTime? seen = currentTimestamp;
                if (isSingBox && currentBannerTimestamp is { } bannerTime
                    && TryParseSingBoxElapsed(line, out long sec))
                {
                    seen = bannerTime.AddSeconds(sec);
                }

                bool latest = !isRotated && (lastLaunchOffset < 0 || lineStart >= lastLaunchOffset);
                Record(matched.Code, matched.Title, matched.Advice, name, line, seen, latest);
            }

            if (isUpdateFailed && !foundSpecificInUpdateFailed && firstUpdateFailedLine is not null)
            {
                var (title, advice) = DescribeKnownCode("NZ-UPD-FAILED");
                Record("NZ-UPD-FAILED", title, advice, name, firstUpdateFailedLine, currentTimestamp, inLatestRun: true);
            }
        }

        return acc.Values
            .OrderByDescending(b => b.Sources.Any(s => s.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(b => b.InLatestRun)
            .ThenByDescending(b => b.Count)
            .ThenBy(b => b.Code, StringComparer.Ordinal)
            .Select(b => new ReportErrorFinding(
                b.Code,
                b.Title,
                b.Advice,
                b.Count,
                b.Sources.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
                b.Sample,
                b.LastSeen,
                b.InLatestRun))
            .ToList();
    }

    /// <summary>Форматирует подробный файл <c>errors.txt</c> для архива отчёта.</summary>
    public static string FormatReport(
        SupervisorState? state,
        SupervisorState? tgState,
        IReadOnlyList<ReportErrorFinding> findings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Сводка кодов ошибок NetZapret");
        sb.AppendLine();

        var activeServices = (state?.Services ?? [])
            .Concat(tgState?.Services ?? [])
            .Where(s => s.Health != ServiceHealth.Healthy && (!string.IsNullOrWhiteSpace(s.LastErrorCode) || !string.IsNullOrWhiteSpace(s.LastError)))
            .ToList();

        if (activeServices.Count > 0)
        {
            sb.AppendLine("Текущие ошибки служб:");
            foreach (var svc in activeServices)
            {
                var codePart = !string.IsNullOrWhiteSpace(svc.LastErrorCode) ? $"[{svc.LastErrorCode}] " : string.Empty;
                var exitPart = svc.LastExitCode is { } ec ? $" (выход {FormatExitCode(ec)})" : string.Empty;
                sb.AppendLine($"- {svc.Name} ({svc.Health}): {codePart}{svc.LastError ?? "без текста"}{exitPart}");
            }

            sb.AppendLine();
        }

        if (findings.Count == 0)
        {
            sb.AppendLine("Известных кодов ошибок в состоянии движков и журналах не найдено.");
            return sb.ToString();
        }

        sb.AppendLine($"Распознанные коды ошибок (всего уникальных: {findings.Count}):");
        sb.AppendLine();

        foreach (var f in findings)
        {
            sb.AppendLine($"[{f.Code}] {f.Title}");
            sb.AppendLine($"  Встретилось: {f.Count} ({string.Join(", ", f.Sources)})");

            if (f.LastSeen is { } seen)
            {
                var scope = f.InLatestRun ? string.Empty : " (из прошлых запусков)";
                sb.AppendLine($"  Последний раз: {seen:dd.MM.yyyy HH:mm:ss}{scope}");
            }
            else if (!f.InLatestRun)
            {
                sb.AppendLine("  Период: из прошлых запусков");
            }

            if (!string.IsNullOrWhiteSpace(f.Advice))
                sb.AppendLine($"  Что значит: {f.Advice}");

            if (!string.IsNullOrWhiteSpace(f.Sample))
                sb.AppendLine($"  Пример строки: {f.Sample}");

            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>Короткий блок найденных кодов ошибок для <c>summary.txt</c>; пусто, если ошибок нет.</summary>
    public static string FormatSummaryBlock(IReadOnlyList<ReportErrorFinding> findings)
    {
        if (findings.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("Коды ошибок в отчёте (подробности — в errors.txt):");

        foreach (var f in findings)
        {
            var history = f.InLatestRun
                ? string.Empty
                : f.LastSeen is { } seen
                    ? $"; из прошлых запусков, посл. {seen:dd.MM HH:mm}"
                    : "; из прошлых запусков";
            sb.AppendLine($"  [{f.Code}] {f.Title} ({f.Count}×: {string.Join(", ", f.Sources)}{history})");
        }

        return sb.ToString();
    }

    private static (string Title, string Advice) ResolveTitleAdvice(string code, string serviceName, int? exitCode, string? lastError)
    {
        if (exitCode is { } ec)
        {
            EngineErrorMatch? match = serviceName switch
            {
                "winws2" => DiagnoseWinws(ec, lastError, driverFilePresent: true),
                "sing-box" or Proxy.DnsEngine.ServiceName => DiagnoseSingBox(ec, lastError),
                _ => DiagnoseAuxService(serviceName, ec, lastError),
            };

            if (match is not null && string.Equals(match.Code, code, StringComparison.OrdinalIgnoreCase))
                return (match.Title, match.Advice);
        }

        if (!string.IsNullOrWhiteSpace(lastError) && MatchLogLine(serviceName, lastError) is { } fromText
            && string.Equals(fromText.Code, code, StringComparison.OrdinalIgnoreCase))
        {
            return (fromText.Title, fromText.Advice);
        }

        return DescribeKnownCode(code);
    }

    internal static EngineErrorMatch? MatchLogLine(string logNameLower, string line)
    {
        // Обновления (update.log / update-failed.log)
        if (logNameLower.StartsWith("update", StringComparison.Ordinal))
        {
            if (ContainsAny(line, "ERROR 32", "being used by another process", "занят другим процессом"))
            {
                var (t, a) = DescribeKnownCode("NZ-UPD-LOCKED");
                return new EngineErrorMatch("NZ-UPD-LOCKED", t, a, Permanent: false);
            }

            if (SafeIsMatch(Error5InUpdateLog, line)
                || ContainsAny(line, "Access is denied", "Отказано в доступе"))
            {
                var (t, a) = DescribeKnownCode("NZ-UPD-ACCESS");
                return new EngineErrorMatch("NZ-UPD-ACCESS", t, a, Permanent: false);
            }

            if (line.Contains("Update failed", StringComparison.OrdinalIgnoreCase))
            {
                var (t, a) = DescribeKnownCode("NZ-UPD-FAILED");
                return new EngineErrorMatch("NZ-UPD-FAILED", t, a, Permanent: false);
            }

            return null;
        }

        // Падения GUI (logs/gui.log): не считаем строки стека и вложенные «--->» отдельными сбоями.
        if (logNameLower == "gui.log")
        {
            if (IsStackContinuationLine(line))
                return null;

            if (ContainsAny(line, "Exception", "Unhandled", "Необработанное"))
            {
                var (t, a) = DescribeKnownCode("NZ-GUI-CRASH");
                return new EngineErrorMatch("NZ-GUI-CRASH", t, a, Permanent: false);
            }

            return null;
        }

        // Процесс движка пережил Kill() (завис в драйвере ядра — отчёт NZ-9B362D, 27.12).
        if (ContainsAny(line, ProcessStuckInKernel, "пережил принудительное завершение"))
        {
            var (t, a) = DescribeKnownCode(ProcessStuckInKernel);
            return new EngineErrorMatch(ProcessStuckInKernel, t, a, Permanent: true);
        }

        // Журнал winws2
        if (logNameLower.StartsWith("winws2", StringComparison.Ordinal))
        {
            if (WinDivertDriver.IsDriverFailureLine(line) && MatchWinDivertMessage(line) is { } driverMatch)
                return driverMatch;

            if (line.Contains("already running with the same filter", StringComparison.OrdinalIgnoreCase))
                return DiagnoseWinws(1, line);

            if (IsWinwsConfigFailure(line))
                return DiagnoseWinws(1, line);

            return null;
        }

        // Журнал sing-box (или dns-only sing-box)
        if (logNameLower.StartsWith("sing-box", StringComparison.Ordinal)
            || string.Equals(logNameLower, Proxy.DnsEngine.ServiceName, StringComparison.OrdinalIgnoreCase))
        {
            if (line.Contains("IPv4 forwarding is enabled", StringComparison.OrdinalIgnoreCase))
            {
                var (t, a) = DescribeKnownCode("NZ-SB-IPV4-FWD");
                return new EngineErrorMatch("NZ-SB-IPV4-FWD", t, a, Permanent: false);
            }

            if (IsOutboundSocketError(line) && ContainsAny(line, "forbidden by its access permissions", "os error 10013"))
                return OutboundBlockedMatch("sing-box");

            if (IsOutboundSocketError(line) && IsAddressNotAvailableMessage(line))
                return OutboundAddressErrorMatch("sing-box");

            // Обычные сетевые ошибки соединений (ERROR dial tcp …) не являются фатальными ошибками движка.
            if (!line.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                && !ContainsAny(line, "start service:", "configure tun interface:", "previous version of the driver is still in memory"))
            {
                return null;
            }

            return DiagnoseSingBox(1, line);
        }

        // Журнал dnscrypt-proxy
        if (logNameLower.StartsWith("dnscrypt", StringComparison.Ordinal))
        {
            if (!ContainsAny(line, "[FATAL]", "[CRITICAL]", "FATAL", "bind:"))
                return null;

            return DiagnoseAuxService(DnsCryptService.ServiceName, 1, line);
        }

        // Журналы tg-ws-proxy и служб модов
        if (logNameLower.StartsWith("tg-ws-proxy", StringComparison.Ordinal) || logNameLower.StartsWith("mods/", StringComparison.Ordinal))
        {
            var svc = logNameLower.StartsWith("tg-ws-proxy", StringComparison.Ordinal) ? TgWsProxyService.ServiceName : "mod";
            return DiagnoseAuxService(svc, 1, line);
        }

        // Журнал supervisor.log: парсит коды выхода и фатальные строки служб.
        if (logNameLower.StartsWith("supervisor", StringComparison.Ordinal))
        {
            if (line.Contains("функциональная проверка не прошла за отведённое время", StringComparison.OrdinalIgnoreCase))
            {
                var (t, a) = DescribeKnownCode(StartTimeout);
                return new EngineErrorMatch(StartTimeout, t, a, Permanent: false);
            }

            if (ContainsAny(line, "Защита DNS не включилась", "Kill switch не включился", "kill switch: не удалось применить правила")
                && ContainsAny(line, "0x8032000A", "0x80320009"))
            {
                var (t, a) = DescribeKnownCode("NZ-WFP-INUSE");
                return new EngineErrorMatch("NZ-WFP-INUSE", t, a, Permanent: true);
            }

            if (WinDivertDriver.IsDriverFailureLine(line) && MatchWinDivertMessage(line) is { } driverMatch)
                return driverMatch;

            if (SingBoxService.IsDriverStuckInMemory(line)
                || line.Contains("Cannot create a file when that file already exists", StringComparison.OrdinalIgnoreCase))
            {
                return DiagnoseSingBox(1, line);
            }

            var m = SafeMatch(ExitCodeInLog, line);
            if (m is { Success: true } && int.TryParse(m.Groups["code"].Value, out int code))
            {
                if (DiagnoseSystemExit(code) is { } sys)
                    return sys;

                bool mentionsWinws = line.Contains("winws2", StringComparison.OrdinalIgnoreCase);
                if (mentionsWinws)
                    return DiagnoseWinws(code, line, driverFilePresent: true, fromDriver: WinDivertDriver.IsDriverFailureLine(line));

                var dnsPrefix = Proxy.DnsEngine.ServiceName + ":";
                if (line.Contains("sing-box", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith(dnsPrefix, StringComparison.OrdinalIgnoreCase)
                    || line.Contains(" " + dnsPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return DiagnoseSingBox(code, line);
                }

                var auxName = line.Contains(DnsCryptService.ServiceName, StringComparison.OrdinalIgnoreCase)
                    ? DnsCryptService.ServiceName
                    : line.Contains(TgWsProxyService.ServiceName, StringComparison.OrdinalIgnoreCase)
                        ? TgWsProxyService.ServiceName
                        : "служба";

                return DiagnoseAuxService(auxName, code, line);
            }
        }

        return null;
    }

    private static EngineErrorMatch? DiagnoseFromText(string serviceName, int? exitCode, string lastError)
    {
        int code = exitCode ?? 0;

        if (string.Equals(serviceName, "winws2", StringComparison.OrdinalIgnoreCase))
        {
            return DiagnoseWinws(code, lastError, driverFilePresent: true,
                fromDriver: WinDivertDriver.IsDriverFailureLine(lastError))
                ?? (WinDivertDriver.IsDriverFailureLine(lastError) ? MatchWinDivertMessage(lastError) : null);
        }

        if (string.Equals(serviceName, "sing-box", StringComparison.OrdinalIgnoreCase)
            || string.Equals(serviceName, Proxy.DnsEngine.ServiceName, StringComparison.OrdinalIgnoreCase))
        {
            return DiagnoseSingBox(code, lastError);
        }

        return DiagnoseAuxService(serviceName, code, lastError);
    }

    private static EngineErrorMatch? MatchWinDivertMessage(string line)
    {
        int code = line switch
        {
            _ when ContainsAny(line, "cannot find the file specified", "не удается найти указанный файл") => WinDivertDriver.FileNotFound,
            _ when ContainsAny(line, "Access is denied", "Отказано в доступе") => WinDivertDriver.AccessDenied,
            _ when ContainsAny(line, "parameter is incorrect", "Параметр задан неверно") => WinDivertDriver.InvalidParameter,
            _ when ContainsAny(line, "device which does not exist", "Указано несуществующее устройство") => WinDivertDriver.NoSuchDevice,
            _ when ContainsAny(line, "digital signature", "цифровую подпись") => WinDivertDriver.InvalidImageHash,
            _ when ContainsAny(line, "previous version of the driver is still in memory", "предыдущая версия драйвера") => WinDivertDriver.PriorUnloadFailed,
            _ when ContainsAny(line, "service cannot be started", "disabled") => WinDivertDriver.ServiceDisabled,
            _ when ContainsAny(line, "marked for deletion", "помечена для удаления") => WinDivertDriver.ServiceMarkedForDelete,
            _ when ContainsAny(line, "blocked from loading", "заблокирована") => WinDivertDriver.DriverBlocked,
            _ when ContainsAny(line, "no more endpoints available", "конечных точек") => WinDivertDriver.EndpointNotRegistered,
            _ when ContainsAny(line, "referenced by other objects", "0x8032000a", "FWP_E_IN_USE", "already exists") => WinDivertDriver.FilterInUse,
            _ when ContainsAny(line, "callout does not exist", "filter does not exist", "layer does not exist") => WinDivertDriver.CalloutNotFound,
            _ => 0,
        };

        if (code == 0)
            return null;

        var diag = WinDivertDriver.Diagnose(code, driverFilePresent: true, fromDriver: true);
        return diag is null ? null : new EngineErrorMatch(diag.Code, diag.Title, diag.Advice, diag.Permanent);
    }

    /// <summary>
    /// Отличает ошибку исходящего соединения (TCP connect / dial tcp / connectex)
    /// от ошибки привязки локального порта (bind / listen), чтобы запрет исходящего
    /// подключения брандмауэром или WFP (os error 10013) не путался с NZ-PORT-FORBIDDEN
    /// (отчёт NZ-2BA8EB, 10.12).
    /// </summary>
    private static bool IsOutboundSocketError(string line) =>
        ContainsAny(line, "TCP connect", "dial tcp", "dial udp", "connectex:")
        && !ContainsAny(line, "cannot bind", "failed to bind", "bind:", "listen tcp", "listen udp");

    private static EngineErrorMatch OutboundBlockedMatch(string serviceName)
    {
        var (_, advice) = DescribeKnownCode("NZ-FW-BLOCKED");
        return new EngineErrorMatch(
            "NZ-FW-BLOCKED",
            $"{serviceName}: брандмауэр или WFP заблокировал исходящее соединение (WSAEACCES / 10013)",
            advice,
            Permanent: false);
    }

    private static bool IsAddressNotAvailableMessage(string line) =>
        ContainsAny(
            line,
            "requested address is not valid in its context",
            "os error 10049",
            "Требуемый адрес для своего контекста неверен");

    private static EngineErrorMatch OutboundAddressErrorMatch(string serviceName)
    {
        var (_, advice) = DescribeKnownCode("NZ-SOCK-ADDR");
        return new EngineErrorMatch(
            "NZ-SOCK-ADDR",
            $"{serviceName}: Windows отклонила исходящий адрес или привязку сокета (WSAEADDRNOTAVAIL / 10049)",
            advice,
            Permanent: false);
    }

    private static bool IsStackContinuationLine(string trimmedLine) =>
        trimmedLine.StartsWith("at ", StringComparison.Ordinal)
        || trimmedLine.StartsWith("в ", StringComparison.Ordinal)
        || trimmedLine.StartsWith("--->", StringComparison.Ordinal)
        || trimmedLine.StartsWith("--- ", StringComparison.Ordinal);

    /// <summary>
    /// Отсекает известный безвредный сбой выгрузки C++/CLI CRT WPF в .NET 8 при закрытии процесса
    /// (<c>System.DllNotFoundException: Dll was not found.</c> внутри <c>_app_exit_callback</c> /
    /// <c>ModuleUninitializer.SingletonDomainUnload</c> — отчёт NZ-D670AC, 23.12), чтобы он не
    /// засорял <c>NZ-GUI-CRASH</c> в сводке отчёта.
    /// </summary>
    internal static bool IsHarmlessWpfExitNoise(string[] rawLines, int headerIndex)
    {
        if (headerIndex < 0 || headerIndex >= rawLines.Length)
            return false;

        if (!rawLines[headerIndex].Contains("DllNotFoundException", StringComparison.OrdinalIgnoreCase))
            return false;

        int limit = Math.Min(rawLines.Length, headerIndex + 16);
        for (int j = headerIndex + 1; j < limit; j++)
        {
            var next = rawLines[j].Trim();
            if (next.Length == 0 || TryParseDatedLogTimestamp(next, out _))
                break;

            if (ContainsAny(
                next,
                "_app_exit_callback",
                "__std_type_info_destroy_list",
                "__scrt_uninitialize_type_info",
                "ModuleUninitializer.SingletonDomainUnload"))
            {
                return true;
            }
        }

        return false;
    }

    private static int FindLastLaunchOffset(string logNameLower, string text)
    {
        bool isSupervisor = logNameLower.StartsWith("supervisor", StringComparison.Ordinal);
        bool isEngine = logNameLower.StartsWith("winws", StringComparison.Ordinal)
            || logNameLower.StartsWith("sing-box", StringComparison.Ordinal)
            || logNameLower.StartsWith("tg-ws-proxy", StringComparison.Ordinal)
            || logNameLower.StartsWith("dnscrypt", StringComparison.Ordinal)
            || logNameLower.StartsWith("mods/", StringComparison.Ordinal);

        if (!isSupervisor && !isEngine)
            return -1;

        var marker = isSupervisor ? "супервизор запущен, PID " : SupervisedService.LaunchMarker;
        int at = text.LastIndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return -1;

        int lineStart = text.LastIndexOf('\n', at);
        return lineStart >= 0 ? lineStart + 1 : 0;
    }

    private static bool MayMatchSingBoxLine(ReadOnlySpan<char> line) =>
        line.IndexOf("FATAL", StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf("IPv4 forwarding is enabled", StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf("10013", StringComparison.Ordinal) >= 0
        || line.IndexOf("10049", StringComparison.Ordinal) >= 0
        || line.IndexOf("permissions", StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf("valid in its context", StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf("неверен", StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf("start service:", StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf("configure tun", StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf("still in memory", StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf(ProcessStuckInKernel, StringComparison.OrdinalIgnoreCase) >= 0
        || line.IndexOf("пережил принудительное завершение", StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool TryParseBannerTimestamp(string line, out DateTime timestamp)
    {
        if (line.StartsWith("[супервизор] === запуск ", StringComparison.Ordinal))
        {
            var banner = SafeMatch(SupervisorBannerTimestamp, line);
            if (banner is { Success: true } && DateTime.TryParseExact(
                banner.Groups["ts"].Value,
                "yyyy-MM-dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out timestamp))
            {
                return true;
            }
        }

        timestamp = default;
        return false;
    }

    private static bool TryParseSingBoxElapsed(string line, out long seconds)
    {
        if (line.Length >= 7 && line[0] is 'F' or 'E' or 'W')
        {
            var m = SafeMatch(SingBoxElapsedSeconds, line);
            if (m is { Success: true } && long.TryParse(m.Groups["sec"].Value, System.Globalization.CultureInfo.InvariantCulture, out seconds))
                return true;
        }

        seconds = 0;
        return false;
    }

    private static bool TryParseDatedLogTimestamp(string line, out DateTime timestamp)
    {
        if (TryParseDatedString(line, out timestamp))
            return true;

        if (line.Length > 0 && line[0] == '[')
        {
            if (TryParseBannerTimestamp(line, out timestamp))
                return true;

            // Формат dnscrypt-proxy: «[2026-11-19 15:49:39] [FATAL] ...» (отчёт NZ-A6478C, 25.12).
            if (line.Length >= 21 && char.IsAsciiDigit(line[1]))
            {
                int close = line.IndexOf(']', 1);
                if (close >= 20 && TryParseDatedString(line[1..close], out timestamp))
                    return true;
            }

            if (line.StartsWith("[супервизор ", StringComparison.Ordinal))
            {
                var note = SafeMatch(SupervisorNoteTimestamp, line);
                if (note is { Success: true } && DateTime.TryParseExact(
                    note.Groups["ts"].Value,
                    "yyyy-MM-dd HH:mm:ss",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out timestamp))
                {
                    return true;
                }
            }
        }

        timestamp = default;
        return false;
    }

    private static bool TryParseDatedString(string text, out DateTime timestamp)
    {
        if (text.Length >= 19 && char.IsAsciiDigit(text[0]))
        {
            var match = SafeMatch(DatedLogTimestamp, text);
            if (match is { Success: true })
            {
                var iso = $"{match.Groups["y"].Value}-{match.Groups["m"].Value}-{match.Groups["d"].Value} {match.Groups["t"].Value}";
                if (DateTime.TryParseExact(
                    iso,
                    "yyyy-MM-dd HH:mm:ss",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var parsed))
                {
                    timestamp = match.Groups["utc"].Success
                        ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc).ToLocalTime()
                        : parsed;
                    return true;
                }
            }
        }

        timestamp = default;
        return false;
    }

    private static Match? SafeMatch(Regex regex, string input)
    {
        try
        {
            return regex.Match(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static bool SafeIsMatch(Regex regex, string input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string TrimSample(string line) =>
        line.Length <= 220 ? line : line[..219] + "…";

    private sealed class Accumulator(string code, string title, string advice)
    {
        public string Code { get; } = code;
        public string Title { get; } = title;
        public string Advice { get; set; } = advice;
        public int Count { get; set; }
        public HashSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Sample { get; set; }
        public DateTime? LastSeen { get; set; }
        public bool InLatestRun { get; set; }
    }
}
