using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class ProblemDetectorTests
{
    [Fact]
    public void DetectFromState_ignores_healthy_stopped_single_restart_and_plain_degraded()
    {
        var healthy = State(
            new ServiceState { Name = "winws2", Health = ServiceHealth.Healthy },
            new ServiceState { Name = "sing-box", Health = ServiceHealth.Healthy });
        Assert.Null(ProblemDetector.DetectFromState(healthy, supervisorAlive: true));
        Assert.Null(ProblemDetector.DetectFromState(healthy, supervisorAlive: false));

        // Одиночный перезапуск супервизор часто чинит сам — не дёргаем пользователя.
        var singleDead = State(
            new ServiceState { Name = "winws2", Health = ServiceHealth.Dead, RestartCount = 1, LastError = "exit 1" });
        Assert.Null(ProblemDetector.DetectFromState(singleDead, supervisorAlive: true));

        // Обычный Degraded без DnsDown (например, временно молчит выход подписки) — не шлём отчёт разработчику.
        var degraded = State(
            new ServiceState { Name = "sing-box", Health = ServiceHealth.Degraded, LastError = "нет ответа" });
        Assert.Null(ProblemDetector.DetectFromState(degraded, supervisorAlive: true));
    }

    [Fact]
    public void DetectFromState_reports_faulted_prioritizing_primary_bypass_service()
    {
        var state = State(
            new ServiceState { Name = "tg-ws-proxy", Health = ServiceHealth.Faulted, LastError = "порт занят" },
            new ServiceState
            {
                Name = "winws2",
                Health = ServiceHealth.Faulted,
                LastErrorCode = "NZ-WD-433",
                LastError = "WinDivert занят другим обходом",
            });

        var notice = ProblemDetector.DetectFromState(state, supervisorAlive: true);

        Assert.NotNull(notice);
        Assert.Equal("service:winws2:NZ-WD-433", notice.Key);
        Assert.Contains("winws2", notice.Title);
        Assert.Contains("NZ-WD-433", notice.Body);
        Assert.Contains("NZ-WD-433", notice.SuggestedDescription);
        Assert.True(notice.FromEngineState);
    }

    [Fact]
    public void DetectFromState_reports_repeated_dead_primary_service_and_dns_down()
    {
        var repeatedDead = State(
            new ServiceState
            {
                Name = "sing-box",
                Health = ServiceHealth.Dead,
                RestartCount = 2,
                LastErrorCode = "NZ-SB-WINTUN-38",
                LastError = "Wintun Code 38",
            });

        var deadNotice = ProblemDetector.DetectFromState(repeatedDead, supervisorAlive: true);
        Assert.NotNull(deadNotice);
        Assert.Equal("service:sing-box:NZ-SB-WINTUN-38", deadNotice.Key);
        Assert.Contains("постоянно падает", deadNotice.Title);
        Assert.True(deadNotice.FromEngineState);

        var dnsDown = State(
            new ServiceState
            {
                Name = "sing-box",
                Health = ServiceHealth.Degraded,
                DnsDown = true,
                DnsNotice = "Резолвер 8.8.4.4 не отвечает по DoH и TCP",
            });

        var dnsNotice = ProblemDetector.DetectFromState(dnsDown, supervisorAlive: true);
        Assert.NotNull(dnsNotice);
        Assert.Equal("service:dns-down", dnsNotice.Key);
        Assert.Contains("DNS", dnsNotice.Title);
        Assert.Contains("8.8.4.4", dnsNotice.Body);
        Assert.True(dnsNotice.FromEngineState);
    }

    [Fact]
    public void FromEngineStartFailure_skips_user_cancellation_and_accepts_real_errors()
    {
        Assert.Null(ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", "Запуск отменён: движки остановили."));
        Assert.Null(ProblemDetector.FromEngineStartFailure("Перезапустить движки не вышло", "Перезапуск отменен пользователем."));

        var notice = ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", "sing-box.exe не найден в engines/.");
        Assert.NotNull(notice);
        Assert.StartsWith("engine-start:", notice.Key);
        Assert.Contains("sing-box.exe", notice.Body);
        Assert.Contains("sing-box.exe", notice.SuggestedDescription);
    }

    [Fact]
    public void FromUnhandledException_FromUpdateFailure_and_FromDoctor_build_expected_notices()
    {
        var guiNotice = ProblemDetector.FromUnhandledException(new InvalidOperationException("Сбой раскладки"));
        Assert.Equal("gui:InvalidOperationException", guiNotice.Key);
        Assert.Contains("InvalidOperationException", guiNotice.Body);
        Assert.False(guiNotice.FromEngineState);

        Assert.Null(ProblemDetector.FromUpdateFailure([]));
        var updateNotice = ProblemDetector.FromUpdateFailure(["NetZapret.exe", "Monkey64.sys"]);
        Assert.NotNull(updateNotice);
        Assert.Equal("update-failed", updateNotice.Key);
        Assert.Contains("Monkey64.sys", updateNotice.Body);

        var okSections = new[]
        {
            new DoctorSection("Движки", [new DoctorCheck("Все работают", DoctorLevel.Ok), new DoctorCheck("Мелкая оговорка", DoctorLevel.Warn)]),
        };
        Assert.Null(ProblemDetector.FromDoctor(okSections));

        var badSections = new[]
        {
            new DoctorSection("Движки", [new DoctorCheck("Поднят чужой туннель Happ", DoctorLevel.Bad)]),
        };
        var doctorNotice = ProblemDetector.FromDoctor(badSections);
        Assert.NotNull(doctorNotice);
        Assert.StartsWith("doctor:", doctorNotice.Key);
        Assert.Contains("Happ", doctorNotice.Body);
        Assert.False(doctorNotice.FromEngineState);
    }

    [Fact]
    public void ProblemOfferGate_deduplicates_same_key_and_respects_cooldown_for_background_notices()
    {
        var now = new DateTimeOffset(2026, 12, 9, 13, 0, 0, TimeSpan.Zero);
        var gate = new ProblemOfferGate(TimeSpan.FromMinutes(3), () => now);

        var first = new ProblemNotice("service:winws2:NZ-WD-433", "winws2", "Ошибка 1", "Описание 1", FromEngineState: true);
        var second = new ProblemNotice("service:dns-down", "DNS", "Ошибка 2", "Описание 2", FromEngineState: true);
        var third = new ProblemNotice("engine-start:missing", "Старт", "Ошибка 3", "Описание 3", FromEngineState: true);

        Assert.True(gate.TryAccept(first));
        // Повтор того же ключа не пропускается даже позже и даже при immediateUserAction.
        now = now.AddMinutes(10);
        Assert.False(gate.TryAccept(first));
        Assert.False(gate.TryAccept(first, immediateUserAction: true));

        // Сбрасываем часы назад в окно паузы от first: другая фоновая проблема ждёт паузу.
        now = new DateTimeOffset(2026, 12, 9, 13, 1, 0, TimeSpan.Zero);
        Assert.False(gate.TryAccept(second));

        // Но свежая ошибка по прямому действию пользователя пробивает паузу между разными проблемами.
        Assert.True(gate.TryAccept(third, immediateUserAction: true));

        // После окончания паузы следующая фоновая проблема снова проходит.
        now = now.AddMinutes(4);
        Assert.True(gate.TryAccept(second));
    }

    [Theory]
    [InlineData(2, "2 перезапуска", "2 раза")]
    [InlineData(3, "3 перезапуска", "3 раза")]
    [InlineData(5, "5 перезапусков", "5 раз")]
    [InlineData(11, "11 перезапусков", "11 раз")]
    [InlineData(21, "21 перезапуск", "21 раз")]
    public void DetectFromState_uses_russian_plural_for_restart_counts(int restarts, string expectedDesc, string expectedBody)
    {
        var state = State(new ServiceState
        {
            Name = "winws2",
            Health = ServiceHealth.Dead,
            RestartCount = restarts,
        });

        var notice = ProblemDetector.DetectFromState(state, supervisorAlive: true);

        Assert.NotNull(notice);
        Assert.Contains(expectedDesc, notice.SuggestedDescription);
        Assert.Contains(expectedBody, notice.Body);
    }

    [Fact]
    public void FromFaultedService_keeps_full_error_in_SuggestedDescription_and_trims_Body_on_word_boundary()
    {
        const string longError =
            "процесс завершился с кодом 1: cannot bind 127.0.0.1:1443: Обычно разрешается только одно использование "
            + "адреса сокета (протокол/сетевой адрес/порт). (os error 10048) — порт службы tg-ws-proxy занят другой программой";

        var state = State(new ServiceState
        {
            Name = TgWsProxyService.ServiceName,
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-PORT-INUSE",
            LastError = longError,
        });

        var notice = ProblemDetector.DetectFromState(state, supervisorAlive: true);

        Assert.NotNull(notice);
        Assert.Contains(longError, notice.SuggestedDescription);
        Assert.DoesNotContain("…", notice.SuggestedDescription);
        Assert.Contains("…", notice.Body);
        Assert.DoesNotContain("протокол/се…", notice.Body);
    }

    [Fact]
    public void FromDoctor_skips_non_reportable_user_environment_checks_and_keeps_engine_failures()
    {
        var userOnly = new[]
        {
            new DoctorSection("Имена и hosts", [
                new DoctorCheck("Резолвер 8.8.8.8 отвечает заглушкой", DoctorLevel.Bad, OfferReport: false),
            ]),
            new DoctorSection("Другие VPN-клиенты", [
                new DoctorCheck("Поднят чужой туннель", DoctorLevel.Bad, OfferReport: false),
            ]),
        };

        Assert.Null(ProblemDetector.FromDoctor(userOnly));

        var mixed = new[]
        {
            userOnly[0],
            new DoctorSection("Супервизор", [
                new DoctorCheck("winws2: не поднимается — [NZ-WD-433]", DoctorLevel.Bad),
            ]),
        };

        var notice = ProblemDetector.FromDoctor(mixed);
        Assert.NotNull(notice);
        Assert.Contains("Супервизор", notice.Title);
        Assert.Contains("NZ-WD-433", notice.SuggestedDescription);

        // Проверяем разметку Doctor: DNS движка и отсутствие секрета TG Proxy не шлют отчёт из «Диагностики»,
        // а пропавший файл из поставки — шлёт.
        var dnsBad = Doctor.EngineDns(State(new ServiceState
        {
            Name = "DNS",
            Health = ServiceHealth.Degraded,
            DnsDown = true,
            DnsNotice = "резолвер 8.8.4.4 не отвечает",
        }));
        Assert.NotNull(dnsBad);
        Assert.Equal(DoctorLevel.Bad, dnsBad.Level);
        Assert.False(dnsBad.OfferReport);

        var tempDir = Path.Combine(Path.GetTempPath(), $"nz-doc-tg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeExe = Path.Combine(tempDir, "tg-ws-proxy.exe");
            File.WriteAllText(fakeExe, string.Empty);

            var noSecret = Doctor.TelegramProxy(
                new NetZapret.Core.AppSettings { TelegramProxy = true, TelegramProxySecret = "" },
                executable: fakeExe);
            Assert.Contains(noSecret, c => c.Level == DoctorLevel.Bad && !c.OfferReport);

            var missingExe = Doctor.TelegramProxy(
                new NetZapret.Core.AppSettings { TelegramProxy = true, TelegramProxySecret = new string('a', 32) },
                executable: Path.Combine(tempDir, "missing.exe"));
            Assert.Contains(missingExe, c => c.Level == DoctorLevel.Bad && c.OfferReport);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Assert.True(Doctor.IsOwnListProblem("правило #1: config/lists/own/programs/marvel.txt: список пуст"));
        Assert.True(Doctor.IsOwnListProblem(@"правило #2: config\lists\own\my.txt: список пуст"));
        Assert.False(Doctor.IsOwnListProblem("правило #3: lists/discord.txt: список доменов не найден"));
    }

    /// <summary>
    /// Ошибка <c>configure tun interface: set ipv4 address: The object already exists</c>
    /// (отчёт NZ-C2BC4E, 12.12: поднят чужой VPN Happ на 172.19.0.1/30) классифицируется как
    /// <c>NZ-SB-TUN-ADDR-INUSE</c> (Permanent) и не поднимает всплывающее предложение отправить отчёт.
    /// </summary>
    [Fact]
    public void TunAddressAlreadyExists_is_classified_permanent_and_does_not_offer_report()
    {
        const string fatal = "FATAL[0000] start service: start inbound: start inbound/tun[tun-in]: "
            + "configure tun interface: set ipv4 address: The object already exists.";

        var match = EngineErrors.DiagnoseSingBox(1, fatal);
        Assert.NotNull(match);
        Assert.Equal("NZ-SB-TUN-ADDR-INUSE", match.Code);
        Assert.True(match.Permanent);
        Assert.Contains("Happ", match.Advice);
        Assert.Contains("sing-box.exe", match.Advice);
        Assert.Contains("NetZapret", match.Advice);

        var (title, advice) = EngineErrors.DescribeKnownCode("NZ-SB-TUN-ADDR-INUSE");
        Assert.Contains("NetZapret", title);
        Assert.Contains("sing-box.exe", advice);

        var scan = EngineErrors.ScanReport(null, null, [("sing-box.log", fatal)]);
        Assert.Single(scan, f => f.Code == "NZ-SB-TUN-ADDR-INUSE");

        // Ошибка ERROR_PRIVILEGE_NOT_HELD при создании Wintun (отчёт NZ-C5C628, 15.12):
        // классифицируется как NZ-SB-WINTUN-LOAD (Permanent: true), чтобы sing-box не крутил
        // бесконечные перезапуски, и упоминает SeDebugPrivilege / Vanguard.
        const string privFatal = "FATAL[0000] start service: start inbound: start inbound/tun[tun-in]: "
            + "configure tun interface: A required privilege is not held by the client.";
        var privMatch = EngineErrors.DiagnoseSingBox(1, privFatal);
        Assert.NotNull(privMatch);
        Assert.Equal("NZ-SB-WINTUN-LOAD", privMatch.Code);
        Assert.True(privMatch.Permanent);
        Assert.Contains("SeDebugPrivilege", privMatch.Advice);

        var privVanguard = EngineErrors.DiagnoseSingBox(
            1, privFatal, new NetZapret.Core.Diagnostics.VanguardState(false, null, false, true));
        Assert.NotNull(privVanguard);
        Assert.Equal("NZ-SB-WINTUN-LOAD", privVanguard.Code);
        Assert.Contains("Vanguard", privVanguard.Advice);

        var privRu = EngineErrors.DiagnoseSingBox(1, "configure tun interface: Клиент не обладает требуемыми правами.");
        Assert.NotNull(privRu);
        Assert.Equal("NZ-SB-WINTUN-LOAD", privRu.Code);
        Assert.True(privRu.Permanent);

        var privScan = EngineErrors.ScanReport(null, null, [("sing-box.log", privFatal)]);
        Assert.Single(privScan, f => f.Code == "NZ-SB-WINTUN-LOAD");

        // ERROR_NOT_READY и WAIT_TIMEOUT при создании Wintun (отчёты NZ-6FA90E / NZ-C86DAE, 16.12).
        const string notReadyFatal = "FATAL[0015] start service: start inbound: start inbound/tun[tun-in]: "
            + "configure tun interface: The device is not ready for use.";
        var notReady = EngineErrors.DiagnoseSingBox(1, notReadyFatal);
        Assert.NotNull(notReady);
        Assert.Equal("NZ-SB-WINTUN-LOAD", notReady.Code);
        Assert.True(notReady.Permanent);
        Assert.Contains("ESET", notReady.Advice);

        var notReadyRu = EngineErrors.DiagnoseSingBox(1, "configure tun interface: Устройство не готово.");
        Assert.NotNull(notReadyRu);
        Assert.Equal("NZ-SB-WINTUN-LOAD", notReadyRu.Code);
        Assert.True(notReadyRu.Permanent);

        const string waitTimeoutFatal = "FATAL[0015] start service: start inbound: start inbound/tun[tun-in]: "
            + "configure tun interface: The wait operation timed out.";
        var waitTimeout = EngineErrors.DiagnoseSingBox(1, waitTimeoutFatal);
        Assert.NotNull(waitTimeout);
        Assert.Equal("NZ-SB-WINTUN-LOAD", waitTimeout.Code);
        Assert.False(waitTimeout.Permanent);

        var notReadyScan = EngineErrors.ScanReport(null, null, [("sing-box.log", notReadyFatal + "\n" + waitTimeoutFatal)]);
        var notReadyFinding = Assert.Single(notReadyScan, f => f.Code == "NZ-SB-WINTUN-LOAD");
        Assert.Equal(2, notReadyFinding.Count);

        // Подсказка Doctor про реальный адрес вместо подставного упоминает встроенный DoH Windows 11 (NZ-C6AA86).
        var causeWithLinkLocal = Doctor.FormatRealTunnelNameCause(hasMissedResolvers: false, ["fe80::1/128"]);
        Assert.Contains("fe80::1/128", causeWithLinkLocal);
        Assert.Contains("встроенный DoH", causeWithLinkLocal);

        var causeGeneral = Doctor.FormatRealTunnelNameCause(hasMissedResolvers: false, []);
        Assert.Contains("встроенный DoH", causeGeneral);
        Assert.Contains("YogaDNS", causeGeneral);

        var faultedState = State(new ServiceState
        {
            Name = NetZapret.Proxy.DnsEngine.ServiceName,
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-SB-TUN-ADDR-INUSE",
            LastError = fatal,
        });
        Assert.Null(ProblemDetector.DetectFromState(faultedState, supervisorAlive: true));

        var deadState = State(new ServiceState
        {
            Name = NetZapret.Proxy.DnsEngine.ServiceName,
            Health = ServiceHealth.Dead,
            RestartCount = 2,
            LastErrorCode = "NZ-SB-TUN-ADDR-INUSE",
            LastError = fatal,
        });
        Assert.Null(ProblemDetector.DetectFromState(deadState, supervisorAlive: true));
    }

    [Fact]
    public void FromEngineStartFailure_skips_html_subscription_body_error()
    {
        var msg = $"Конфиг не собрался: ни подписки, ни ключи не дали серверов: «Подписка 1» — не разобралась: {NetZapret.Subscriptions.SubscriptionParser.HtmlBodyError}.";

        Assert.Null(ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", msg));
    }

    [Fact]
    public void FromEngineStartFailure_skips_missing_tunnel_exit_message()
    {
        const string msg = "Ни подписки, ни WARP — заворачивать трафик некуда. Добавьте ссылку в разделе «VPN» либо включите там же бесплатный WARP.";

        Assert.True(ProblemDetector.IsMissingTunnelExitMessage(msg));
        Assert.Null(ProblemDetector.FromEngineStartFailure("Перезапустить движки не вышло", msg));
        Assert.Null(ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", msg));
        Assert.False(ProblemDetector.IsMissingTunnelExitMessage("Не удалось запустить: отказано в доступе"));
    }

    /// <summary>
    /// В «Диагностике» одиночный Dead (RestartCount &lt; 2) во время короткого автоперезапуска
    /// и внешний конфликт NZ-SB-TUN-ADDR-INUSE остаются красными строками, но не дёргают
    /// предложение прислать отчёт (отчёт NZ-5CC0D7, 14.12).
    /// </summary>
    [Fact]
    public void DoctorSupervisor_skips_report_on_single_dead_and_external_conflict_but_keeps_repeated_or_faulted()
    {
        var firstDead = Doctor.SupervisorServices(State(new ServiceState
        {
            Name = "winws2",
            Health = ServiceHealth.Dead,
            RestartCount = 0,
            LastErrorCode = "NZ-WD-WFP-INUSE",
            LastError = "фильтр занят",
        }));
        var single = Assert.Single(firstDead);
        Assert.Equal(DoctorLevel.Bad, single.Level);
        Assert.False(single.OfferReport);
        Assert.Null(ProblemDetector.FromDoctor([new("Супервизор", firstDead)]));

        var repeatedDead = Doctor.SupervisorServices(State(new ServiceState
        {
            Name = "winws2",
            Health = ServiceHealth.Dead,
            RestartCount = 2,
            LastErrorCode = "NZ-WD-CONFIG",
            LastError = "ошибка параметров пресета",
        }));
        Assert.True(Assert.Single(repeatedDead).OfferReport);
        Assert.NotNull(ProblemDetector.FromDoctor([new("Супервизор", repeatedDead)]));

        var faulted = Doctor.SupervisorServices(State(new ServiceState
        {
            Name = "winws2",
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-WD-CONFIG",
            LastError = "ошибка параметров пресета",
        }));
        Assert.True(Assert.Single(faulted).OfferReport);

        // Залипший WFP/BFE (отчёт NZ-539467, 15.12): красная строка с инструкцией «Перезагрузка»
        // остаётся, но всплывающий тост «Отправить отчёт?» не поднимается ни по состоянию, ни по Doctor.
        var wfpFaultedState = State(new ServiceState
        {
            Name = "winws2",
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-WD-WFP-INUSE",
            LastError = "драйвер Monkey был выгружен, но Windows (WFP/BFE) не даёт открыть фильтр — нужна перезагрузка",
        });
        Assert.Null(ProblemDetector.DetectFromState(wfpFaultedState, supervisorAlive: true));
        var wfpDoctor = Doctor.SupervisorServices(wfpFaultedState);
        Assert.Equal(DoctorLevel.Bad, Assert.Single(wfpDoctor).Level);
        Assert.False(Assert.Single(wfpDoctor).OfferReport);
        Assert.Null(ProblemDetector.FromDoctor([new("Супервизор", wfpDoctor)]));

        var happConflict = Doctor.SupervisorServices(State(new ServiceState
        {
            Name = NetZapret.Proxy.DnsEngine.ServiceName,
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-SB-TUN-ADDR-INUSE",
            LastError = "set ipv4 address: The object already exists.",
        }));
        Assert.Equal(DoctorLevel.Bad, Assert.Single(happConflict).Level);
        Assert.False(Assert.Single(happConflict).OfferReport);
    }

    /// <summary>
    /// В «Десинке» с движком ради DNS (NeedsDnsEngine) туннеля нет: «Диагностика» должна
    /// писать «движком, напрямую», а не «путь — через туннель» (отчёт NZ-2C3C98, 14.12).
    /// </summary>
    [Fact]
    public void DoctorFormatEngineDnsSummary_describes_desync_dns_engine_without_tunnel()
    {
        var desyncDns = new NetZapret.Core.AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.DesyncOnly,
            DesyncEnabled = true,
            TunnelEnabled = false,
            DnsVia = NetZapret.Core.DnsRoute.Tunnel,
            DnsServer = "8.8.4.4",
            SpareDnsServer = "1.1.1.1",
        };
        var text = Doctor.FormatEngineDnsSummary(desyncDns);
        Assert.Contains("движком, напрямую", text);
        Assert.Contains("запасной", text);
        Assert.DoesNotContain("через туннель", text);

        var hybridTunnelDns = new NetZapret.Core.AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            WarpEnabled = true,
            DnsVia = NetZapret.Core.DnsRoute.Tunnel,
            DnsServer = "8.8.4.4",
            SpareDnsServer = "1.1.1.1",
        };
        var hybridText = Doctor.FormatEngineDnsSummary(hybridTunnelDns);
        Assert.Contains("путь — через туннель", hybridText);
        Assert.DoesNotContain("запасной", hybridText);
    }

    /// <summary>
    /// Отчёты NZ-57F360 (17.12) и NZ-31F204 (18.12): когда локальный порт занят названной
    /// сторонней программой (zapret-telegram, TgWsProxy_windows) или зарезервирован Windows/Hyper-V
    /// (NZ-PORT-FORBIDDEN), красная строка в «Диагностике» остаётся, но тост «Отправить отчёт?»
    /// не поднимается; если порт держит наш движок или владелец неизвестен — тост сохраняется.
    /// </summary>
    [Fact]
    public void ExternalPortConflicts_skip_report_offer_while_own_or_unknown_occupier_keeps_it()
    {
        var foreignBusy = State(new ServiceState
        {
            Name = TgWsProxyService.ServiceName,
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-PORT-INUSE",
            LastError = "процесс завершился с кодом 1: cannot bind 127.0.0.1:1443 — порт службы tg-ws-proxy занят программой zapret-telegram (PID 12060) — закройте её или смените порт в настройках",
        });
        Assert.Null(ProblemDetector.DetectFromState(foreignBusy, supervisorAlive: true));
        var foreignDoc = Assert.Single(Doctor.SupervisorServices(foreignBusy));
        Assert.Equal(DoctorLevel.Bad, foreignDoc.Level);
        Assert.False(foreignDoc.OfferReport);

        var forbidden = State(new ServiceState
        {
            Name = TgWsProxyService.ServiceName,
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-PORT-FORBIDDEN",
            LastError = "порт службы tg-ws-proxy зарезервирован системой (Hyper-V / WinNAT) — смените порт в настройках",
        });
        Assert.Null(ProblemDetector.DetectFromState(forbidden, supervisorAlive: true));
        var forbiddenDoc = Assert.Single(Doctor.SupervisorServices(forbidden));
        Assert.Equal(DoctorLevel.Bad, forbiddenDoc.Level);
        Assert.False(forbiddenDoc.OfferReport);

        var ownBusy = State(new ServiceState
        {
            Name = TgWsProxyService.ServiceName,
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-PORT-INUSE",
            LastError = "процесс завершился с кодом 1: cannot bind 127.0.0.1:1443 — порт службы tg-ws-proxy занят программой tg-ws-proxy (PID 4242) — закройте её или смените порт в настройках",
        });
        Assert.NotNull(ProblemDetector.DetectFromState(ownBusy, supervisorAlive: true));
        Assert.True(Assert.Single(Doctor.SupervisorServices(ownBusy)).OfferReport);

        var unknownBusy = State(new ServiceState
        {
            Name = TgWsProxyService.ServiceName,
            Health = ServiceHealth.Faulted,
            LastErrorCode = "NZ-PORT-INUSE",
            LastError = "процесс завершился с кодом 1: cannot bind 127.0.0.1:1443 — порт службы tg-ws-proxy занят программой ? (PID 9999) — закройте её или смените порт в настройках",
        });
        Assert.NotNull(ProblemDetector.DetectFromState(unknownBusy, supervisorAlive: true));
        Assert.True(Assert.Single(Doctor.SupervisorServices(unknownBusy)).OfferReport);
    }

    /// <summary>
    /// Отчёт NZ-6AB1F0 (20.12): <c>NZ-START-TIMEOUT</c> при поднятом чужом VPN-туннеле
    /// оставляет красную строку с инструкцией в «Диагностике», но не дёргает всплывающий тост
    /// «Отправить отчёт?»; таймаут без чужого туннеля сохраняет предложение отчёта.
    /// </summary>
    [Fact]
    public void StartTimeoutWithForeignTunnel_skips_report_offer_while_plain_timeout_keeps_it()
    {
        var (foreignTimeoutError, _) = SingBoxService.DescribeReadinessTimeout(
            9090,
            TimeSpan.FromSeconds(40),
            slowNetworkInit: true,
            [new NetZapret.Core.Diagnostics.OtherTunnel("Tailscale", "Tailscale Tunnel")]);

        var withForeign = State(new ServiceState
        {
            Name = "sing-box",
            Health = ServiceHealth.Faulted,
            RestartCount = 5,
            LastErrorCode = EngineErrors.StartTimeout,
            LastError = foreignTimeoutError,
        });
        Assert.Null(ProblemDetector.DetectFromState(withForeign, supervisorAlive: true));
        var foreignDoc = Assert.Single(Doctor.SupervisorServices(withForeign));
        Assert.Equal(DoctorLevel.Bad, foreignDoc.Level);
        Assert.False(foreignDoc.OfferReport);
        Assert.Null(ProblemDetector.FromDoctor([new("Супервизор", [foreignDoc])]));

        var (slowOnlyError, _) = SingBoxService.DescribeReadinessTimeout(
            9090,
            TimeSpan.FromSeconds(40),
            slowNetworkInit: true,
            []);

        var withoutForeign = State(new ServiceState
        {
            Name = "sing-box",
            Health = ServiceHealth.Faulted,
            RestartCount = 5,
            LastErrorCode = EngineErrors.StartTimeout,
            LastError = slowOnlyError,
        });
        Assert.NotNull(ProblemDetector.DetectFromState(withoutForeign, supervisorAlive: true));
        Assert.True(Assert.Single(Doctor.SupervisorServices(withoutForeign)).OfferReport);
    }

    private sealed class FakeDirectWriteFileNotFoundException(string message, string stackTrace)
        : FileNotFoundException(message)
    {
        public override string StackTrace => stackTrace;
        public override string ToString() => $"{typeof(FileNotFoundException).FullName}: {Message}\n{StackTrace}";
    }

    private sealed class FakeDirectWriteComException(string message, int hr, string stackTrace)
        : System.Runtime.InteropServices.COMException(message, hr)
    {
        public override string StackTrace => stackTrace;
        public override string ToString() => $"{typeof(System.Runtime.InteropServices.COMException).FullName} (0x{unchecked((uint)HResult):X8}): {Message}\n{StackTrace}";
    }

    /// <summary>
    /// Отчёты NZ-F923C5, NZ-D670AC, NZ-8DDC8B (22–23.12): системный сбой кэша шрифтов DirectWrite
    /// получает спокойное пояснение (файлы NetZapret на месте, советы по FontCache и шрифту)
    /// и не поднимает предложение прислать отчёт.
    /// </summary>
    [Fact]
    public void DirectWriteFontError_gets_calm_explanation_and_skips_report_offer()
    {
        var fontFileMissing = new FakeDirectWriteFileNotFoundException(
            "Unable to find the specified file.",
            "   at MS.Internal.Text.TextInterface.Native.Util.ConvertHresultToException(Int32 hr)\n"
            + "   at MS.Internal.Text.TextInterface.Font.AddFontFaceToCache()");

        Assert.True(ProblemDetector.IsDirectWriteFontError(fontFileMissing));
        var pres = ProblemDetector.DescribeGuiException(fontFileMissing, fatal: false, fontFileMissing.Message);
        Assert.False(pres.OfferReport);
        Assert.Equal("gui:directwrite-font", pres.DeduplicationKey);
        Assert.Contains("DirectWrite", pres.DialogText);
        Assert.Contains("FontCache", pres.DialogText);
        Assert.Contains("Оформление", pres.DialogText);
        Assert.Contains("файлы NetZapret на месте", pres.DialogText);

        var comErr = new FakeDirectWriteComException(
            "0xFFFFFC18",
            unchecked((int)0x80004005),
            "   at MS.Internal.Text.TextInterface.Native.Util.ConvertHresultToException(Int32 hr)\n"
            + "   at MS.Internal.Text.TextInterface.TextAnalyzer.GetGlyphs()");
        Assert.True(ProblemDetector.IsDirectWriteFontError(comErr));
        Assert.False(ProblemDetector.DescribeGuiException(comErr, fatal: false, comErr.Message).OfferReport);

        // Вложенное исключение DirectWrite внутри обёртки также распознаётся.
        var wrapped = new InvalidOperationException("WPF layout failed", fontFileMissing);
        Assert.True(ProblemDetector.IsDirectWriteFontError(wrapped));

        // Обычный FileNotFoundException вне DirectWrite по-прежнему предлагает отчёт.
        var normalMissing = new FakeDirectWriteFileNotFoundException(
            "missing.json",
            "   at NetZapret.Gui.MainWindow.Load()");
        Assert.False(ProblemDetector.IsDirectWriteFontError(normalMissing));
        var normalPres = ProblemDetector.DescribeGuiException(normalMissing, fatal: false, normalMissing.Message);
        Assert.True(normalPres.OfferReport);
        Assert.Contains("Произошёл сбой", normalPres.DialogText);
    }

    /// <summary>
    /// Отчёт NZ-8EA4C6 (24.12): пересылка IPv4 (<c>IPv4 forwarding</c>) на основном адаптере
    /// ломает привязку интерфейса у <c>sing-box</c>. Проверяем распознавание в <c>EngineErrors</c>,
    /// фильтрацию не-туннельных адаптеров в <c>NetworkSnapshot</c> и красную строку <c>Doctor</c>
    /// без всплывающего предложения прислать отчёт.
    /// </summary>
    [Fact]
    public void Ipv4ForwardingOnDefaultAdapterIsDiagnosedInEngineErrorsNetworkSnapshotAndDoctor()
    {
        const string warn = "WARN[0000] inbound/tun[tun-in]: IPv4 forwarding is enabled on Ethernet, "
            + "which makes Windows ignore interface binding and route outbound connections back into the TUN; "
            + "if it is enabled by Mobile Hotspot or Internet Connection Sharing, share the TUN interface instead";

        var findings = EngineErrors.ScanReport(null, null, [("sing-box.log", warn)]);
        var finding = Assert.Single(findings, f => f.Code == "NZ-SB-IPV4-FWD");
        Assert.Contains("Мобильного хотспота", finding.Advice);

        var routes = new[]
        {
            new NetworkSnapshot.ForwardRouteRow(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.IPAddress.Any,
                0,
                System.Net.IPAddress.Parse("192.168.1.1"),
                InterfaceIndex: 10,
                Metric: 200),
            new NetworkSnapshot.ForwardRouteRow(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.IPAddress.Any,
                0,
                System.Net.IPAddress.Any,
                InterfaceIndex: 20,
                Metric: 0),
        };
        var adapters = new Dictionary<uint, NetworkSnapshot.AdapterInfo>
        {
            [10] = new("Ethernet", "Realtek PCIe Ethernet Controller",
                System.Net.NetworkInformation.NetworkInterfaceType.Ethernet,
                System.Net.NetworkInformation.OperationalStatus.Up),
            [20] = new("netzapret0", "sing-tun Tunnel",
                System.Net.NetworkInformation.NetworkInterfaceType.Tunnel,
                System.Net.NetworkInformation.OperationalStatus.Up),
        };

        // У TUN netzapret0 forwarding включён штатно — попадает только физический Ethernet.
        var badAdapters = NetworkSnapshot.FindIpv4ForwardingDefaultAdapters(routes, new HashSet<uint> { 10, 20 }, adapters);
        Assert.Equal(["Ethernet"], badAdapters);

        // Если forwarding включён только у TUN — проблем нет.
        Assert.Empty(NetworkSnapshot.FindIpv4ForwardingDefaultAdapters(routes, new HashSet<uint> { 20 }, adapters));

        // Doctor предупреждает в «Гибриде» и в «Десинке» с DNS-движком, без тоста отчёта;
        // в «Десинке» без DNS-движка (TUN нет) молчит.
        var hybrid = new NetZapret.Core.AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            WarpEnabled = true,
        };
        var check = Doctor.CheckIpv4Forwarding(hybrid, badAdapters);
        Assert.NotNull(check);
        Assert.Equal(DoctorLevel.Bad, check.Level);
        Assert.False(check.OfferReport);
        Assert.Contains("Ethernet", check.Text);
        Assert.Contains("Мобильный хотспот", check.Text);
        Assert.Null(ProblemDetector.FromDoctor([new("Другие VPN-клиенты", [check])]));

        var desyncNoDns = new NetZapret.Core.AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.DesyncOnly,
            DesyncEnabled = true,
            TunnelEnabled = false,
            DnsEngineInDesync = false,
            DnsVia = NetZapret.Core.DnsRoute.Direct,
        };
        Assert.Null(Doctor.CheckIpv4Forwarding(desyncNoDns, badAdapters));
    }

    /// <summary>
    /// Локальный DNS-прокси Cloudflare WARP (<c>127.0.2.2</c>/<c>127.0.2.3</c>) и сторонний
    /// loopback-DNS (<c>127.0.0.1</c>/<c>::1</c>) на сетевом адаптере диагностируются в
    /// <c>Doctor</c> без всплывающего предложения прислать отчёт (отчёт NZ-75EDC3, 25.12).
    /// </summary>
    [Fact]
    public void LoopbackDnsProxyAndWarpDnsAreDiagnosedInDoctorWithoutReportOffer()
    {
        var hybrid = new NetZapret.Core.AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            WarpEnabled = true,
        };
        var tunnelAll = new NetZapret.Core.AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.ProxyAll,
            DesyncEnabled = false,
            TunnelEnabled = true,
            WarpEnabled = true,
        };
        var desyncNoDns = new NetZapret.Core.AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.DesyncOnly,
            DesyncEnabled = true,
            TunnelEnabled = false,
            DnsEngineInDesync = false,
            DnsVia = NetZapret.Core.DnsRoute.Direct,
        };

        Assert.Null(Doctor.CheckLoopbackDnsProxies(hybrid, []));

        var warpHybrid = Doctor.CheckLoopbackDnsProxies(hybrid, ["127.0.2.2", "127.0.2.3"]);
        Assert.NotNull(warpHybrid);
        Assert.Equal(DoctorLevel.Bad, warpHybrid.Level);
        Assert.False(warpHybrid.OfferReport);
        Assert.Contains("Cloudflare WARP", warpHybrid.Text);
        Assert.Contains("127.0.2.2, 127.0.2.3", warpHybrid.Text);
        Assert.Contains("через VPN", warpHybrid.Text);
        Assert.Null(ProblemDetector.FromDoctor([new("Имена и hosts", [warpHybrid])]));

        var warpTunnel = Doctor.CheckLoopbackDnsProxies(tunnelAll, ["127.0.2.2"]);
        Assert.NotNull(warpTunnel);
        Assert.Equal(DoctorLevel.Bad, warpTunnel.Level);
        Assert.False(warpTunnel.OfferReport);
        Assert.Contains("Cloudflare WARP", warpTunnel.Text);

        // В «Десинке» без DNS-движка WARP — только оговорка, а обычный 127.0.0.1 не вызывает жалоб.
        var warpDesync = Doctor.CheckLoopbackDnsProxies(desyncNoDns, ["127.0.2.2", "127.0.2.3"]);
        Assert.NotNull(warpDesync);
        Assert.Equal(DoctorLevel.Warn, warpDesync.Level);
        Assert.Contains("Cloudflare WARP", warpDesync.Text);

        Assert.Null(Doctor.CheckLoopbackDnsProxies(desyncNoDns, ["127.0.0.1", "::1"]));

        var localHybrid = Doctor.CheckLoopbackDnsProxies(hybrid, ["127.0.0.1", "::1"]);
        Assert.NotNull(localHybrid);
        Assert.Equal(DoctorLevel.Bad, localHybrid.Level);
        Assert.False(localHybrid.OfferReport);
        Assert.Contains("127.0.0.1, ::1", localHybrid.Text);
        Assert.Null(ProblemDetector.FromDoctor([new("Имена и hosts", [localHybrid])]));

        var causeWarp = Doctor.FormatRealTunnelNameCause(false, [], ["127.0.2.2", "127.0.2.3"]);
        Assert.Contains("Cloudflare WARP", causeWarp);
        Assert.Contains("127.0.2.2, 127.0.2.3", causeWarp);

        var causeLocal = Doctor.FormatRealTunnelNameCause(false, [], ["127.0.0.1"]);
        Assert.Contains("127.0.0.1", causeLocal);
        Assert.Contains("локальный DNS-прокси", causeLocal);
    }

    /// <summary>
    /// Отчёт NZ-3756A5 (26.12): отказ <c>starting TUN interface: The parameter is incorrect.</c>
    /// классифицируется как постоянный код <c>NZ-SB-TUN-PARAM</c>, чтобы супервизор не крутил
    /// пять пустых перезапусков по 62 с.
    /// </summary>
    [Fact]
    public void TunInvalidParameterIsDiagnosedAsPermanentCode()
    {
        const string fatal = "FATAL[0000] start service: post-start inbound: post-start inbound/tun[tun-in]: "
            + "starting TUN interface: The parameter is incorrect.";

        var match = EngineErrors.DiagnoseSingBox(1, fatal);
        Assert.NotNull(match);
        Assert.Equal("NZ-SB-TUN-PARAM", match.Code);
        Assert.True(match.Permanent);
        Assert.Contains("маршрутов TUN", match.Title);

        var (knownTitle, knownAdvice) = EngineErrors.DescribeKnownCode("NZ-SB-TUN-PARAM");
        Assert.Contains("ERROR_INVALID_PARAMETER", knownTitle);
        Assert.Contains("списки адресов", knownAdvice);

        var findings = EngineErrors.ScanReport(null, null, [("sing-box.log", fatal)]);
        var finding = Assert.Single(findings, f => f.Code == "NZ-SB-TUN-PARAM");
        Assert.Equal(1, finding.Count);

        var state = State(new ServiceState
        {
            Name = "sing-box",
            Health = ServiceHealth.Faulted,
            LastExitCode = 1,
            LastErrorCode = "NZ-SB-TUN-PARAM",
            LastError = fatal,
        });
        var notice = ProblemDetector.DetectFromState(state, supervisorAlive: true);
        Assert.NotNull(notice);
        Assert.Equal("service:sing-box:NZ-SB-TUN-PARAM", notice.Key);
    }

    /// <summary>
    /// Отчёт NZ-749961 (27.12): вынесенный на Рабочий стол один NetZapret.exe без config\rules.yaml
    /// и engines\ не должен поднимать всплывающий тост «Отправить отчёт разработчику?».
    /// </summary>
    [Fact]
    public void IncompleteInstallEngineStartFailureDoesNotOfferReport()
    {
        var friendly = InstallRoot.DescribeIncomplete(@"C:\Users\u\Desktop");
        Assert.True(ProblemDetector.IsIncompleteInstallMessage(friendly));
        Assert.Null(ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", friendly));

        const string rawOld = "Конфиг не собрался: Could not find file 'C:\\Users\\u\\Desktop\\config\\rules.yaml'.";
        Assert.True(ProblemDetector.IsIncompleteInstallMessage(rawOld));
        Assert.Null(ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", rawOld));

        // Обычная ошибка запуска по-прежнему предлагает отправить отчёт.
        Assert.False(ProblemDetector.IsIncompleteInstallMessage("Конфиг не собрался: неожиданный сбой сборки."));
        Assert.NotNull(ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", "Конфиг не собрался: неожиданный сбой сборки."));
    }

    /// <summary>
    /// Отчёт NZ-771601 (28.12): когда панель подписки отдала только заглушки
    /// (например, «⬆️ Информация выше ⬆️» и «❌ Достигнут лимит устройств»),
    /// сообщение включает оба текста и подсказку про лимит устройств, а
    /// <see cref="ProblemDetector.FromEngineStartFailure"/> не предлагает слать отчёт.
    /// </summary>
    [Fact]
    public void PanelStubsOnlyEngineStartFailureShowsDeviceLimitHintAndDoesNotOfferReport()
    {
        var header = new Subscriptions.ProxyServer
        {
            Protocol = Subscriptions.ProxyProtocol.Vless,
            Tag = "⬆️ Информация выше ⬆️",
            Host = "0.0.0.0",
            Port = 443,
            Credential = "00000000-0000-0000-0000-000000000000",
        };
        var limit = header with { Tag = "❌ Достигнут лимит устройств" };

        var msg = Proxy.SingBoxConfigCompiler.DescribeNoUsableServers([header, limit]);
        Assert.Contains("⬆️ Информация выше ⬆️", msg);
        Assert.Contains("❌ Достигнут лимит устройств", msg);
        Assert.Contains("заглушка", msg);
        Assert.Contains("личном кабинете", msg);

        Assert.True(ProblemDetector.IsPanelStubsOnlyMessage(msg));
        Assert.Null(ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", msg));

        // Если среди отброшенных есть реальный неподдерживаемый сервер (не только заглушки),
        // предложение отправить отчёт сохраняется.
        var unsupported = new Subscriptions.ProxyServer
        {
            Protocol = Subscriptions.ProxyProtocol.Vless,
            Tag = "BadFlow",
            Host = "203.0.113.10",
            Port = 443,
            Credential = "11111111-1111-1111-1111-111111111111",
            Flow = "unknown-flow",
        };
        var mixedMsg = Proxy.SingBoxConfigCompiler.DescribeNoUsableServers([header, unsupported]);
        Assert.False(ProblemDetector.IsPanelStubsOnlyMessage(mixedMsg));
        Assert.NotNull(ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", mixedMsg));
    }

    /// <summary>
    /// Отчёт NZ-5080D5 (28.12): при выключенной «Защите от утечки DNS» Windows (SMHNR)
    /// может вернуть настоящий IP для имени «через VPN» от роутера мимо TUN; диагностика
    /// должна назвать выключенную «Защиту от утечки DNS» и не поднимать тост отчёта.
    /// </summary>
    [Fact]
    public void RealTunnelNameWithDnsLeakGuardOffExplainsLeakGuardAndDoesNotOfferReport()
    {
        var ip = System.Net.IPAddress.Parse("104.18.2.64");
        var verdict = new Proxy.TunnelNameVerdict(
            Proxy.TunnelNameKind.Real,
            "store.epicgames.com",
            [ip],
            [ip]);

        var offCheck = Doctor.BuildRealTunnelNameCheck(
            verdict,
            hasMissedResolvers: false,
            linkLocalResolvers: [],
            loopbackResolvers: [],
            dnsLeakGuardOff: true);

        Assert.Equal(DoctorLevel.Bad, offCheck.Level);
        Assert.False(offCheck.OfferReport);
        Assert.Contains("Защита от утечки DNS", offCheck.Text);
        Assert.Contains("вкладке «DNS»", offCheck.Text);
        Assert.Null(ProblemDetector.FromDoctor([new("Имена и hosts", [offCheck])]));

        // Когда защита от утечки DNS включена, неизвестная внешняя причина по-прежнему предлагает отчёт.
        var onCheck = Doctor.BuildRealTunnelNameCheck(
            verdict,
            hasMissedResolvers: false,
            linkLocalResolvers: [],
            loopbackResolvers: [],
            dnsLeakGuardOff: false);

        Assert.Equal(DoctorLevel.Bad, onCheck.Level);
        Assert.True(onCheck.OfferReport);
        Assert.Contains("встроенный DoH", onCheck.Text);
        Assert.NotNull(ProblemDetector.FromDoctor([new("Имена и hosts", [onCheck])]));
    }

    private static SupervisorState State(params ServiceState[] services) => new()
    {
        SupervisorProcessId = Environment.ProcessId,
        StartedAt = DateTimeOffset.UtcNow,
        Services = services,
    };
}
