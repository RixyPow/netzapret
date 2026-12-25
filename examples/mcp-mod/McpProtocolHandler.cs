using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using NetZapret.ModApi;

namespace NetZapret.McpMod;

/// <summary>Запись о вызове инструмента MCP для журнала в окне NetZapret.</summary>
public sealed record McpCallRecord(
    DateTime Timestamp,
    string Method,
    string? ToolName,
    bool Ok,
    long DurationMs,
    string Summary);

/// <summary>Уровень требуемых прав для MCP-инструмента.</summary>
public enum McpScope
{
    Read,
    NetworkTest,
    Control,
}

/// <summary>
/// Обработчик протокола MCP (JSON-RPC 2.0, спецификация 2025-03-26 / 2024-11-05)
/// поверх <see cref="IModAutomation"/>.
/// </summary>
public sealed class McpProtocolHandler
{
    public const string ProtocolVersion = "2025-03-26";

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static readonly string ModVersion = ResolveModVersion();

    public const int MaxBatchSize = 64;

    private static string ResolveModVersion()
    {
        var v = typeof(McpProtocolHandler).Assembly.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.4.0";
    }

    private static readonly string AgentInstructions = $"""
        Ты подключён к NetZapret на Windows через официальный MCP-мод (v{ModVersion}).
        Правила безопасной и точной диагностики и починки:
        1. Сперва собери факты: вызови get_status, where (для домена/IP/программы), run_doctor, list_services, list_user_rules, get_hosts_and_pins, list_mod_actions и probe_site / probe_batch. Для массовой проверки сервисов используй run_blockcheck (сравнение с прошлым отчётом встроено), для «сайт открылся, но картинки/кнопки не грузятся» — probe_page_resources, для Discord (обновления, картинки 36 КБ, QUIC, голос и UDP IP Discovery) — check_discord, для YouTube — check_youtube.
        2. Если сайт не разрешается по DNS или блокируется до соединения — проверь активные моды (например, list_mod_actions → invoke_mod_action для adblock:check_domain и, при ложном срабатывании, adblock:allow_domain без перезапуска VPN; при установленном коллекторе бесплатных VPN — collector:status / collector:run).
        3. Не выдумывай и не добавляй домены «по памяти». Чтобы увидеть реальные поддомены, CDN и голые IP сервиса, приложения или игры — используй probe_page_resources (для веб-страницы), смотри состав в list_services, журнал get_watch или запусти живой захват ETW через capture_watch / control_watch.
        4. Лестница починки — от простого к туннелю (VPN всегда последним!):
           - Сначала проверь, не выключен ли сервис (off), не блокирует ли домен AdBlock и не мешает ли битый пин в hosts (get_hosts_and_pins, check_and_refresh_pins(action="check"), restore_hosts_backup).
           - Проверь, какая секция пресета ловит домен (inspect_preset(matchHost=...)), не ломает ли десинк сам сайт (probe_site(mode="check_without_desync") / mode="flaky") и валиден ли пресет (inspect_preset(action="dry_run")).
           - Затем пробуй десинк и перебор рецептов (list_presets_and_recipes с TCP- и UDP-рецептами, fix_site(apply=false), check_discord, aba_test с serviceChangesB — включая seqovl-4pda, multidisorder, hostfakesplit и др.).
           - Если главный домен открывается, а падает поддомен/CDN или конкретный IP из DNS-пула, прогоняй probe_page_resources, fix_site и рецепты десинка с pinnedIp именно по проблемному адресу: обрыв на штатном рецепте нередко пробивается другим рецептом десинка без VPN.
           - Если десинк не помог — проверь пины (check_and_refresh_pins(action="pick", apply=false) / manage_hosts_pins / set_service_route с special="service-pin"|"relay-pin").
           - Переводи сервис в VPN (tunnel) только после замера, показавшего, что десинк и пины не помогают (либо мешает геоблок самого сервиса).
           - Если заблокирован сам TCP-сервер VPN (REALITY/TLS/Trojan) — пробуй pick_tunnel_server_desync или настройку tunnelServerDesync/tunnelServerDesyncRecipe, tlsFragment, realityMlkemAuto; если в режиме «Туннель» игра не дружит с FakeIP 198.18.x.x — проверь fakeIpInFullTunnel=false и tunStack (Gvisor/Mixed/System).
        5. Правила по программе, играм и спискам адресов (MatchKind.Process и MatchKind.IpSet):
           - Программа задаётся единым правилом через set_user_rule(match="process", value="game.exe", mode="direct"|"desync"|"proxy"|"off") либо через add_program_route / update_program_route.
           - direct — выводит программу и из VPN (sing-box process_path_regex), и из десинка (winws2 --applist, весь TCP/UDP/ICMP) без списков и ETW.
           - desync — выводит из VPN; для match="process" и адресных списков match="ipset" (а также адресных частей сервисов через set_service_route) можно задать TCP-рецепт (recipe) и/или UDP-/игровой рецепт (udpRecipe: game-filter, game-udp-fake, game-udp-stun, udp-udplen, udp-quic, pass для щита «Не трогать UDP»; полный список — в list_presets_and_recipes).
           - proxy — в «Туннеле» работает нативно по процессу; в «Гибриде» без полного перехвата TUN использует списки доменов/адресов программы и автопополнение ETW (домены/IP правятся через update_program_route).
        6. Не угадывай пресеты, Game Filter, OptimizeWinws, фейки или рецепты вслепую — проверяй гипотезы через aba_test (атомарный A1 → B → откат к A → A2 с фиксацией IP и гарантированным откатом). Для мгновенной проверки другого VPN-сервера без перезапуска движков используй get_live_tunnel и select_live_server.
        7. Изменения делай по одному; после изменения настроек/правил вызови control_engines(action="restart"), перепроверь проблемные хосты через probe_site / probe_batch и обязательно подтверди правку через manage_snapshots(action="confirm") — иначе при включённом AutoRollbackGuard NetZapret сам откатит конфиг по таймеру.
        8. Не дёргай check_server пачками по десятку серверов подряд, не меняй рабочие маршруты, не относящиеся к задаче, и пользуйся штатными инструментами для «Настроек туннеля» (manage_tunnel_settings, pick_tunnel_server_desync), TG Proxy (get_tg_proxy_status / control_tg_proxy), своих DNS и профилей DNS (manage_custom_dns), пакетов маршрутов (manage_route_bundles), обновлений (check_updates), локального архива (create_support_report) и модов (list_mods / set_mod_enabled / list_mod_actions / invoke_mod_action).
        9. Отправка отчёта разработчику (send_support_report): сначала собери факты (get_status, run_doctor, пробы проблемных хостов, get_logs при ошибках), затем самостоятельно составь структурированное техническое описание проблемы на русском языке в поле description (до 2000 символов: симптомы, режим/пресет, коды ошибок NZ-*, результаты замеров и что уже пробовали — строго без ссылок подписок, ключей VPN, паролей и токенов). Если пользователь уже прямо попросил отправить отчёт — отправляй сразу; иначе сначала покажи составленное описание и спроси подтверждение (и контакт, только если человек сам хочет получить ответ). Обязательно сообщи пользователю выданный ticketId.
        10. Split-DNS, профили DNS и точечный DNS по правилам: используй inspect_dns для разбора скомпилированной секции dns в singbox.json, авто-десинка прямого DoH (desync-doh.txt / winws2-args.txt) и статуса WFP Leak Guard; используй check_dns с testHosts, testActiveUpstreams и testLeakGuard для проверки реального разрешения доменов, FakeIP, живых DoH/DoT-апстримов и блокировки открытого UDP:53. Профили DNS (AppSettings.DnsProfiles) и резолверы модов (modDns) видны в list_servers_and_dns и управляются через manage_custom_dns / update_settings.
            - Приоритет точечного DNS: если проблема касается отдельного сайта, сервиса, своего списка или программы — всегда сначала назначай точечный dns: (direct, tunnel, router, direct:<ip>, tunnel:<ip>, ИД профиля или "" / "default" / "none" для сброса) через set_user_rule, set_service_route, save_own_list, add_program_route или update_program_route. Глобальный DNS (update_settings: dnsMode, dnsServer, directDnsServer, tunnelDnsServer, modDns и др.) меняй только по прямому запросу пользователя или когда сломан сам глобальный DoH-резолвер.
            - Если включён глобальный флаг ignoreRouteDns = true («DNS» → «Дополнительно» → «Игнорировать DNS в маршрутах»), НИКОГДА не выключай его самовольно через update_settings(ignoreRouteDns=false) без явного согласия пользователя — сообщи о флаге и спроси разрешение.
        11. Порядок вычисления маршрутов и перекрытия приоритета: новые правила (set_user_rule, save_own_list, add_program_route) по умолчанию встают в начало списка (position="top"; при необходимости можно передать position="bottom"). После настройки поддоменов и собственных списков вызывай check_route_conflicts, чтобы убедиться, что более общее правило не перекрывает поддомен с другим режимом или DNS; для автоматического поднятия узких правил выше общих используй fix_route_order.
        """;

    private readonly IModAutomation _api;
    private readonly Func<McpSettings> _getSettings;
    private readonly Action<McpCallRecord>? _onCall;
    private readonly McpTraceRecorder? _traces;
    private readonly string _hostVersion;

    public McpProtocolHandler(
        IModAutomation api,
        Func<McpSettings> getSettings,
        string hostVersion = "1.0",
        Action<McpCallRecord>? onCall = null,
        McpTraceRecorder? traceRecorder = null)
    {
        _api = api;
        _getSettings = getSettings;
        _hostVersion = hostVersion;
        _onCall = onCall;
        _traces = traceRecorder;
    }

    /// <summary>
    /// Обрабатывает одно JSON-RPC сообщение (объект или пакет) и возвращает JSON ответа
    /// либо <c>null</c> для уведомлений без <c>id</c>.
    /// </summary>
    public async Task<string?> HandleJsonAsync(string requestJson, CancellationToken cancellationToken)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(requestJson);
        }
        catch (JsonException ex)
        {
            return ErrorResponse(null, -32700, "Некорректный JSON: " + ex.Message).ToJsonString(JsonOut);
        }

        if (root is JsonArray batch)
        {
            if (batch.Count > MaxBatchSize)
                return ErrorResponse(null, -32600, $"Слишком большой пакет JSON-RPC ({batch.Count}, предел {MaxBatchSize}).").ToJsonString(JsonOut);

            var responses = new JsonArray();
            foreach (var item in batch)
            {
                if (item is JsonObject obj)
                {
                    var resp = await HandleSingleAsync(obj, cancellationToken).ConfigureAwait(false);
                    if (resp is not null)
                        responses.Add(resp);
                }
            }

            return responses.Count == 0 ? null : responses.ToJsonString(JsonOut);
        }

        if (root is JsonObject single)
        {
            var resp = await HandleSingleAsync(single, cancellationToken).ConfigureAwait(false);
            return resp?.ToJsonString(JsonOut);
        }

        return ErrorResponse(null, -32600, "Ожидался JSON-RPC объект или массив.").ToJsonString(JsonOut);
    }

    private async Task<JsonObject?> HandleSingleAsync(JsonObject req, CancellationToken cancellationToken)
    {
        var id = req["id"]?.DeepClone();
        var method = Str(req, "method");
        var paramsObj = req["params"] as JsonObject;

        if (string.IsNullOrWhiteSpace(method))
            return id is null ? null : ErrorResponse(id, -32600, "Отсутствует поле method.");

        // Уведомления (без id) не требуют ответа.
        if (method.StartsWith("notifications/", StringComparison.Ordinal))
            return null;

        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            JsonNode? result = method switch
            {
                "initialize" => HandleInitialize(paramsObj),
                "ping" => new JsonObject(),
                "tools/list" => HandleToolsList(),
                "tools/call" => await HandleToolCallAsync(paramsObj, cancellationToken).ConfigureAwait(false),
                "resources/list" => HandleResourcesList(),
                "resources/read" => HandleResourcesRead(paramsObj),
                "prompts/list" => HandlePromptsList(),
                "prompts/get" => HandlePromptsGet(paramsObj),
                _ => null,
            };

            sw.Stop();

            if (result is null)
            {
                _onCall?.Invoke(new McpCallRecord(DateTime.Now, method, null, false, sw.ElapsedMilliseconds, "неизвестный метод"));
                return id is null ? null : ErrorResponse(id, -32601, $"Метод «{method}» не поддерживается.");
            }

            if (method != "tools/call")
                _onCall?.Invoke(new McpCallRecord(DateTime.Now, method, null, true, sw.ElapsedMilliseconds, "ок"));

            return id is null
                ? null
                : new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = result,
                };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            _onCall?.Invoke(new McpCallRecord(DateTime.Now, method, null, false, sw.ElapsedMilliseconds, "отменено"));
            return id is null ? null : ErrorResponse(id, -32000, "Операция отменена.");
        }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException)
        {
            sw.Stop();
            const string upgradeMsg = "Эта возможность требует более новой версии NetZapret.";
            _onCall?.Invoke(new McpCallRecord(DateTime.Now, method, null, false, sw.ElapsedMilliseconds, "требуется обновление NetZapret"));
            return id is null ? null : ErrorResponse(id, -32603, upgradeMsg);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = ScrubSecretText(ex.GetBaseException().Message);
            _onCall?.Invoke(new McpCallRecord(DateTime.Now, method, null, false, sw.ElapsedMilliseconds, msg));
            return id is null ? null : ErrorResponse(id, -32603, msg);
        }
    }

    private JsonObject HandleInitialize(JsonObject? p)
    {
        var clientInfo = p?["clientInfo"] as JsonObject;
        _traces?.StartSession(Str(clientInfo, "name"), Str(clientInfo, "version"));

        return new()
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false },
                ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                ["prompts"] = new JsonObject { ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "netzapret-mcp",
                ["version"] = ModVersion,
                ["title"] = $"NetZapret {_hostVersion} MCP",
            },
            ["instructions"] = AgentInstructions,
        };
    }

    // -------------------------------------------------------------------------
    // Каталог инструментов
    // -------------------------------------------------------------------------

    private JsonObject HandleToolsList()
    {
        var tools = new JsonArray
        {
            // Чтение и диагностика
            ToolDef("get_status", "Текущее состояние NetZapret: режим, пресет, Game Filter, DNS, активный сервер VPN, службы супервизора и нагрузка CPU/RAM.", EmptySchema()),
            ToolDef("get_settings", "Полный безопасный снимок настроек NetZapret (без ссылок подписок и секретов).", EmptySchema()),
            ToolDef("run_doctor", "Полная диагностика NetZapret (Doctor): права, движки, десинк, правила, конфиг туннеля, чужие VPN, hosts, браузеры, супервизор.", EmptySchema()),
            ToolDef("where", "Объясняет, по какому правилу и через какой DNS пойдёт домен, IP-адрес или имя программы.", Schema(
                ("target", "string", "Домен (discord.com), IP-адрес или имя программы (game.exe)", true))),
            ToolDef("list_services", "Список сервисов и их частей из каталога маршрутов с текущим режимом, рецептом, пулом и заводским значением.", Schema(
                ("filter", "string", "Необязательный фильтр по имени сервиса, части или списку", false))),
            ToolDef("list_user_rules", "Список пользовательских правил из rules.user.yaml в порядке вычисления (с индексами).", EmptySchema()),
            ToolDef("check_route_conflicts", "Проверяет порядок вычисления маршрутов: перекрытия поддоменов более общими правилами (с другим режимом или DNS), взаимные циклы между hostlist-списками и противоречия правил с пинами в hosts.", EmptySchema()),
            ToolDef("list_program_routes", "Список маршрутов по программам: единые правила MatchKind.Process (включая recipe и udpRecipe) и оставшиеся смешанные папки.", EmptySchema()),
            ToolDef("list_own_lists", "Список собственных пользовательских списков из config/lists/own/.", EmptySchema()),
            ToolDef("list_presets_and_recipes", "Список всех пресетов winws2, каталогов TCP- и UDP-/игровых рецептов десинка и слотов/образцов фейков.", Schema(
                ("presetName", "string", "Необязательное имя пресета для чтения слотов фейков (по умолчанию текущий)", false),
                ("includeFakes", "boolean", "Включить ли список слотов и образцов подделок (по умолчанию true)", false))),
            ToolDef("list_servers_and_dns", "Список серверов VPN (без ключей), пулов Selective Routing, DNS-провайдеров, пользовательских DNS, именованных профилей DNS, DNS-резолверов модов, режимов DnsCrypt и сводки состояния Split-DNS (dnsState).", EmptySchema()),
            ToolDef("get_logs", "Читает хвост журнала (очищенный от секретов).", Schema(
                ("source", "string", "Источник: supervisor, sing-box, winws2, tg-proxy, watch", true),
                ("maxLines", "integer", "Сколько строк вернуть (1..500, по умолчанию 120)", false),
                ("filter", "string", "Необязательная подстрока для фильтрации", false))),
            ToolDef("get_watch", "Читает свежие записи «Наблюдения» (watch.log) и строит сводку по программам, их доменам и IP.", Schema(
                ("maxEntries", "integer", "Сколько строк вернуть (1..500, по умолчанию 100)", false),
                ("processFilter", "string", "Фильтр по имени программы (например, discord.exe)", false),
                ("hostFilter", "string", "Фильтр по домену или IP", false),
                ("modeFilter", "string", "Фильтр по режиму маршрута", false))),
            ToolDef("get_network_snapshot", "Снимок сетевого окружения Windows: чужие обходы WinDivert, другие VPN, системный прокси, адаптеры, DNS, маршруты, порты.", EmptySchema()),
            ToolDef("get_adapter_dns", "Текущий режим AdapterDns (Keep/Automatic/Resolver), целевые сетевые адаптеры Windows, их статические DNS IPv4/IPv6 и предупреждения.", EmptySchema()),
            ToolDef("get_hosts_and_pins", "Читает системный файл hosts (включая блок NetZapret), текущие пины с профилями посредников, готовые решения пинов и список DoH-посредников.", EmptySchema()),
            ToolDef("get_tg_proxy_status", "Состояние прокси Telegram Desktop (без секрета и ссылок tg://): настройки, запущен ли, порты, итог последней автонастройки доменов Cloudflare.", EmptySchema()),
            ToolDef("list_mods", "Список всех установленных модов NetZapret, их состояние (включён/активен/доверен), ошибки и ожидающие обновления.", EmptySchema()),
            ToolDef("list_mod_actions", "Список действий автоматизации, зарегистрированных активными модами NetZapret (например, проверка и исключение доменов в AdBlock (DNS)).", EmptySchema()),
            ToolDef("get_live_tunnel", "Живое состояние работающего sing-box через Clash API: выбранные узлы в proxy/auto/пулах, трафик и кэшированные задержки (без лишних сетевых проверок к серверам).", EmptySchema()),
            ToolDef("inspect_preset", "Разбор секций пресета winws2, поиск секции для конкретного домена (matchHost), сухая проверка winws2 --dry-run (без перезапуска движков), а также копирование/переименование пользовательских пресетов.", Schema(
                ("action", "string", "inspect (по умолчанию), dry_run, duplicate или rename", false),
                ("presetName", "string", "Имя пресета (по умолчанию активный)", false),
                ("matchHost", "string", "Для action=inspect: проверить, какая секция пресета перехватит этот домен", false),
                ("newName", "string", "Для action=duplicate/rename: новое имя пресета", false))),
            ToolDef("inspect_dns", "Безопасный разбор скомпилированной DNS-конфигурации sing-box (dns.servers, dns.rules, профили dns-profile-*, наличие remote-tcp), авто-десинка прямого DoH (desync-doh.txt и winws2-args.txt), статуса WFP Leak Guard и замечания сторожа (без секретов).", EmptySchema()),
            ToolDef("create_support_report", "Собирает диагностический архив поддержки в reports\\netzapret-report-*.zip (логи, Doctor, сеть, hosts, правила — строго без ссылок подписок и ключей).", EmptySchema()),

            // Тестирование сети и A/B/A
            ToolDef("probe_site", "Сетевая проба сайта: TCP, TLS, HTTP/Data, QUIC, ECH, DNS-подмена, IP пробы, почерки поломок (Signatures), проверка плавающего обрыва (flaky) и проба мимо десинка (check_without_desync).", Schema(
                ("host", "string", "Домен или URL сайта", true),
                ("mode", "string", "Путь пробы: auto (по правилам), direct (мимо всего), desync (через десинк), tunnel (через VPN health-in), flaky (3 повтора на нестабильность + проверка мимо десинка), check_without_desync (проверить, не ломает ли десинк рабочий сайт)", false),
                ("pinnedIp", "string", "Необязательный фиксированный IPv4/IPv6 для пробы строго к этому узлу", false))),
            ToolDef("probe_batch", "Пакетная проверка до 20 сайтов с поиском общих почерков поломок.", SchemaArray("hosts", "Список доменов для проверки (1..20)", true, ("mode", "string", "auto, direct, desync или tunnel", false))),
            ToolDef("probe_page_resources", "Загружает HTML 1-го уровня страницы, отсеивает трекеры и проверяет сторонние домены (скрипты, стили, встройки, картинки/медиа) через PageResources — находит сломанный CDN, когда главная страница отвечает 200.", Schema(
                ("host", "string", "Домен или URL страницы", true),
                ("limit", "integer", "Сколько сторонних доменов проверить (1..20, по умолчанию 12)", false))),
            ToolDef("run_blockcheck", "Полный блокчек по каталогу сервисов NetZapret (как раздел «Проверка блокировок» в окне): сводка по сервисам, список проблемных сайтов, общие почерки Signatures и сравнение с прошлым отчётом.", BuildBlockCheckSchema()),
            ToolDef("capture_watch", "Запускает живое ETW-наблюдение за сетевыми соединениями на N секунд (3..60 с), собирает домены и IP программ (опционально с автопополнением маршрутов программ) и возвращает сводку. При отдельном запуске (когда фоновое «Наблюдение» не идёт) также делает разовый снимок уже открытых TCP-соединений ОС, чтобы видеть долгоживущие потоки вроде YouTube SABR.", Schema(
                ("durationSeconds", "integer", "Длительность захвата в секундах (3..60, по умолчанию 10)", false),
                ("processFilter", "string", "Необязательный фильтр по имени программы", false),
                ("hostFilter", "string", "Необязательный фильтр по домену или IP", false),
                ("enableProgramLearning", "boolean", "Пополнять ли маршруты программ с autoFill=true (по умолчанию true)", false))),
            ToolDef("check_and_refresh_pins", "Проверка здоровья пинов в hosts (action=check), автозамена мёртвых пинов посредников (action=refresh) или подбор живых пинов для доменов через PinPicker (action=pick).", BuildPinCheckSchema()),
            ToolDef("check_dns", "Проверка системного DNS на подмену и (опционально) замер провайдеров DoH/DoT/UDP, DNS роутера, точечная проверка разрешения доменов (testHosts), замер активных апстримов (testActiveUpstreams) и проба защиты от утечки UDP:53 (testLeakGuard).", BuildCheckDnsSchema()),
            ToolDef("check_youtube", "Замер зарубежных узлов видео YouTube (TCP и QUIC) и расчёт/применение автонастройки YouTube.", Schema(
                ("computeAutoTune", "boolean", "Посчитать рекомендации YoutubeTuner (по умолчанию true)", false),
                ("applyAutoTune", "boolean", "Сразу сохранить рекомендованную настройку YouTube в settings (требует права управления)", false))),
            ToolDef("check_discord", "Живая проба всех частей Discord (обновления, сайт, шлюз, картинки 36 КБ, QUIC, голос 443/2083 и 74-байтный UDP IP Discovery) и (опционально) подбор/применение автонастройки DiscordTuner.", Schema(
                ("computeAutoTune", "boolean", "Посчитать рекомендации и перебрать рецепты через DiscordTuner (по умолчанию true)", false),
                ("applyAutoTune", "boolean", "Сразу сохранить рекомендованную настройку Discord и пины (требует права управления)", false),
                ("symptoms", "array", "Необязательные симптомы: updates, chat, media, voice, voice_unstable или all", false))),
            ToolDef("check_server", "Одиночная проверка одного сервера VPN через health-in (возвращает задержку, страну и выходной IP; защита от залпов).", Schema(
                ("serverTag", "string", "Точный тег сервера из list_servers_and_dns", true))),
            ToolDef("pick_tunnel_server_desync", "Подбирает рабочий TCP-рецепт десинка winws2 для заблокированного сервера VPN (TunnelServerDesyncPicker) реальным пробником sing-box и (опционально) включает опцию «Десинк для серверов VPN».", Schema(
                ("serverTag", "string", "Необязательный точный тег TCP-сервера VPN из list_servers_and_dns (по умолчанию закреплённый или первый проблемный)", false),
                ("apply", "boolean", "Сразу включить TunnelServerDesync с найденным рецептом (требует права управления)", false))),
            ToolDef("speed_test", "Замер скорости интернета (Cloudflare, 4 потока): пинг, джиттер, скачивание, отдача.", Schema(
                ("throughTunnel", "boolean", "Мерить через туннель VPN (расходует трафик подписки!)", false),
                ("seconds", "integer", "Длительность фаз скачивания/отдачи (3..10 с, по умолчанию 5)", false))),
            ToolDef("fix_site", "Штатный автоподбор маршрута сайта (SiteFixer): пробует прямой путь, рецепты десинка, VPN и пины. Поддерживает привязку к списку сервиса (serviceOrList) и проверку Telegram (telegram=true).", Schema(
                ("host", "string", "Домен или URL (можно не указывать при telegram=true или заданном serviceOrList)", false),
                ("serviceOrList", "string", "Необязательное имя сервиса или путь к списку для подбора маршрута части сервиса (с учётом решений пинов)", false),
                ("telegram", "boolean", "Проверить маршрут для приложения Telegram (TG Proxy / прямые DC / мосты Cloudflare)", false),
                ("apply", "boolean", "Сразу записать найденный маршрут (true — требует права управления; false — только подбор)", false))),
            ToolDef("check_updates", "Проверяет наличие новой версии NetZapret на GitHub и онлайн-каталог официальных/одобренных модов (action=check), либо скачивает и устанавливает мод из каталога с проверкой SHA-256 (action=install_mod).", Schema(
                ("action", "string", "check (по умолчанию) или install_mod", false),
                ("modId", "string", "Для action=install_mod: идентификатор мода из каталога", false))),
            ToolDef("aba_test", "Атомарный A/B/A-тест: замер A1 (с фиксацией IP) → применение гипотезы B и перезапуск → замер B → гарантированный откат к A → контрольный замер A2. Поддерживает любые настройки (пресет, Game Filter, CaptureWidth, FakeSwap, режим, сервер, DNS), временные правила и YouTube.", BuildAbaSchema()),

            // Управление правилами, программами, настройками и движками
            ToolDef("set_user_rule", "Добавляет или изменяет пользовательское правило в rules.user.yaml (домен, программа/процесс, IP/CIDR, hostlist, ipset), включая особые маршруты (service-pin, relay-pin, tg-proxy).", Schema(
                ("match", "string", "Тип: domain, process, ip, hostlist, ipset", true),
                ("value", "string", "Значение: домен (example.com или *.example.com), имя exe, IP/CIDR или путь к списку", true),
                ("mode", "string", "Режим: proxy (vpn), desync, direct, off", true),
                ("recipe", "string", "Идентификатор TCP-рецепта десинка из каталога (для desync; кроме match=ip)", false),
                ("udpRecipe", "string", "UDP-/игровой рецепт для match=process и match=ipset при mode=desync (game-filter, game-udp-fake, game-udp-stun, udp-udplen, udp-quic, pass и др. из list_presets_and_recipes)", false),
                ("server", "string", "Тег сервера или пул pool:<id> (только для proxy)", false),
                ("dns", "string", "Точечный DNS для маршрута: direct, tunnel, router, direct:<ip>, tunnel:<ip> (например direct:77.88.8.8), ИД профиля, или пустая строка / 'default' / 'none' для сброса", false),
                ("before", "string", "Значение более широкого правила того же типа, перед которым встать", false),
                ("position", "string", "Позиция нового правила: top (в начало, по умолчанию) или bottom (в конец); не действует при заданном before и обновлении существующего правила", false),
                ("special", "string", "Особый маршрут: service-pin, relay-pin или tg-proxy", false),
                ("pin", "string", "Подпись источника пина или решения для особого маршрута", false))),
            ToolDef("remove_user_rule", "Удаляет пользовательское правило по индексу из list_user_rules или по паре match + value.", Schema(
                ("index", "integer", "Индекс правила в rules.user.yaml", false),
                ("match", "string", "Тип правила (если не указан index)", false),
                ("value", "string", "Значение правила (если не указан index)", false))),
            ToolDef("move_user_rule", "Меняет порядок пользовательского правила в rules.user.yaml.", Schema(
                ("fromIndex", "integer", "Текущий индекс", true),
                ("toIndex", "integer", "Новый индекс", true))),
            ToolDef("fix_route_order", "Автоматически перестраивает порядок пользовательских правил (топологическая сортировка), поднимая более специфичные правила выше общих и сохраняя относительный порядок неконфликтующих правил. Защищён от взаимных циклов между списками.", EmptySchema()),
            ToolDef("toggle_user_rule", "Временно включает или выключает пользовательское правило (enabled: true/false).", Schema(
                ("index", "integer", "Индекс правила", true),
                ("enabled", "boolean", "Целевое состояние (если не задано — инвертирует)", false))),
            ToolDef("set_service_route", "Меняет маршрут части сервиса из каталога (Discord, YouTube, Telegram, игры и др.), назначает особый маршрут (service-pin/relay-pin/tg-proxy), точечный DNS (dns) или сбрасывает к заводскому ('default').", Schema(
                ("serviceOrList", "string", "Название сервиса (например 'Discord') или латинский путь к списку ('config/lists/discord-media.txt', 'config/lists/googlevideo.txt' — надёжнее, если клиент портит кириллицу)", true),
                ("partName", "string", "Название части сервиса (например 'Голос'), если указано имя сервиса", false),
                ("mode", "string", "proxy, desync, direct, off или default (сброс; при заданном special можно опустить)", false),
                ("recipe", "string", "TCP-рецепт десинка (для desync)", false),
                ("udpRecipe", "string", "UDP-/игровой рецепт десинка для адресной части сервиса (ipset, при mode=desync)", false),
                ("server", "string", "Пул pool:<id> или тег сервера (для proxy)", false),
                ("dns", "string", "Точечный DNS для части сервиса: direct, tunnel, router, direct:<ip>, tunnel:<ip>, ИД профиля, или пустая строка / 'default' для сброса", false),
                ("special", "string", "Особый маршрут: service-pin, relay-pin или tg-proxy", false),
                ("pin", "string", "Подпись источника пина или решения для особого маршрута", false))),
            ToolDef("add_program_route", "Создаёт единое правило по программе (MatchKind.Process: winws2 --applist + sing-box process_path_regex; при proxy в Гибриде — списки и автопополнение ETW). При разных domainsMode/addressesMode сохраняет смешанную папку.", BuildProgramRouteSchema(isAdd: true)),
            ToolDef("update_program_route", "Обновляет правило программы: режим, TCP-рецепт, автопополнение ETW и списки доменов/IP (для смены udpRecipe используй set_user_rule с match='process').", BuildProgramRouteSchema(isAdd: false)),
            ToolDef("remove_program_route", "Удаляет маршрут программы вместе с её списками.", Schema(
                ("program", "string", "Имя файла программы (например, game.exe)", true))),
            ToolDef("save_own_list", "Создаёт или обновляет собственный список доменов/адресов в config/lists/own/ и опционально назначает ему маршрут.", BuildOwnListSchema()),
            ToolDef("remove_own_list", "Удаляет собственный список и его правило.", Schema(
                ("name", "string", "Название списка", true))),
            ToolDef("update_settings", "Изменяет глобальные настройки NetZapret: режим работы, выключатели движков, пресет winws2, Game Filter, ширину перехвата (CaptureWidth), подмены фейков (FakeSwap), автонастройку YouTube, глобальный DNS/DnsCrypt/роутер/DnsLeakGuard/AdapterDns, сервер VPN/WARP/KillSwitch/TlsFragment/RealityMlkem/FakeIpMemory/SelectiveRouting, локальный прокси, TG Proxy и автопополнение игр/голоса. ВАЖНО по DNS: при проблеме отдельного сайта/сервиса/программы предпочитай точечный dns: в правилах маршрутов, а глобальный DNS трогай только по прямому запросу пользователя или при поломке самого глобального DoH; не выключай ignoreRouteDns без согласия пользователя.", BuildSettingsPatchSchema()),
            ToolDef("set_adapter_dns", "Меняет режим DNS сетевых адаптеров Windows (Keep, Automatic, Resolver) и сразу применяет его через штатный AdapterDns.ApplyAsync (как на вкладке DNS).", Schema(
                ("mode", "string", "Keep (не трогать), Automatic (автоматически / DHCP) или Resolver (вписать выбранный на вкладке DNS резолвер)", true))),
            ToolDef("manage_hosts_pins", "Ставит и снимает пины в блоке NetZapret файла hosts, включает/выключает готовые решения пинов и правит строки hosts (с автобекапом и FlushDns).", BuildHostsManageSchema()),
            ToolDef("control_tg_proxy", "Автонастройка (tune) и управление запуском/остановкой прокси Telegram Desktop (sync, start, restart, stop).", Schema(
                ("action", "string", "tune (подобрать живые домены Cloudflare и прямой путь DC2/DC4), sync, start, restart или stop", true),
                ("save", "boolean", "Для action=tune: сохранить ли результат в runtime\\tg-proxy-tune.json (по умолчанию true)", false))),
            ToolDef("set_mod_enabled", "Включает или выключает установленный мод NetZapret (для неподтверждённых сторонних .dll не обходит окно доверия).", Schema(
                ("modId", "string", "Идентификатор мода из list_mods", true),
                ("enabled", "boolean", "true — включить, false — выключить", true),
                ("allowSelfDisable", "boolean", "Разрешить отключение самого мода mcp (по умолчанию false)", false))),
            ToolDef("control_watch", "Включает, останавливает или проверяет статус фоновой ETW-сессии «Наблюдения» (пишет в watch.log и обучает маршруты программ).", Schema(
                ("action", "string", "status, start или stop", true),
                ("enableProgramLearning", "boolean", "Для action=start: включить ли автопополнение маршрутов программ (по умолчанию true)", false))),
            ToolDef("manage_server_pool", "Создаёт, обновляет или удаляет пул серверов Selective Routing, либо исключает сервер из автоподбора.", BuildPoolSchema()),
            ToolDef("control_engines", "Запускает, останавливает или перезапускает движки NetZapret через общую очередь EngineControl.", Schema(
                ("action", "string", "start, stop или restart", true),
                ("reason", "string", "Краткая причина для журнала", false))),
            ToolDef("manage_snapshots", "Управление снимками конфигурации и защитой автоотката: создать снимок, получить список, откатиться, подтвердить изменения или проверить активный таймер.", Schema(
                ("action", "string", "create, list, rollback, confirm, status", true),
                ("label", "string", "Подпись снимка (для action=create)", false),
                ("snapshotId", "string", "ID снимка (для action=rollback; если не задан — последний)", false),
                ("restartEngines", "boolean", "Перезапустить ли движки после отката (по умолчанию true)", false))),
            ToolDef("manage_custom_dns", "Управление пользовательскими DNS-резолверами, DoH-посредниками (config/dns.user.json: list, save, remove) и именованными профилями DNS (AppSettings.DnsProfiles: list_profiles, save_profile, remove_profile).", Schema(
                ("action", "string", "list (по умолчанию), save, remove, list_profiles, save_profile или remove_profile", true),
                ("profileId", "string", "Для save_profile/remove_profile: ИД профиля DNS (a-z0-9-_, до 32 символов)", false),
                ("name", "string", "Для save/save_profile: отображаемое имя резолвера, посредника или профиля", false),
                ("address", "string", "IPv4/IPv6 адрес (для save/save_profile; для посредника с dohName можно опустить; для remove — обязателен)", false),
                ("secondary", "string", "Для action=save: второй IP-адрес", false),
                ("dohName", "string", "Для save/save_profile: домен/TLS SNI или полная ссылка DoH", false),
                ("dohPath", "string", "Для save/save_profile: путь DoH (по умолчанию /dns-query)", false),
                ("type", "string", "Для save_profile: протокол (https, tls, udp, tcp; по умолчанию https)", false),
                ("port", "integer", "Для save_profile: нестандартный порт (1..65535)", false),
                ("viaTunnel", "boolean", "Для save_profile: отправлять запросы профиля через VPN-туннель", false),
                ("intermediary", "boolean", "Для action=save: зарегистрировать также как DoH-посредник для «Пина посредника»", false))),
            ToolDef("restore_hosts_backup", "Показывает список резервных копий hosts.netzapret-*.bak (action=list) или восстанавливает системный hosts из выбранного бекапа с предварительной копией и сбросом DNS (action=restore).", Schema(
                ("action", "string", "list (по умолчанию) или restore", true),
                ("fileName", "string", "Для action=restore: точное имя файла бекапа hosts.netzapret-*.bak", false))),
            ToolDef("select_live_server", "Мгновенно переключает активный сервер VPN в группе Clash API (proxy, auto или pool:<id>) без перезапуска движков.", Schema(
                ("group", "string", "Имя группы Clash API (например proxy, auto или pool:<id>; по умолчанию proxy)", false),
                ("serverTag", "string", "Точный тег сервера из get_live_tunnel / list_servers_and_dns", true))),
            ToolDef("manage_route_bundles", "Экспорт и импорт пакетов маршрутов NetZapret (RouteBundle YAML без секретов и ключей): export, import_preview, import_apply.", Schema(
                ("action", "string", "export, import_preview или import_apply", true),
                ("serviceOrFolder", "string", "Для action=export: имя сервиса каталога, программы (*.exe), папки маршрутов, своего списка или правила", false),
                ("fileName", "string", "Для action=export: имя выходного .yaml файла в папке reports\\", false),
                ("filePath", "string", "Для import_preview/import_apply: путь к файлу пакета маршрутов (.yaml)", false))),
            ToolDef("invoke_mod_action", "Вызывает зарегистрированное действие автоматизации другого активного мода из list_mod_actions (например, adblock:check_domain, adblock:allow_domain).", BuildInvokeModActionSchema()),
            ToolDef("send_support_report", "Собирает диагностический архив (или использует указанный из reports\\netzapret-report-*.zip) и отправляет его разработчику NetZapret вместе с составленным агентом описанием проблемы (строго без секретов и ключей; при необходимости автоматически повторяет отправку через туннель).", Schema(
                ("description", "string", "Техническое описание проблемы, составленное агентом (до 2000 символов, без ссылок подписок и ключей): симптомы, режим/пресет, коды NZ-*, результаты проверок и что уже пробовали", true),
                ("contact", "string", "Необязательный контакт для ответа (Telegram/GitHub/email, до 120 символов) — передавать только если пользователь сам попросил", false),
                ("archivePath", "string", "Необязательный путь или имя уже собранного архива строго из reports\\netzapret-report-*.zip; если не указан — собирает свежий архив автоматически", false))),
            ToolDef("manage_tunnel_settings", "Чтение и полное изменение «Настроек туннеля» (аналог окна «Настройки туннеля»): обход туннеля по программам (*.exe), WARP, локальный прокси, TLS-фрагментация, Reality ML-KEM, FakeIP, Kill Switch, отказ туннеля, проверка трафика/узлов, интервалы сторожа и проверок, адрес и таймаут пинга, память серверов и очистка истории проверок.", BuildTunnelSettingsToolSchema()),
        };

        return new JsonObject { ["tools"] = tools };
    }

    // -------------------------------------------------------------------------
    // Исполнение инструментов
    // -------------------------------------------------------------------------

    private async Task<JsonObject> HandleToolCallAsync(JsonObject? p, CancellationToken cancellationToken)
    {
        var name = Str(p, "name")?.Trim();
        var args = p?["arguments"] as JsonObject ?? new JsonObject();

        if (string.IsNullOrWhiteSpace(name))
            return ToolError("Не указано имя инструмента.");

        var scope = ResolveToolScope(name, args);
        var settings = _getSettings();

        if (!IsScopeAllowed(scope, settings, out var denyMessage))
        {
            _onCall?.Invoke(new McpCallRecord(DateTime.Now, "tools/call", name, false, 0, "запрещено правами"));
            _traces?.RecordToolCall(name, scope, args, null, ok: false, durationMs: 0, error: denyMessage);
            return ToolError(denyMessage);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            object payload = name switch
            {
                // Чтение и диагностика
                "get_status" => _api.GetStatus(),
                "get_settings" => _api.GetSettings(),
                "run_doctor" => _api.RunDoctor(),
                "where" => _api.ExplainRoute(Str(args, "target") ?? Str(args, "host") ?? string.Empty),
                "list_services" => _api.ListServices(Str(args, "filter")),
                "list_user_rules" => _api.ListUserRules(),
                "check_route_conflicts" => InvokeCheckRouteConflicts(),
                "list_program_routes" => _api.ListProgramRoutes(),
                "list_own_lists" => _api.ListOwnLists(),
                "list_presets_and_recipes" => new
                {
                    presets = _api.ListPresets(),
                    recipes = _api.ListRecipes(),
                    udpRecipes = TryListUdpRecipes(),
                    fakes = Bool(args, "includeFakes") != false ? _api.ListFakes(Str(args, "presetName")) : null,
                },
                "list_servers_and_dns" => HandleListServersAndDns(),
                "get_logs" => _api.ReadLogs(
                    Str(args, "source") ?? "supervisor",
                    Int(args, "maxLines") ?? 120,
                    Str(args, "filter")),
                "get_watch" => _api.ReadWatch(
                    Int(args, "maxEntries") ?? 100,
                    Str(args, "processFilter"),
                    Str(args, "hostFilter"),
                    Str(args, "modeFilter")),
                "get_network_snapshot" => new { snapshot = _api.GetNetworkSnapshot() },
                "get_adapter_dns" => _api.GetAdapterDns(),
                "get_hosts_and_pins" => _api.GetHostsAndPins(),
                "get_tg_proxy_status" => _api.GetTgProxyStatus(),
                "list_mods" => _api.ListMods(),
                "list_mod_actions" => InvokeListModActions(),
                "get_live_tunnel" => await InvokeGetLiveTunnelAsync(cancellationToken).ConfigureAwait(false),
                "inspect_preset" => await HandleInspectPresetAsync(args, cancellationToken).ConfigureAwait(false),
                "inspect_dns" => InvokeInspectDnsConfig(),
                "create_support_report" => await InvokeCreateSupportReportAsync(cancellationToken).ConfigureAwait(false),

                // Тестирование сети и A/B/A
                "probe_site" => await _api.ProbeSiteAsync(
                    Str(args, "host") ?? string.Empty,
                    Str(args, "mode") ?? "auto",
                    Str(args, "pinnedIp"),
                    cancellationToken).ConfigureAwait(false),
                "probe_batch" => await _api.ProbeBatchAsync(
                    StrList(args, "hosts"),
                    Str(args, "mode") ?? "auto",
                    cancellationToken).ConfigureAwait(false),
                "probe_page_resources" => await InvokeProbePageResourcesAsync(
                    Str(args, "host") ?? string.Empty,
                    Int(args, "limit") ?? 12,
                    cancellationToken).ConfigureAwait(false),
                "run_blockcheck" => await _api.RunBlockCheckAsync(
                    args.ContainsKey("services") ? StrList(args, "services") : null,
                    Str(args, "mode") ?? "auto",
                    Int(args, "maxHosts") ?? 60,
                    Bool(args, "includeAllResults") == true,
                    cancellationToken).ConfigureAwait(false),
                "capture_watch" => await _api.CaptureWatchAsync(
                    Int(args, "durationSeconds") ?? 10,
                    Str(args, "processFilter"),
                    Str(args, "hostFilter"),
                    Bool(args, "enableProgramLearning") != false,
                    cancellationToken).ConfigureAwait(false),
                "check_and_refresh_pins" => await HandleCheckAndRefreshPinsAsync(args, cancellationToken).ConfigureAwait(false),
                "check_dns" => await HandleCheckDnsAsync(args, cancellationToken).ConfigureAwait(false),
                "check_youtube" => await _api.CheckYoutubeAsync(
                    Bool(args, "computeAutoTune") != false,
                    Bool(args, "applyAutoTune") == true,
                    cancellationToken).ConfigureAwait(false),
                "check_discord" => await HandleCheckDiscordAsync(args, settings, cancellationToken).ConfigureAwait(false),
                "check_server" => await _api.CheckServerAsync(
                    Str(args, "serverTag") ?? string.Empty,
                    cancellationToken).ConfigureAwait(false),
                "pick_tunnel_server_desync" => await HandlePickTunnelServerDesyncAsync(args, settings, cancellationToken).ConfigureAwait(false),
                "speed_test" => await _api.RunSpeedTestAsync(
                    Bool(args, "throughTunnel") == true,
                    Int(args, "seconds") ?? 5,
                    cancellationToken).ConfigureAwait(false),
                "fix_site" => await HandleFixSiteAsync(args, cancellationToken).ConfigureAwait(false),
                "check_updates" => await HandleCheckUpdatesAsync(args, cancellationToken).ConfigureAwait(false),
                "aba_test" => await _api.RunAbaTestAsync(ParseAbaRequest(args), cancellationToken).ConfigureAwait(false),

                // Управление
                "set_user_rule" => WrapWithSnapshot("set_user_rule", settings, armRollback: false, () => _api.SetUserRule(ParseRuleRequest(args))),
                "remove_user_rule" => WrapWithSnapshot("remove_user_rule", settings, armRollback: false, () => _api.RemoveUserRule(Str(args, "match"), Str(args, "value"), Int(args, "index"))),
                "move_user_rule" => WrapWithSnapshot("move_user_rule", settings, armRollback: false, () => _api.MoveUserRule(Int(args, "fromIndex") ?? -1, Int(args, "toIndex") ?? -1)),
                "fix_route_order" => InvokeFixRouteOrder(),
                "toggle_user_rule" => WrapWithSnapshot("toggle_user_rule", settings, armRollback: false, () => _api.ToggleUserRule(Int(args, "index") ?? -1, Bool(args, "enabled"))),
                "set_service_route" => HandleSetServiceRoute(args, settings),
                "add_program_route" => HandleAddProgramRoute(args, settings),
                "update_program_route" => HandleUpdateProgramRoute(args, settings),
                "remove_program_route" => WrapWithSnapshot("remove_program_route", settings, armRollback: false, () => _api.RemoveProgramRoute(Str(args, "program") ?? string.Empty)),
                "save_own_list" => HandleSaveOwnList(args, settings),
                "remove_own_list" => WrapWithSnapshot("remove_own_list", settings, armRollback: false, () => _api.RemoveOwnList(Str(args, "name") ?? string.Empty)),
                "update_settings" => WrapWithSnapshot("update_settings", settings, armRollback: IsRiskySettingsPatch(args), () => _api.UpdateSettings(ParseSettingsPatch(args))),
                "set_adapter_dns" => await HandleSetAdapterDnsAsync(args, settings, cancellationToken).ConfigureAwait(false),
                "manage_hosts_pins" => await HandleManageHostsPinsAsync(args, cancellationToken).ConfigureAwait(false),
                "control_tg_proxy" => await HandleControlTgProxyAsync(args, cancellationToken).ConfigureAwait(false),
                "set_mod_enabled" => _api.SetModEnabled(
                    Str(args, "modId") ?? string.Empty,
                    Bool(args, "enabled") == true,
                    Bool(args, "allowSelfDisable") == true),
                "control_watch" => await HandleControlWatchAsync(args, cancellationToken).ConfigureAwait(false),
                "manage_server_pool" => HandleManagePool(args, settings),
                "control_engines" => await HandleControlEnginesAsync(args, settings, cancellationToken).ConfigureAwait(false),
                "manage_snapshots" => await HandleManageSnapshotsAsync(args, cancellationToken).ConfigureAwait(false),
                "manage_custom_dns" => await HandleManageCustomDnsAsync(args, cancellationToken).ConfigureAwait(false),
                "restore_hosts_backup" => await HandleRestoreHostsBackupAsync(args, cancellationToken).ConfigureAwait(false),
                "select_live_server" => await InvokeSelectLiveServerAsync(
                    Str(args, "group") ?? "proxy",
                    Str(args, "serverTag") ?? string.Empty,
                    cancellationToken).ConfigureAwait(false),
                "manage_route_bundles" => HandleManageRouteBundles(args, settings),
                "invoke_mod_action" => await InvokeModActionAsync(args, cancellationToken).ConfigureAwait(false),
                "send_support_report" => await InvokeSendSupportReportAsync(args, cancellationToken).ConfigureAwait(false),
                "manage_tunnel_settings" => HandleManageTunnelSettings(args, settings),

                _ => throw new InvalidOperationException($"Неизвестный инструмент «{name}»."),
            };

            sw.Stop();
            var (toolOk, summaryText) = EvaluatePayloadOutcome(payload);
            var jsonText = JsonSerializer.Serialize(payload, JsonOut);
            _onCall?.Invoke(new McpCallRecord(DateTime.Now, "tools/call", name, toolOk, sw.ElapsedMilliseconds, summaryText));
            _traces?.RecordToolCall(name, scope, args, jsonText, toolOk, sw.ElapsedMilliseconds, toolOk ? null : summaryText);

            if (toolOk && string.Equals(name, "manage_snapshots", StringComparison.Ordinal))
            {
                var snapAction = (Str(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
                if (snapAction is "confirm" or "rollback")
                    _traces?.RecordOutcome(snapAction, "mcp", summaryText);
            }

            return new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = jsonText,
                    },
                },
                ["isError"] = !toolOk,
            };
        }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException or NotSupportedException)
        {
            sw.Stop();
            const string upgradeMsg = "Этот инструмент или параметр требует более новой версии NetZapret. Обновите NetZapret (все базовые инструменты продолжают работать).";
            _onCall?.Invoke(new McpCallRecord(DateTime.Now, "tools/call", name, false, sw.ElapsedMilliseconds, "требуется обновление NetZapret"));
            _traces?.RecordToolCall(name, scope, args, null, ok: false, durationMs: sw.ElapsedMilliseconds, error: upgradeMsg);
            return ToolError(upgradeMsg);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = ScrubSecretText(ex.GetBaseException().Message);
            _onCall?.Invoke(new McpCallRecord(DateTime.Now, "tools/call", name, false, sw.ElapsedMilliseconds, msg));
            _traces?.RecordToolCall(name, scope, args, null, ok: false, durationMs: sw.ElapsedMilliseconds, error: msg);
            return ToolError(msg);
        }
    }

    private static (bool Ok, string Summary) EvaluatePayloadOutcome(object payload)
    {
        if (payload is ModActionResult r)
            return (r.Ok, r.Ok ? "ок" : ScrubSecretText(r.Message));
        if (payload is ModAutomationActionResult a)
            return (a.Ok, a.Ok ? "ок" : ScrubSecretText(a.Message));

        try
        {
            if (TryEvaluateExtendedOutcome(payload, out var ext))
                return ext;
        }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException)
        {
        }

        return (true, "ок");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryEvaluateExtendedOutcome(object payload, out (bool Ok, string Summary) outcome)
    {
        if (payload is ModFixRouteOrderResult fix)
        {
            outcome = (fix.Ok, fix.Ok ? "ок" : ScrubSecretText(fix.Message));
            return true;
        }

        outcome = default;
        return false;
    }

    internal static string ScrubSecretText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var cleaned = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?:vless|vmess|trojan|shadowsocks|ss|ssr|hysteria|hysteria2|hy2|tuic|juicity|wireguard|wg|vpn|anytls|socks5h?|socks4a?)://\S+",
            "[ключ скрыт]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(150));

        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned,
            @"tg://proxy\?\S+",
            "[ключ скрыт]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(150));

        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned,
            @"(https?://)([^/\s:@]+:[^/\s@]+)@",
            "$1[скрыто]@",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(150));

        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned,
            @"(Bearer|Basic)\s+[A-Za-z0-9._\-+/=]+",
            "$1 [скрыто]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(150));

        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned,
            @"(\b(?:secret|secret_key|passphrase)=)[^\s&;""'<>]+",
            "$1[скрыто]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(150));

        return cleaned;
    }

    private object WrapWithSnapshot(string actionName, McpSettings settings, bool armRollback, Func<ModActionResult> execute)
    {
        var snap = _api.CreateSnapshot($"MCP: {actionName}");
        var result = execute();

        ModPendingConfirmInfo? pending = null;
        if (result.Ok && armRollback && settings.AutoRollbackGuard)
            pending = _api.ArmAutoRollback(snap.Id, $"MCP: {actionName}", settings.AutoRollbackSeconds);

        return new
        {
            result.Ok,
            result.Message,
            result.NeedsRestart,
            snapshotId = snap.Id,
            pendingAutoRollback = pending,
            hint = pending is not null
                ? $"Взведён автооткат через {pending.SecondsRemaining} с. После перезапуска движков и проверки связи вызовите manage_snapshots(action=\"confirm\")."
                : null,
        };
    }

    private async Task<object> HandleSetAdapterDnsAsync(JsonObject args, McpSettings settings, CancellationToken cancellationToken)
    {
        var mode = Str(args, "mode") ?? string.Empty;
        var snap = _api.CreateSnapshot($"MCP: set_adapter_dns({mode})");
        var res = await _api.SetAdapterDnsAsync(mode, cancellationToken).ConfigureAwait(false);

        ModPendingConfirmInfo? pending = null;
        if (res.Ok && settings.AutoRollbackGuard && !string.Equals(res.Mode, "Keep", StringComparison.OrdinalIgnoreCase))
            pending = _api.ArmAutoRollback(snap.Id, $"MCP: set_adapter_dns({res.Mode})", settings.AutoRollbackSeconds);

        return new
        {
            res.Ok,
            res.Mode,
            res.Changed,
            res.Failed,
            res.Refused,
            res.Message,
            snapshotId = snap.Id,
            pendingAutoRollback = pending,
            hint = pending is not null
                ? $"Взведён автооткат через {pending.SecondsRemaining} с. После проверки связи вызовите manage_snapshots(action=\"confirm\")."
                : null,
        };
    }

    private async Task<object> HandleCheckAndRefreshPinsAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? "check").Trim().ToLowerInvariant();
        return action switch
        {
            "check" => await _api.CheckPinsAsync(cancellationToken).ConfigureAwait(false),
            "refresh" => await _api.RefreshPinsAsync(cancellationToken).ConfigureAwait(false),
            "pick" => await _api.PickPinsAsync(
                StrList(args, "hosts"),
                Bool(args, "apply") == true,
                cancellationToken).ConfigureAwait(false),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: check, refresh, pick."),
        };
    }

    private async Task<object> HandleManageHostsPinsAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        return action switch
        {
            "pin" => await _api.PinHostsAsync(
                ParseHostIpMap(args["entries"] as JsonObject),
                Bool(args, "withDesync") == true,
                Str(args, "viaIntermediaryKey"),
                Str(args, "note"),
                cancellationToken).ConfigureAwait(false),
            "unpin" => await _api.UnpinHostsAsync(StrList(args, "names"), cancellationToken).ConfigureAwait(false),
            "enable_solution" => await _api.SetPinSolutionAsync(Str(args, "solutionId") ?? string.Empty, true, cancellationToken).ConfigureAwait(false),
            "disable_solution" => await _api.SetPinSolutionAsync(Str(args, "solutionId") ?? string.Empty, false, cancellationToken).ConfigureAwait(false),
            "enable_lines" => await _api.EditHostsLinesAsync("enable", IntList(args, "lineNumbers"), cancellationToken).ConfigureAwait(false),
            "disable_lines" => await _api.EditHostsLinesAsync("disable", IntList(args, "lineNumbers"), cancellationToken).ConfigureAwait(false),
            "remove_lines" => await _api.EditHostsLinesAsync("remove", IntList(args, "lineNumbers"), cancellationToken).ConfigureAwait(false),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: pin, unpin, enable_solution, disable_solution, enable_lines, disable_lines, remove_lines."),
        };
    }

    private async Task<object> HandleControlTgProxyAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? "sync").Trim().ToLowerInvariant();
        if (action == "tune")
            return await _api.TuneTgProxyAsync(Bool(args, "save") != false, cancellationToken).ConfigureAwait(false);

        return _api.ControlTgProxy(action);
    }

    private async Task<object> HandleControlWatchAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? "status").Trim().ToLowerInvariant();
        return action switch
        {
            "status" => _api.GetWatchStatus(),
            "start" => _api.StartWatch(Bool(args, "enableProgramLearning") != false),
            "stop" => await _api.StopWatchAsync(cancellationToken).ConfigureAwait(false),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: status, start, stop."),
        };
    }

    private object HandleManagePool(JsonObject args, McpSettings settings)
    {
        var action = (Str(args, "action") ?? "save").Trim().ToLowerInvariant();
        return action switch
        {
            "save" or "create" or "update" => WrapWithSnapshot("manage_server_pool:save", settings, armRollback: false, () => _api.SaveServerPool(
                Str(args, "poolId"),
                Str(args, "name") ?? string.Empty,
                args.ContainsKey("servers") ? StrList(args, "servers") : null,
                Str(args, "preferredServer"),
                Bool(args, "clearPreferred") == true)),
            "remove" or "delete" => WrapWithSnapshot("manage_server_pool:remove", settings, armRollback: false, () => _api.RemoveServerPool(Str(args, "poolId") ?? string.Empty)),
            "exclude_server" => WrapWithSnapshot("manage_server_pool:exclude", settings, armRollback: false, () => _api.SetServerAutoPickExcluded(Str(args, "serverTag") ?? string.Empty, true)),
            "include_server" => WrapWithSnapshot("manage_server_pool:include", settings, armRollback: false, () => _api.SetServerAutoPickExcluded(Str(args, "serverTag") ?? string.Empty, false)),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: save, remove, exclude_server, include_server."),
        };
    }

    private async Task<object> HandleControlEnginesAsync(JsonObject args, McpSettings settings, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        var reason = Str(args, "reason") ?? "команда ИИ-агента";

        ModPendingConfirmInfo? pending = _api.GetPendingConfirmation();
        if (action == "restart" && settings.AutoRollbackGuard && pending is null)
        {
            var latest = _api.ListSnapshots().FirstOrDefault();
            if (latest is not null && (DateTime.UtcNow - latest.CreatedAtUtc) < TimeSpan.FromMinutes(10))
                pending = _api.ArmAutoRollback(latest.Id, "MCP: перезапуск движков", settings.AutoRollbackSeconds);
        }

        ModActionResult res = action switch
        {
            "start" => await _api.StartEnginesAsync(reason, cancellationToken).ConfigureAwait(false),
            "stop" => await _api.StopEnginesAsync(reason, cancellationToken).ConfigureAwait(false),
            "restart" => await _api.RestartEnginesAsync(reason, cancellationToken).ConfigureAwait(false),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: start, stop, restart."),
        };

        return new
        {
            res.Ok,
            res.Message,
            pendingAutoRollback = _api.GetPendingConfirmation(),
        };
    }

    private async Task<object> HandleManageSnapshotsAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? "list").Trim().ToLowerInvariant();
        return action switch
        {
            "create" => _api.CreateSnapshot(Str(args, "label") ?? "MCP снимок"),
            "list" => new { snapshots = _api.ListSnapshots(), pending = _api.GetPendingConfirmation() },
            "status" => new { pending = _api.GetPendingConfirmation() },
            "confirm" => _api.ConfirmPendingChange(),
            "rollback" => await _api.RollbackSnapshotAsync(
                Str(args, "snapshotId"),
                Bool(args, "restartEngines") != false,
                cancellationToken).ConfigureAwait(false),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: create, list, status, confirm, rollback."),
        };
    }

    // -------------------------------------------------------------------------
    // Изолированные обработчики инструментов NetZapret 1.7.2+ (NoInlining для
    // обратной совместимости с NetZapret 1.7.1, где этих методов нет в ModApi)
    // -------------------------------------------------------------------------

    private Task<ModSiteFixResult> HandleFixSiteAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var host = Str(args, "host") ?? string.Empty;
        var serviceOrList = Str(args, "serviceOrList");
        bool telegram = Bool(args, "telegram") == true;
        bool apply = Bool(args, "apply") == true;

        if (telegram || !string.IsNullOrWhiteSpace(serviceOrList))
            return InvokeFixSiteExtendedAsync(host, serviceOrList, telegram, apply, cancellationToken);

        return _api.FixSiteAsync(host, apply, cancellationToken);
    }

    private object HandleSetServiceRoute(JsonObject args, McpSettings settings)
    {
        var serviceOrList = Str(args, "serviceOrList") ?? string.Empty;
        var partName = Str(args, "partName");
        var special = Str(args, "special");
        var pin = Str(args, "pin");
        var recipe = Str(args, "recipe");

        if (!string.IsNullOrWhiteSpace(special))
        {
            return WrapWithSnapshot(
                "set_service_route:special",
                settings,
                armRollback: false,
                () => InvokeSetServicePartSpecialRoute(serviceOrList, partName, special, pin, recipe));
        }

        var mode = Str(args, "mode") ?? string.Empty;
        var server = Str(args, "server");
        var udpRecipe = Str(args, "udpRecipe") ?? Str(args, "udp_recipe");

        if (!string.IsNullOrWhiteSpace(udpRecipe))
        {
            var dnsOpt = args.ContainsKey("dns") ? (Str(args, "dns") ?? string.Empty) : null;
            return WrapWithSnapshot("set_service_route", settings, armRollback: false, () =>
                InvokeSetServicePartRouteExtended(serviceOrList, partName, mode, recipe, udpRecipe, server, dnsOpt));
        }

        if (args.ContainsKey("dns"))
        {
            var dns = Str(args, "dns") ?? string.Empty;
            return WrapWithSnapshot("set_service_route", settings, armRollback: false, () =>
                InvokeSetServicePartRouteWithDns(serviceOrList, partName, mode, recipe, server, dns));
        }

        return WrapWithSnapshot("set_service_route", settings, armRollback: false, () => _api.SetServicePartRoute(
            serviceOrList,
            partName,
            mode,
            recipe,
            server));
    }

    private object HandleAddProgramRoute(JsonObject args, McpSettings settings)
    {
        var program = Str(args, "program") ?? string.Empty;
        var autoFill = Bool(args, "autoFill") != false;
        var domainsMode = Str(args, "domainsMode");
        var addressesMode = Str(args, "addressesMode");
        var domainsRecipe = Str(args, "domainsRecipe");
        var server = Str(args, "server");
        var initialDomains = StrList(args, "initialDomains");
        var initialAddresses = StrList(args, "initialAddresses");
        var position = Str(args, "position");

        if (!string.IsNullOrWhiteSpace(position))
        {
            var domainsDns = args.ContainsKey("domainsDns") ? (Str(args, "domainsDns") ?? string.Empty) : null;
            return WrapWithSnapshot("add_program_route", settings, armRollback: false, () =>
                InvokeAddProgramRouteWithPosition(program, autoFill, domainsMode, addressesMode, domainsRecipe, server, initialDomains, initialAddresses, domainsDns, position));
        }

        if (args.ContainsKey("domainsDns"))
        {
            var domainsDns = Str(args, "domainsDns") ?? string.Empty;
            return WrapWithSnapshot("add_program_route", settings, armRollback: false, () =>
                InvokeAddProgramRouteWithDns(program, autoFill, domainsMode, addressesMode, domainsRecipe, server, initialDomains, initialAddresses, domainsDns));
        }

        return WrapWithSnapshot("add_program_route", settings, armRollback: false, () => _api.AddProgramRoute(
            program,
            autoFill,
            domainsMode,
            addressesMode,
            domainsRecipe,
            server,
            initialDomains,
            initialAddresses));
    }

    private object HandleUpdateProgramRoute(JsonObject args, McpSettings settings)
    {
        var program = Str(args, "program") ?? string.Empty;
        var autoFill = Bool(args, "autoFill");
        var domainsMode = Str(args, "domainsMode");
        var addressesMode = Str(args, "addressesMode");
        var domainsRecipe = Str(args, "domainsRecipe");
        var server = Str(args, "server");
        var addDomains = StrList(args, "addDomains");
        var removeDomains = StrList(args, "removeDomains");
        var addAddresses = StrList(args, "addAddresses");
        var removeAddresses = StrList(args, "removeAddresses");

        if (args.ContainsKey("domainsDns"))
        {
            var domainsDns = Str(args, "domainsDns") ?? string.Empty;
            return WrapWithSnapshot("update_program_route", settings, armRollback: false, () =>
                InvokeUpdateProgramRouteWithDns(program, autoFill, domainsMode, addressesMode, domainsRecipe, server, addDomains, removeDomains, addAddresses, removeAddresses, domainsDns));
        }

        return WrapWithSnapshot("update_program_route", settings, armRollback: false, () => _api.UpdateProgramRoute(
            program,
            autoFill,
            domainsMode,
            addressesMode,
            domainsRecipe,
            server,
            addDomains,
            removeDomains,
            addAddresses,
            removeAddresses));
    }

    private object HandleSaveOwnList(JsonObject args, McpSettings settings)
    {
        var name = Str(args, "name") ?? string.Empty;
        var entries = StrList(args, "entries");
        var replace = Bool(args, "replace") == true;
        var mode = Str(args, "mode");
        var recipe = Str(args, "recipe");
        var server = Str(args, "server");
        var position = Str(args, "position");

        if (!string.IsNullOrWhiteSpace(position))
        {
            var dns = args.ContainsKey("dns") ? (Str(args, "dns") ?? string.Empty) : null;
            return WrapWithSnapshot("save_own_list", settings, armRollback: false, () =>
                InvokeSaveOwnListWithPosition(name, entries, replace, mode, recipe, server, dns, position));
        }

        if (args.ContainsKey("dns"))
        {
            var dns = Str(args, "dns") ?? string.Empty;
            return WrapWithSnapshot("save_own_list", settings, armRollback: false, () =>
                InvokeSaveOwnListWithDns(name, entries, replace, mode, recipe, server, dns));
        }

        return WrapWithSnapshot("save_own_list", settings, armRollback: false, () => _api.SaveOwnList(
            name,
            entries,
            replace,
            mode,
            recipe,
            server));
    }

    private object HandleListServersAndDns()
    {
        var settings = _api.GetSettings();
        return new
        {
            servers = _api.ListServers(),
            pools = settings.Pools,
            selectiveRouting = settings.SelectiveRouting,
            dnsProviders = _api.ListDnsProviders(),
            dnsCryptModes = _api.ListDnsCryptModes(),
            dnsState = TryBuildDnsState(settings),
            customDns = TryListCustomDns(),
            dnsProfiles = TryListDnsProfiles(),
            modDnsResolvers = TryListModDnsResolvers(),
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object TryListUdpRecipes()
    {
        try { return _api.ListUdpRecipes(); }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException or NotSupportedException) { return Array.Empty<object>(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object TryListDnsProfiles()
    {
        try { return _api.ListDnsProfiles(); }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException or NotSupportedException) { return Array.Empty<object>(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object TryListModDnsResolvers()
    {
        try { return _api.ListModDnsResolvers(); }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException or NotSupportedException) { return Array.Empty<object>(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeSetServicePartRouteExtended(
        string serviceOrList,
        string? partName,
        string mode,
        string? recipe,
        string? udpRecipe,
        string? server,
        string? dns) =>
        _api.SetServicePartRouteExtended(serviceOrList, partName, mode, recipe, udpRecipe, server, dns);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Task<ModPageResourcesResult> InvokeProbePageResourcesAsync(string host, int limit, CancellationToken cancellationToken) =>
        _api.ProbePageResourcesAsync(host, limit, cancellationToken);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> HandleCheckDiscordAsync(JsonObject args, McpSettings settings, CancellationToken cancellationToken)
    {
        bool compute = Bool(args, "computeAutoTune") != false;
        bool apply = Bool(args, "applyAutoTune") == true;
        var symptoms = args.ContainsKey("symptoms") ? StrList(args, "symptoms") : null;

        ModSnapshotInfo? snap = null;
        if (apply)
            snap = _api.CreateSnapshot("MCP: check_discord");

        var res = await _api.CheckDiscordAsync(compute, apply, symptoms, cancellationToken).ConfigureAwait(false);
        if (!apply || !res.Applied || snap is null)
            return res;

        ModPendingConfirmInfo? pending = settings.AutoRollbackGuard
            ? _api.ArmAutoRollback(snap.Id, "MCP: check_discord", settings.AutoRollbackSeconds)
            : null;

        return new
        {
            result = res,
            snapshotId = snap.Id,
            pendingAutoRollback = pending,
            hint = pending is not null
                ? $"Взведён автооткат через {pending.SecondsRemaining} с. После перезапуска движков и проверки вызовите manage_snapshots(action=\"confirm\")."
                : null,
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> HandlePickTunnelServerDesyncAsync(JsonObject args, McpSettings settings, CancellationToken cancellationToken)
    {
        var serverTag = Str(args, "serverTag");
        bool apply = Bool(args, "apply") == true;

        ModSnapshotInfo? snap = null;
        if (apply)
            snap = _api.CreateSnapshot("MCP: pick_tunnel_server_desync");

        var res = await _api.PickTunnelServerDesyncAsync(serverTag, apply, cancellationToken).ConfigureAwait(false);
        if (!apply || !res.Applied || snap is null)
            return res;

        ModPendingConfirmInfo? pending = settings.AutoRollbackGuard
            ? _api.ArmAutoRollback(snap.Id, "MCP: pick_tunnel_server_desync", settings.AutoRollbackSeconds)
            : null;

        return new
        {
            result = res,
            snapshotId = snap.Id,
            pendingAutoRollback = pending,
            hint = pending is not null
                ? $"Взведён автооткат через {pending.SecondsRemaining} с. После перезапуска движков и проверки вызовите manage_snapshots(action=\"confirm\")."
                : null,
        };
    }

    private Task<ModDnsCheckResult> HandleCheckDnsAsync(JsonObject args, CancellationToken cancellationToken)
    {
        bool survey = Bool(args, "surveyProviders") == true;
        bool router = Bool(args, "checkRouter") == true;
        var testHosts = args.ContainsKey("testHosts") ? StrList(args, "testHosts") : null;
        bool testActiveUpstreams = Bool(args, "testActiveUpstreams") == true;
        bool testLeakGuard = Bool(args, "testLeakGuard") == true;

        if (testHosts is { Count: > 0 } || testActiveUpstreams || testLeakGuard)
            return InvokeCheckDnsExtendedAsync(survey, router, testHosts, testActiveUpstreams, testLeakGuard, cancellationToken);

        return _api.CheckDnsAsync(survey, router, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object InvokeInspectDnsConfig() => _api.InspectDnsConfig();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Task<ModDnsCheckResult> InvokeCheckDnsExtendedAsync(
        bool surveyProviders,
        bool checkRouter,
        IReadOnlyList<string>? testHosts,
        bool testActiveUpstreams,
        bool testLeakGuard,
        CancellationToken cancellationToken) =>
        _api.CheckDnsExtendedAsync(surveyProviders, checkRouter, testHosts, testActiveUpstreams, testLeakGuard, cancellationToken);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeSetServicePartRouteWithDns(
        string serviceOrList,
        string? partName,
        string mode,
        string? recipe,
        string? server,
        string? dns) =>
        _api.SetServicePartRouteWithDns(serviceOrList, partName, mode, recipe, server, dns);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeAddProgramRouteWithDns(
        string programExe,
        bool autoFill,
        string? domainsMode,
        string? addressesMode,
        string? domainsRecipe,
        string? server,
        IReadOnlyList<string>? initialDomains,
        IReadOnlyList<string>? initialAddresses,
        string? domainsDns) =>
        _api.AddProgramRouteWithDns(programExe, autoFill, domainsMode, addressesMode, domainsRecipe, server, initialDomains, initialAddresses, domainsDns);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeUpdateProgramRouteWithDns(
        string programExe,
        bool? autoFill,
        string? domainsMode,
        string? addressesMode,
        string? domainsRecipe,
        string? server,
        IReadOnlyList<string>? addDomains,
        IReadOnlyList<string>? removeDomains,
        IReadOnlyList<string>? addAddresses,
        IReadOnlyList<string>? removeAddresses,
        string? domainsDns) =>
        _api.UpdateProgramRouteWithDns(programExe, autoFill, domainsMode, addressesMode, domainsRecipe, server, addDomains, removeDomains, addAddresses, removeAddresses, domainsDns);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeSaveOwnListWithDns(
        string name,
        IReadOnlyList<string> entries,
        bool replace,
        string? mode,
        string? recipe,
        string? server,
        string? dns) =>
        _api.SaveOwnListWithDns(name, entries, replace, mode, recipe, server, dns);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeSaveOwnListWithPosition(
        string name,
        IReadOnlyList<string> entries,
        bool replace,
        string? mode,
        string? recipe,
        string? server,
        string? dns,
        string? position) =>
        _api.SaveOwnListWithPosition(name, entries, replace, mode, recipe, server, dns, position);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeAddProgramRouteWithPosition(
        string programExe,
        bool autoFill,
        string? domainsMode,
        string? addressesMode,
        string? domainsRecipe,
        string? server,
        IReadOnlyList<string>? initialDomains,
        IReadOnlyList<string>? initialAddresses,
        string? domainsDns,
        string? position) =>
        _api.AddProgramRouteWithPosition(programExe, autoFill, domainsMode, addressesMode, domainsRecipe, server, initialDomains, initialAddresses, domainsDns, position);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object InvokeCheckRouteConflicts() => _api.CheckRouteConflicts();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object InvokeFixRouteOrder()
    {
        var snap = _api.CreateSnapshot("MCP: fix_route_order");
        var result = _api.FixRouteOrder();
        return new
        {
            result.Ok,
            result.MovedCount,
            result.RemainingConflicts,
            result.MutualCycles,
            result.Message,
            result.NeedsRestart,
            snapshotId = snap.Id,
        };
    }

    private static object TryBuildDnsState(ModSettingsSnapshot s)
    {
        try
        {
            return BuildSplitDnsState(s);
        }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException)
        {
            return new
            {
                dnsServer = s.DnsServer,
                spareDnsServer = s.SpareDnsServer,
                useRouterDns = s.UseRouterDns,
                routerDnsAddress = s.RouterDnsAddress,
                dnsLeakGuard = s.DnsLeakGuard,
                dnsCrypt = s.DnsCrypt,
                adapterDns = s.AdapterDns,
            };
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object BuildSplitDnsState(ModSettingsSnapshot s) => new
    {
        dnsMode = s.DnsMode,
        dnsServer = s.DnsServer,
        directDnsServer = s.DirectDnsServer,
        tunnelDnsServer = s.TunnelDnsServer,
        desyncDnsVia = s.DesyncDnsVia,
        spareDnsServer = s.SpareDnsServer,
        useRouterDns = s.UseRouterDns,
        routerDnsAddress = s.RouterDnsAddress,
        useRouterForLocalZones = s.UseRouterForLocalZones,
        ignoreRouteDns = s.IgnoreRouteDns,
        dnsEngineInDesync = s.DnsEngineInDesync,
        dnsLeakGuard = s.DnsLeakGuard,
        dnsLeakGuardActive = s.DnsLeakGuardActive,
        autoDesyncDirectDoh = s.AutoDesyncDirectDoh,
        allowPlaintextTcpFallback = s.AllowPlaintextTcpFallback,
        dnsCrypt = s.DnsCrypt,
        modDns = TryGetModDns(s),
        adapterDns = s.AdapterDns,
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? TryGetModDns(ModSettingsSnapshot s)
    {
        try { return s.ModDns; }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException) { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<ModCustomDnsInfo> TryListCustomDns()
    {
        try
        {
            return _api.ListCustomDns();
        }
        catch (Exception ex) when (ex is MissingMethodException or TypeLoadException or NotSupportedException)
        {
            return [];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Task<ModSiteFixResult> InvokeFixSiteExtendedAsync(string host, string? serviceOrList, bool telegram, bool apply, CancellationToken cancellationToken) =>
        _api.FixSiteExtendedAsync(host, serviceOrList, telegram, apply, cancellationToken);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeSetServicePartSpecialRoute(string serviceOrList, string? partName, string special, string? pin, string? recipe) =>
        _api.SetServicePartSpecialRoute(serviceOrList, partName, special, pin, recipe);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object InvokeListModActions() => _api.ListModActions();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> InvokeGetLiveTunnelAsync(CancellationToken cancellationToken) =>
        await _api.GetLiveTunnelStateAsync(cancellationToken).ConfigureAwait(false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> InvokeSelectLiveServerAsync(string group, string serverTag, CancellationToken cancellationToken) =>
        await _api.SelectLiveServerAsync(group, serverTag, cancellationToken).ConfigureAwait(false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> InvokeCreateSupportReportAsync(CancellationToken cancellationToken) =>
        await _api.CreateSupportReportAsync(cancellationToken).ConfigureAwait(false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> HandleInspectPresetAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? "inspect").Trim().ToLowerInvariant();
        var presetName = Str(args, "presetName");
        return action switch
        {
            "inspect" => _api.InspectPreset(presetName, Str(args, "matchHost")),
            "dry_run" or "dryrun" => await _api.DryRunWinwsAsync(presetName, cancellationToken).ConfigureAwait(false),
            "duplicate" or "copy" or "rename" => _api.ManagePresetFile(action, presetName ?? string.Empty, Str(args, "newName")),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: inspect, dry_run, duplicate, rename."),
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> HandleManageCustomDnsAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? "list").Trim().ToLowerInvariant();
        return action switch
        {
            "list" => _api.ListCustomDns(),
            "save" or "add" => await _api.SaveCustomDnsAsync(
                Str(args, "name"),
                Str(args, "address"),
                Str(args, "secondary"),
                Str(args, "dohName"),
                Str(args, "dohPath"),
                Bool(args, "intermediary") == true,
                cancellationToken).ConfigureAwait(false),
            "remove" or "delete" => _api.RemoveCustomDns(Str(args, "address") ?? string.Empty),
            "list_profiles" => InvokeListDnsProfiles(),
            "save_profile" => InvokeSaveDnsProfile(args),
            "remove_profile" => InvokeRemoveDnsProfile(Str(args, "profileId") ?? Str(args, "id") ?? string.Empty),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: list, save, remove, list_profiles, save_profile, remove_profile."),
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object InvokeListDnsProfiles() => _api.ListDnsProfiles();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeSaveDnsProfile(JsonObject args) =>
        _api.SaveDnsProfile(
            Str(args, "profileId") ?? Str(args, "id") ?? string.Empty,
            Str(args, "name") ?? string.Empty,
            Str(args, "address") ?? Str(args, "server") ?? string.Empty,
            Str(args, "type") ?? "https",
            Str(args, "dohName") ?? Str(args, "serverName"),
            Str(args, "dohPath") ?? Str(args, "path"),
            Int(args, "port"),
            Bool(args, "viaTunnel") == true);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeRemoveDnsProfile(string id) => _api.RemoveDnsProfile(id);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> HandleRestoreHostsBackupAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? "list").Trim().ToLowerInvariant();
        return action switch
        {
            "list" => _api.ListHostsBackups(),
            "restore" => await _api.RestoreHostsBackupAsync(Str(args, "fileName") ?? string.Empty, cancellationToken).ConfigureAwait(false),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: list, restore."),
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object HandleManageRouteBundles(JsonObject args, McpSettings settings)
    {
        var action = (Str(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "export":
                return _api.ExportRouteBundle(Str(args, "serviceOrFolder") ?? string.Empty, Str(args, "fileName"));
            case "import_preview" or "preview":
                return _api.ImportRouteBundle(Str(args, "filePath") ?? string.Empty, apply: false);
            case "import_apply" or "apply":
            {
                var snap = _api.CreateSnapshot("MCP: import_route_bundle");
                var res = _api.ImportRouteBundle(Str(args, "filePath") ?? string.Empty, apply: true);
                return new
                {
                    res.Ok,
                    res.Message,
                    res.FilePath,
                    res.Caption,
                    res.Steps,
                    snapshotId = snap.Id,
                };
            }
            default:
                return new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: export, import_preview, import_apply.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> HandleCheckUpdatesAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (Str(args, "action") ?? "check").Trim().ToLowerInvariant();
        return action switch
        {
            "check" => await _api.CheckUpdatesAndCatalogAsync(cancellationToken).ConfigureAwait(false),
            "install_mod" or "install" or "update_mod" => await _api.InstallCatalogModAsync(Str(args, "modId") ?? string.Empty, cancellationToken).ConfigureAwait(false),
            _ => new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: check, install_mod."),
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<object> InvokeModActionAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var modId = Str(args, "modId") ?? string.Empty;
        var actionId = Str(args, "actionId") ?? string.Empty;
        var mapped = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        if (args["arguments"] is JsonObject argObj)
        {
            foreach (var kv in argObj)
            {
                if (kv.Value is null)
                    mapped[kv.Key] = null;
                else if (kv.Value.GetValueKind() == JsonValueKind.String)
                    mapped[kv.Key] = kv.Value.GetValue<string>();
                else
                    mapped[kv.Key] = kv.Value.ToJsonString();
            }
        }

        return await _api.InvokeModActionAsync(modId, actionId, mapped, cancellationToken).ConfigureAwait(false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Task<ModReportSendResult> InvokeSendSupportReportAsync(JsonObject args, CancellationToken cancellationToken) =>
        _api.SendSupportReportAsync(
            Str(args, "description") ?? string.Empty,
            Str(args, "contact"),
            Str(args, "archivePath"),
            cancellationToken);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object InvokeGetTunnelSettings() => _api.GetTunnelSettings();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModActionResult InvokeClearServerMemory() => _api.ClearServerMemory();

    private object HandleManageTunnelSettings(JsonObject args, McpSettings settings)
    {
        var action = (Str(args, "action") ?? "get").Trim().ToLowerInvariant();
        switch (action)
        {
            case "get":
                return InvokeGetTunnelSettings();

            case "clear_server_memory":
            case "clear_memory":
                return InvokeClearServerMemory();

            case "add_bypass_program":
            case "remove_bypass_program":
            {
                var programs = new List<string>();
                var single = Str(args, "program");
                if (!string.IsNullOrWhiteSpace(single))
                    programs.Add(single);
                foreach (var p in StrList(args, "programs"))
                {
                    if (!string.IsNullOrWhiteSpace(p))
                        programs.Add(p);
                }

                if (programs.Count == 0)
                    return new ModActionResult(false, "Укажите имя файла программы (*.exe) в поле program.");

                var arr = new JsonArray();
                foreach (var p in programs)
                    arr.Add(p);

                var patchKey = action == "add_bypass_program"
                    ? "addTunnelBypassPrograms"
                    : "removeTunnelBypassPrograms";
                var patchObj = new JsonObject { [patchKey] = arr };

                return WrapWithSnapshot(
                    $"manage_tunnel_settings:{action}",
                    settings,
                    armRollback: false,
                    () => _api.UpdateSettings(ParseSettingsPatch(patchObj)));
            }

            case "update":
            case "set":
            {
                var patchObj = ExtractTunnelPatchObject(args);
                if (patchObj.Count == 0)
                    return new ModActionResult(false, "Не передано ни одного параметра настроек туннеля для изменения.");

                return WrapWithSnapshot(
                    "manage_tunnel_settings",
                    settings,
                    armRollback: IsRiskySettingsPatch(patchObj),
                    () => _api.UpdateSettings(ParseSettingsPatch(patchObj)));
            }

            default:
                return new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: get, update, add_bypass_program, remove_bypass_program, clear_server_memory.");
        }
    }

    private static JsonObject ExtractTunnelPatchObject(JsonObject args)
    {
        var patchObj = new JsonObject();
        if (args["settings"] is JsonObject nested)
        {
            foreach (var kv in nested)
                patchObj[kv.Key] = kv.Value?.DeepClone();
        }

        foreach (var kv in args)
        {
            if (kv.Key is "action" or "program" or "programs" or "settings")
                continue;
            patchObj[kv.Key] = kv.Value?.DeepClone();
        }

        return patchObj;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private McpScope ResolveInvokeModActionScope(JsonObject args)
    {
        try
        {
            var modId = Str(args, "modId");
            var actionId = Str(args, "actionId");
            if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(actionId))
                return McpScope.Control;

            var match = _api.ListModActions().FirstOrDefault(a =>
                string.Equals(a.ModId, modId.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.ActionId, actionId.Trim(), StringComparison.OrdinalIgnoreCase));

            return match is { RequiresControl: false } ? McpScope.Read : McpScope.Control;
        }
        catch (Exception)
        {
            return McpScope.Control;
        }
    }

    private McpScope ResolveToolScope(string toolName, JsonObject args) =>
        string.Equals(toolName, "invoke_mod_action", StringComparison.Ordinal)
            ? ResolveInvokeModActionScope(args)
            : GetToolScope(toolName, args);

    // -------------------------------------------------------------------------
    // Ресурсы и промпты MCP
    // -------------------------------------------------------------------------

    private JsonObject HandleResourcesList() => new()
    {
        ["resources"] = new JsonArray
        {
            ResourceDef("netzapret://status", "Состояние NetZapret", "Текущий режим, пресет, движки и нагрузка."),
            ResourceDef("netzapret://settings", "Настройки NetZapret", "Безопасный снимок настроек без секретов."),
            ResourceDef("netzapret://rules/user", "Пользовательские правила", "Содержимое rules.user.yaml в порядке вычисления."),
            ResourceDef("netzapret://routes/programs", "Маршруты программ", "Папки программ и их списки доменов/адресов."),
            ResourceDef("netzapret://logs/supervisor", "Журнал супервизора", "Последние 100 строк supervisor.log (без секретов)."),
            ResourceDef("netzapret://dns/custom", "Свои DNS и DoH-посредники", "Пользовательские резолверы из config/dns.user.json."),
            ResourceDef("netzapret://dns/config", "Скомпилированная конфигурация DNS", "Серверы и правила секции dns в singbox.json, авто-десинк DoH, Leak Guard и замечание сторожа (без секретов)."),
            ResourceDef("netzapret://mods/actions", "Действия активных модов", "Действия автоматизации, зарегистрированные активными модами (например, AdBlock)."),
            ResourceDef("netzapret://tunnel/settings", "Настройки туннеля", "Полный снимок «Настроек туннеля», включая обход по программам, проверки узлов, память серверов и предупреждения."),
            ResourceDef("netzapret://routes/conflicts", "Конфликты маршрутов и пинов", "Проверка перекрытий приоритета в rules.user.yaml, взаимных циклов между списками и противоречий с пинами hosts."),
            ResourceDef("netzapret://mods", "Установленные моды", "Список всех установленных модов NetZapret, их состояние, совместимость версий и ошибки."),
        },
    };

    private JsonObject HandleResourcesRead(JsonObject? p)
    {
        var settings = _getSettings();
        if (!settings.AllowReadAndDiagnostics)
            throw new InvalidOperationException("Чтение и диагностика отключены в настройках мода MCP.");

        var uri = Str(p, "uri") ?? string.Empty;
        object data = uri switch
        {
            "netzapret://status" => _api.GetStatus(),
            "netzapret://settings" => _api.GetSettings(),
            "netzapret://rules/user" => _api.ListUserRules(),
            "netzapret://routes/programs" => _api.ListProgramRoutes(),
            "netzapret://logs/supervisor" => _api.ReadLogs("supervisor", 100),
            "netzapret://dns/custom" => InvokeListCustomDnsResource(),
            "netzapret://dns/config" => InvokeInspectDnsConfig(),
            "netzapret://mods/actions" => InvokeListModActions(),
            "netzapret://tunnel/settings" => InvokeGetTunnelSettings(),
            "netzapret://routes/conflicts" => InvokeCheckRouteConflicts(),
            "netzapret://mods" => _api.ListMods(),
            _ => throw new InvalidOperationException($"Неизвестный ресурс «{uri}»."),
        };

        return new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = uri,
                    ["mimeType"] = "application/json",
                    ["text"] = JsonSerializer.Serialize(data, JsonOut),
                },
            },
        };
    }

    private JsonObject HandlePromptsList() => new()
    {
        ["prompts"] = new JsonArray
        {
            PromptDef("fix_service", "Пошаговая диагностика и починка сайта или сервиса в NetZapret.", ("target", "Домен или название сервиса (например discord.com)", true)),
            PromptDef("fix_game", "Настройка обхода для игры: Наблюдение → папка программы → проверка Game Filter через A/B/A.", ("game_exe", "Имя исполняемого файла игры (например game.exe)", true)),
            PromptDef("fix_youtube", "Диагностика узлов видео YouTube и настройка десинка/QUIC."),
            PromptDef("compare_presets_aba", "Честное A/B/A-сравнение двух пресетов winws2 на выбранных сайтах.", ("targets", "Домены через запятую", true), ("preset_b", "Имя пресета B для сравнения", true)),
            PromptDef("send_bug_report", "Сбор диагностики, самостоятельное заполнение описания проблемы и отправка отчёта разработчику NetZapret.", ("symptom", "Что не работает со слов пользователя (необязательно)", false)),
            PromptDef("diagnose_dns", "Пошаговая диагностика Split-DNS, утечек UDP:53, авто-десинка DoH и точечного DNS (dns:) для маршрутов.", ("target", "Проблемный домен для проверки (необязательно)", false)),
            PromptDef("fix_discord", "Пошаговая диагностика и починка Discord: обновления, чаты, картинки 36 КБ, QUIC, управляющий канал голоса и UDP IP Discovery.", ("symptom", "Что не работает (updates, chat, media, voice, voice_unstable — необязательно)", false)),
            PromptDef("diagnose_vpn", "Диагностика проблем с VPN-туннелем: живое состояние Clash API, одиночная проверка сервера, десинк для серверов VPN, TLS-фрагментация, ML-KEM, стек TUN и FakeIP.", ("server_tag", "Проблемный тег сервера VPN (необязательно)", false)),
        },
    };

    private static JsonObject HandlePromptsGet(JsonObject? p)
    {
        var name = Str(p, "name") ?? string.Empty;
        var args = p?["arguments"] as JsonObject;

        string text = name switch
        {
            "fix_service" =>
                $"У пользователя перестал открываться «{Str(args, "target") ?? "сервис"}». " +
                "1) Вызови get_status, list_services, list_user_rules, get_hosts_and_pins, list_mod_actions, where и probe_site(mode='auto'). " +
                "2) Проверь, не блокирует ли домен активный AdBlock (invoke_mod_action для adblock:check_domain), и проверь get_watch / capture_watch, чтобы увидеть реальные поддомены и CDN (не выдумывай домены по памяти). " +
                "3) Проверь секцию пресета (inspect_preset(matchHost=...)), затем иди по лестнице: выключенный маршрут / битые пины hosts → десинк и перебор рецептов (fix_site(apply=false) и aba_test с serviceChangesB, включая проблемные CDN-адреса через pinnedIp, например seqovl-4pda / multidisorder) → пины (check_and_refresh_pins(action='pick', apply=false)) → и только если десинк и пины замером не помогли, предлагай VPN (tunnel). " +
                "4) После подтверждения замером примени минимальное исправление, перезапусти движки (control_engines), перепроверь проблемные хосты через probe_site и подтверди через manage_snapshots(action='confirm').",
            "fix_game" =>
                $"Нужно настроить NetZapret для игры «{Str(args, "game_exe") ?? "game.exe"}». " +
                "1) Вызови get_status, list_program_routes и при необходимости get_watch / capture_watch(processFilter=имя игры), чтобы увидеть реальные соединения игры. " +
                "2) Для игры с проблемами UDP-матчмейкинга сначала пробуй точечный Game Filter только для неё: set_user_rule(match='process', value=имя игры, mode='desync', udpRecipe='game-filter') (или game-udp-fake / game-udp-stun / pass, если мешает пресет). " +
                "3) Если десинк не помогает — переведи игру в VPN через set_user_rule(match='process', value=имя игры, mode='proxy') и при работе в Гибриде пополни списки через update_program_route. " +
                "4) Перезапусти движки при необходимости, подтверди через manage_snapshots(action='confirm') и объясни пользователю, что настроено.",
            "fix_youtube" =>
                "Проведи диагностику YouTube: вызови get_status, where('youtube.com'), where('googlevideo.com') и check_youtube(computeAutoTune=true, applyAutoTune=false). " +
                "На основе замера предложи и (если разрешено управление) примени оптимальную настройку YouTube или маршрут, затем перезамерь.",
            "compare_presets_aba" =>
                $"Проведи честный A/B/A-тест пресета «{Str(args, "preset_b") ?? ""}» против текущего на целях «{Str(args, "targets") ?? ""}» через aba_test (repeats=2, pinResolvedIps=true) и покажи сравнительную таблицу A1 / B / A2.",
            "send_bug_report" =>
                $"Нужно подготовить и отправить отчёт о проблеме разработчику NetZapret{(string.IsNullOrWhiteSpace(Str(args, "symptom")) ? string.Empty : $" («{Str(args, "symptom")}»)")}. " +
                "1) Собери факты: вызови get_status, run_doctor, manage_tunnel_settings(action='get'), get_logs(source='supervisor', maxLines=60) и, если указан проблемный сайт/сервис, probe_site. " +
                "2) Самостоятельно составь чёткое, краткое техническое описание проблемы на русском (до 2000 знаков) для поля description: что именно не работает, текущий режим/пресет/туннель, найденные коды ошибок NZ-* и почерки Signatures, что уже пробовали и какой был результат. Никаких ссылок подписок, ключей VPN, токенов и личных данных! " +
                "3) Если пользователь ещё не подтвердил отправку — покажи составленное описание и спроси подтверждение (и контакт для ответа, только если человек сам захочет оставить его). " +
                "4) Вызови send_support_report(description=..., contact=...) и сообщи пользователю выданный ticketId и способ доставки (напрямую или через туннель).",
            "diagnose_dns" =>
                $"Проведи пошаговую диагностику Split-DNS в NetZapret{(string.IsNullOrWhiteSpace(Str(args, "target")) ? string.Empty : $" для «{Str(args, "target")}»")}. " +
                "1) Вызови get_status, list_servers_and_dns и inspect_dns — проверь режим DNS (Split/Tunnel/Direct), скомпилированные серверы (dns-direct, dns-tunnel, dns-router, dns-profile-*), отсутствие нешифрованного remote-tcp, авто-десинк прямого DoH (desync-doh.txt и winws2-args.txt), статус WFP Leak Guard и замечание сторожа. " +
                "2) Вызови where для проблемного домена (если указан) и контрольных доменов (например ya.ru и discord.com), чтобы сравнить ожидаемый путь DNS (direct / fakeip / tunnel / router / правило dns:). " +
                "3) Запусти check_dns с testActiveUpstreams=true, testLeakGuard=true и testHosts (проблемный + контрольные домены), чтобы проверить живые апстримы DoH/DoT, блокировку открытого UDP:53 и фактическое разрешение имён (включая FakeIP). " +
                "4) Проверь флаг ignoreRouteDns (в inspect_dns / get_settings): если он включён, НИКОГДА не выключай ignoreRouteDns самовольно без явного согласия пользователя. Если проблема касается отдельного сайта/сервиса/программы — всегда предпочитай точечный dns: (direct, tunnel, router, direct:<ip>, tunnel:<ip> или сброс через '') через set_user_rule / set_service_route / save_own_list / add_program_route / update_program_route вместо правки глобального DNS (глобальный DNS меняй только по прямому запросу пользователя или если сломан сам глобальный DoH), затем перезапусти движки и перепроверь.",
            "fix_discord" =>
                $"Проведи диагностику и починку Discord{(string.IsNullOrWhiteSpace(Str(args, "symptom")) ? string.Empty : $" (симптом: «{Str(args, "symptom")}»)")}. " +
                "1) Вызови get_status, list_services(filter='Discord'), get_hosts_and_pins и check_discord(computeAutoTune=true, applyAutoTune=false" +
                (string.IsNullOrWhiteSpace(Str(args, "symptom")) ? string.Empty : $", symptoms=['{Str(args, "symptom")}']") +
                "). " +
                "2) Оцени каждый узел: обновления, сайт/шлюз, картинки (вкл. заморозку 36 КБ), QUIC, управляющий канал 443/2083, UDP IP Discovery и чужие строки hosts. " +
                "3) Сначала устрани помехи (чужие hosts / выключенный маршрут / мешающий ручной рецепт) или примени рекомендованную настройку Discord (check_discord(applyAutoTune=true)), перезапусти движки, перепроверь check_discord(computeAutoTune=false) и подтверди через manage_snapshots(action='confirm'). Голос в VPN переводи только если десинк и смена подделки замером не помогли.",
            "diagnose_vpn" =>
                $"Проведи диагностику VPN-туннеля NetZapret{(string.IsNullOrWhiteSpace(Str(args, "server_tag")) ? string.Empty : $" для сервера «{Str(args, "server_tag")}»")}. " +
                "1) Вызови get_status, manage_tunnel_settings(action='get'), get_live_tunnel, list_servers_and_dns и get_logs(source='sing-box', maxLines=60). " +
                "2) Проверь выбранный сервер одиночной пробой check_server (никогда не бей залпом по десятку серверов подряд!). " +
                "3) Если TCP-сервер VPN (VLESS/Trojan/VMess) режет провайдер — прогони pick_tunnel_server_desync(apply=false) и проверь настройки tlsFragment, realityMlkemAuto / realityMlkem и tunnelServerDesync. " +
                "4) Если VPN подключается, но ломаются игры в режиме «Туннель» — проверь fakeIpInFullTunnel, tunStack (Gvisor/Mixed/System) и tunnelIpv6. После любых правок перезапусти движки и подтверди через manage_snapshots(action='confirm').",
            _ => throw new InvalidOperationException($"Неизвестный промпт «{name}»."),
        };

        return new JsonObject
        {
            ["description"] = name,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = text,
                    },
                },
            },
        };
    }

    // -------------------------------------------------------------------------
    // Права доступа и разбор аргументов
    // -------------------------------------------------------------------------

    public static McpScope GetToolScope(string toolName, JsonObject? args = null)
    {
        var action = (Str(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        var apply = Bool(args, "apply") == true;

        return toolName switch
        {
            "get_status" or "get_settings" or "run_doctor" or "where"
                or "list_services" or "list_user_rules" or "check_route_conflicts" or "list_program_routes" or "list_own_lists"
                or "list_presets_and_recipes" or "list_servers_and_dns"
                or "get_logs" or "get_watch" or "get_network_snapshot" or "get_adapter_dns"
                or "get_hosts_and_pins" or "get_tg_proxy_status" or "list_mods"
                or "list_mod_actions" or "get_live_tunnel" or "inspect_dns" or "create_support_report" => McpScope.Read,

            "inspect_preset" when action is "" or "inspect" or "dry_run" or "dryrun" => McpScope.Read,
            "manage_tunnel_settings" when action is "" or "get" => McpScope.Read,
            "manage_custom_dns" when action is "" or "list" or "list_profiles" => McpScope.Read,
            "restore_hosts_backup" when action is "" or "list" => McpScope.Read,
            // export пишет только в reports\ (как create_support_report), import_preview только читает.
            "manage_route_bundles" when action is "export" or "import_preview" or "preview" => McpScope.Read,
            "check_updates" when action is "" or "check" => McpScope.NetworkTest,

            "control_watch" when action is "" or "status" => McpScope.Read,
            "check_youtube" when Bool(args, "applyAutoTune") == true => McpScope.Control,
            "check_discord" when Bool(args, "applyAutoTune") == true => McpScope.Control,
            "pick_tunnel_server_desync" when apply => McpScope.Control,
            "fix_site" when apply => McpScope.Control,
            // Безопасный allowlist для check_and_refresh_pins: без прав Control разрешены только check и pick без apply.
            "check_and_refresh_pins" => (action is "" or "check" || (action == "pick" && !apply))
                ? McpScope.NetworkTest
                : McpScope.Control,
            "control_tg_proxy" when action == "tune" && Bool(args, "save") == false => McpScope.NetworkTest,
            // capture_watch по умолчанию дописывает маршруты программ (enableProgramLearning != false),
            // поэтому без явного enableProgramLearning=false требует прав Control.
            "capture_watch" => Bool(args, "enableProgramLearning") == false ? McpScope.NetworkTest : McpScope.Control,

            "probe_site" or "probe_batch" or "probe_page_resources" or "run_blockcheck"
                or "check_dns" or "check_youtube" or "check_discord" or "check_server"
                or "pick_tunnel_server_desync" or "speed_test" or "fix_site" or "aba_test" => McpScope.NetworkTest,

            "manage_snapshots" when action is "list" or "status" => McpScope.Read,

            _ => McpScope.Control,
        };
    }

    private static bool IsScopeAllowed(McpScope scope, McpSettings settings, out string message)
    {
        switch (scope)
        {
            case McpScope.Read when !settings.AllowReadAndDiagnostics:
                message = "Чтение и диагностика отключены в настройках мода MCP (вкладка «MCP» в окне NetZapret).";
                return false;

            case McpScope.NetworkTest when !settings.AllowNetworkTestsAndAba:
                message = "Сетевые тесты и A/B/A отключены в настройках мода MCP (вкладка «MCP» в окне NetZapret).";
                return false;

            case McpScope.Control when !settings.AllowControlAndEdits:
                message = "Изменение настроек, правил и управление движками отключены в настройках мода MCP. Включите тумблер «Управление и правки» на вкладке «MCP».";
                return false;

            default:
                message = string.Empty;
                return true;
        }
    }

    private static bool IsRiskySettingsPatch(JsonObject args) =>
        args.ContainsKey("mode")
        || args.ContainsKey("desyncEnabled")
        || args.ContainsKey("tunnelEnabled")
        || args.ContainsKey("ignoreExclusions")
        || args.ContainsKey("presetName")
        || args.ContainsKey("dnsVia")
        || args.ContainsKey("dnsMode")
        || args.ContainsKey("dnsEngineInDesync")
        || args.ContainsKey("dnsServer")
        || args.ContainsKey("directDnsServer")
        || args.ContainsKey("tunnelDnsServer")
        || args.ContainsKey("desyncDnsVia")
        || args.ContainsKey("allowPlaintextTcpFallback")
        || args.ContainsKey("autoDesyncDirectDoh")
        || args.ContainsKey("useRouterForLocalZones")
        || args.ContainsKey("ignoreRouteDns")
        || args.ContainsKey("dnsCrypt")
        || args.ContainsKey("useRouterDns")
        || args.ContainsKey("adapterDns")
        || args.ContainsKey("preferredServer")
        || args.ContainsKey("clearPreferredServer")
        || args.ContainsKey("warpEnabled")
        || args.ContainsKey("warpCard")
        || args.ContainsKey("localProxyCard")
        || args.ContainsKey("bypassWhenTunnelDead")
        || args.ContainsKey("hybridProxyOnly")
        || args.ContainsKey("tlsFragment")
        || args.ContainsKey("realityMlkem")
        || args.ContainsKey("realityMlkemAuto")
        || args.ContainsKey("fakeIpMemory")
        || args.ContainsKey("killSwitch")
        || args.ContainsKey("killSwitchCard")
        || args.ContainsKey("optimizeWinws")
        || args.ContainsKey("tunnelServerDesync")
        || args.ContainsKey("tunnelServerDesyncRecipe")
        || args.ContainsKey("tunStack")
        || args.ContainsKey("tunnelIpv6")
        || args.ContainsKey("fakeIpInFullTunnel")
        || args.ContainsKey("modDns");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object InvokeListCustomDnsResource() => _api.ListCustomDns();

    private static ModSetRuleRequest ParseRuleRequest(JsonObject o)
    {
        var req = new ModSetRuleRequest
        {
            Match = Str(o, "match") ?? string.Empty,
            Value = Str(o, "value") ?? string.Empty,
            Mode = Str(o, "mode") ?? string.Empty,
            Recipe = Str(o, "recipe"),
            Server = Str(o, "server"),
            Before = Str(o, "before"),
        };

        if (o.ContainsKey("dns"))
            req = ApplyRuleDnsField(req, Str(o, "dns") ?? string.Empty);

        var special = Str(o, "special");
        var pin = Str(o, "pin");
        if (!string.IsNullOrWhiteSpace(special) || !string.IsNullOrWhiteSpace(pin))
            req = ApplySpecialRuleFields(req, special, pin);

        var udpRecipe = Str(o, "udpRecipe") ?? Str(o, "udp_recipe");
        if (!string.IsNullOrWhiteSpace(udpRecipe))
            req = ApplyUdpRecipeField(req, udpRecipe);

        var position = Str(o, "position");
        if (!string.IsNullOrWhiteSpace(position))
            req = ApplyRulePositionField(req, position);

        return req;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModSetRuleRequest ApplyRulePositionField(ModSetRuleRequest req, string position) =>
        req with { Position = position };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModSetRuleRequest ApplyRuleDnsField(ModSetRuleRequest req, string dns) =>
        req with { Dns = dns };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModSetRuleRequest ApplySpecialRuleFields(ModSetRuleRequest req, string? special, string? pin) =>
        req with { Special = special, Pin = pin };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModSetRuleRequest ApplyUdpRecipeField(ModSetRuleRequest req, string? udpRecipe) =>
        req with { UdpRecipe = udpRecipe };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModAbaServiceChange ApplyAbaServiceDns(ModAbaServiceChange change, string? dns) =>
        change with { Dns = dns };

    private static ModSettingsPatch ParseSettingsPatch(JsonObject o)
    {
        var patch = new ModSettingsPatch
        {
            Mode = Str(o, "mode"),
            DesyncEnabled = Bool(o, "desyncEnabled"),
            TunnelEnabled = Bool(o, "tunnelEnabled"),
            IgnoreExclusions = Bool(o, "ignoreExclusions"),
            PresetName = o.ContainsKey("presetName") ? (Str(o, "presetName") ?? string.Empty) : null,
            GameFilter = Bool(o, "gameFilter"),
            CaptureWidth = Str(o, "captureWidth"),
            SetFakeSwap = ParseFakeSwap(o["setFakeSwap"] as JsonObject),
            ClearFakeSwap = ParseFakeSwap(o["clearFakeSwap"] as JsonObject),
            ClearAllFakeSwaps = Bool(o, "clearAllFakeSwaps"),
            YoutubeNodes = Bool(o, "youtubeNodes"),
            YoutubeDoubled = Bool(o, "youtubeDoubled"),
            YoutubeFarMs = Int(o, "youtubeFarMs"),
            YoutubeDropQuic = Bool(o, "youtubeDropQuic"),
            ClearYoutubeTune = Bool(o, "clearYoutubeTune"),
            DnsVia = Str(o, "dnsVia"),
            DnsServer = Str(o, "dnsServer"),
            SpareDnsServer = o.ContainsKey("spareDnsServer") ? (Str(o, "spareDnsServer") ?? string.Empty) : null,
            DnsAuto = Bool(o, "dnsAuto"),
            DnsCrypt = o.ContainsKey("dnsCrypt") ? (Str(o, "dnsCrypt") ?? string.Empty) : null,
            UseRouterDns = Bool(o, "useRouterDns"),
            RouterDnsAddress = Str(o, "routerDnsAddress"),
            DnsLeakGuard = Bool(o, "dnsLeakGuard"),
            AdapterDns = Str(o, "adapterDns"),
            AutoRepin = Bool(o, "autoRepin"),
            PreferredServer = Str(o, "preferredServer"),
            ClearPreferredServer = Bool(o, "clearPreferredServer"),
            WarpEnabled = Bool(o, "warpEnabled"),
            BypassWhenTunnelDead = Bool(o, "bypassWhenTunnelDead"),
            KillSwitch = Bool(o, "killSwitch"),
            ForeignExitsOnly = Bool(o, "foreignExitsOnly"),
            StableFirst = Bool(o, "stableFirst"),
            HideVpnFromRussianApps = Bool(o, "hideVpnFromRussianApps"),
            ReplaceSilentServer = Bool(o, "replaceSilentServer"),
            TlsFragment = Str(o, "tlsFragment"),
            RealityMlkem = Bool(o, "realityMlkem"),
            RealityMlkemAuto = Bool(o, "realityMlkemAuto"),
            FakeIpMemory = Bool(o, "fakeIpMemory"),
            SelectiveRouting = Bool(o, "selectiveRouting"),
            DeadPoolToDefault = Bool(o, "deadPoolToDefault"),
            LocalProxyOn = Bool(o, "localProxyOn"),
            LocalProxyPort = Int(o, "localProxyPort"),
            LocalProxyLan = Bool(o, "localProxyLan"),
            LocalProxyPool = o.ContainsKey("localProxyPool") ? (Str(o, "localProxyPool") ?? string.Empty) : null,
            HybridProxyOnly = Bool(o, "hybridProxyOnly"),
            TelegramProxy = Bool(o, "telegramProxy"),
            TelegramProxyPort = Int(o, "telegramProxyPort"),
            TelegramProxyAlways = Bool(o, "telegramProxyAlways"),
            TelegramProxyAuto = Bool(o, "telegramProxyAuto"),
            TelegramProxyDirect = Bool(o, "telegramProxyDirect"),
            TelegramProxyDirectOther = Bool(o, "telegramProxyDirectOther"),
            TelegramProxySocks = Bool(o, "telegramProxySocks"),
            TelegramProxySocksPort = Int(o, "telegramProxySocksPort"),
            TelegramProxyWorkerDomains = o.ContainsKey("telegramProxyWorkerDomains") ? (Str(o, "telegramProxyWorkerDomains") ?? string.Empty) : null,
            LearnDiscordVoice = Bool(o, "learnDiscordVoice"),
            LearnRobloxServers = Bool(o, "learnRobloxServers"),
            LearnArcRaidersServers = Bool(o, "learnArcRaidersServers"),
            LogsEnabled = Bool(o, "logsEnabled"),
        };

        if (HasExtendedSettingsPatch181(o))
            patch = ApplyExtendedSettingsPatch181(patch, o);

        if (HasSplitDnsSettingsPatch(o))
            patch = ApplySplitDnsSettingsPatch(patch, o);

        if (HasExtendedSettingsPatch114(o))
            patch = ApplyExtendedSettingsPatch114(patch, o);

        return patch;
    }

    private static bool HasExtendedSettingsPatch114(JsonObject o) =>
        o.ContainsKey("optimizeWinws")
        || o.ContainsKey("clearDiscordTune")
        || o.ContainsKey("tunnelServerDesync")
        || o.ContainsKey("tunnelServerDesyncRecipe")
        || o.ContainsKey("tunStack")
        || o.ContainsKey("tunnelIpv6")
        || o.ContainsKey("fakeIpInFullTunnel")
        || o.ContainsKey("killSwitchCard")
        || o.ContainsKey("telegramProxyLan")
        || o.ContainsKey("telegramProxyCfTimeout")
        || o.ContainsKey("telegramProxyCfTls")
        || o.ContainsKey("modDns");

    // Изолируем поля 1.14+, чтобы на старых хостах 1.7.1–1.13.x базовый ParseSettingsPatch не падал.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModSettingsPatch ApplyExtendedSettingsPatch114(ModSettingsPatch patch, JsonObject o) => patch with
    {
        OptimizeWinws = Bool(o, "optimizeWinws"),
        ClearDiscordTune = Bool(o, "clearDiscordTune"),
        TunnelServerDesync = Bool(o, "tunnelServerDesync"),
        TunnelServerDesyncRecipe = o.ContainsKey("tunnelServerDesyncRecipe") ? (Str(o, "tunnelServerDesyncRecipe") ?? string.Empty) : null,
        TunStack = Str(o, "tunStack"),
        TunnelIpv6 = Str(o, "tunnelIpv6"),
        FakeIpInFullTunnel = Bool(o, "fakeIpInFullTunnel"),
        KillSwitchCard = Bool(o, "killSwitchCard"),
        TelegramProxyLan = Bool(o, "telegramProxyLan"),
        TelegramProxyCfTimeout = Int(o, "telegramProxyCfTimeout"),
        TelegramProxyCfTls = Str(o, "telegramProxyCfTls"),
        ModDns = o.ContainsKey("modDns") ? (Str(o, "modDns") ?? string.Empty) : null,
    };

    private static bool HasSplitDnsSettingsPatch(JsonObject o) =>
        o.ContainsKey("dnsMode")
        || o.ContainsKey("dnsEngineInDesync")
        || o.ContainsKey("directDnsServer")
        || o.ContainsKey("tunnelDnsServer")
        || o.ContainsKey("desyncDnsVia")
        || o.ContainsKey("allowPlaintextTcpFallback")
        || o.ContainsKey("autoDesyncDirectDoh")
        || o.ContainsKey("useRouterForLocalZones")
        || o.ContainsKey("ignoreRouteDns");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModSettingsPatch ApplySplitDnsSettingsPatch(ModSettingsPatch patch, JsonObject o) => patch with
    {
        DnsMode = Str(o, "dnsMode"),
        DnsEngineInDesync = Bool(o, "dnsEngineInDesync"),
        DirectDnsServer = o.ContainsKey("directDnsServer") ? (Str(o, "directDnsServer") ?? string.Empty) : null,
        TunnelDnsServer = o.ContainsKey("tunnelDnsServer") ? (Str(o, "tunnelDnsServer") ?? string.Empty) : null,
        DesyncDnsVia = Str(o, "desyncDnsVia"),
        AllowPlaintextTcpFallback = Bool(o, "allowPlaintextTcpFallback"),
        AutoDesyncDirectDoh = Bool(o, "autoDesyncDirectDoh"),
        UseRouterForLocalZones = Bool(o, "useRouterForLocalZones"),
        IgnoreRouteDns = Bool(o, "ignoreRouteDns"),
    };

    private static bool HasExtendedSettingsPatch181(JsonObject o) =>
        o.ContainsKey("youtubeQuicUpgrade")
        || o.ContainsKey("tunnelBypassPrograms")
        || o.ContainsKey("addTunnelBypassPrograms")
        || o.ContainsKey("removeTunnelBypassPrograms")
        || o.ContainsKey("warpCard")
        || o.ContainsKey("localProxyCard")
        || o.ContainsKey("verifyTraffic")
        || o.ContainsKey("exitCheckSeconds")
        || o.ContainsKey("fullCheckMinutes")
        || o.ContainsKey("autoPickPerEntry")
        || o.ContainsKey("pingUrl")
        || o.ContainsKey("pingTimeoutSeconds")
        || o.ContainsKey("measureOnStart")
        || o.ContainsKey("refreshSubscriptionWhenNoLiveExits")
        || o.ContainsKey("serverMemoryDays")
        || o.ContainsKey("clearServerMemory")
        || o.ContainsKey("offerReportSend");

    // Изолируем поля 1.8.1+, чтобы JIT-компиляция ParseSettingsPatch на старых сборках
    // NetZapret 1.7.1–1.8.0 не падала с MissingMethodException при правке базовых настроек.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModSettingsPatch ApplyExtendedSettingsPatch181(ModSettingsPatch patch, JsonObject o) =>
        patch with
        {
            YoutubeQuicUpgrade = Bool(o, "youtubeQuicUpgrade"),
            TunnelBypassPrograms = o.ContainsKey("tunnelBypassPrograms") ? StrList(o, "tunnelBypassPrograms") : null,
            AddTunnelBypassPrograms = o.ContainsKey("addTunnelBypassPrograms") ? StrList(o, "addTunnelBypassPrograms") : null,
            RemoveTunnelBypassPrograms = o.ContainsKey("removeTunnelBypassPrograms") ? StrList(o, "removeTunnelBypassPrograms") : null,
            WarpCard = Bool(o, "warpCard"),
            LocalProxyCard = Bool(o, "localProxyCard"),
            VerifyTraffic = Bool(o, "verifyTraffic"),
            ExitCheckSeconds = Int(o, "exitCheckSeconds"),
            FullCheckMinutes = Int(o, "fullCheckMinutes"),
            AutoPickPerEntry = Int(o, "autoPickPerEntry"),
            PingUrl = o.ContainsKey("pingUrl") ? (Str(o, "pingUrl") ?? string.Empty) : null,
            PingTimeoutSeconds = Int(o, "pingTimeoutSeconds"),
            MeasureOnStart = Bool(o, "measureOnStart"),
            RefreshSubscriptionWhenNoLiveExits = Bool(o, "refreshSubscriptionWhenNoLiveExits"),
            ServerMemoryDays = Int(o, "serverMemoryDays"),
            ClearServerMemory = Bool(o, "clearServerMemory"),
            OfferReportSend = Bool(o, "offerReportSend"),
        };

    private static ModFakeSwapInfo? ParseFakeSwap(JsonObject? o)
    {
        if (o is null)
            return null;

        return new ModFakeSwapInfo(
            Str(o, "preset") ?? string.Empty,
            Str(o, "section") ?? string.Empty,
            Int(o, "slot") ?? 0,
            Str(o, "blob") ?? string.Empty);
    }

    private static ModAbaTestRequest ParseAbaRequest(JsonObject o)
    {
        var rules = new List<ModSetRuleRequest>();
        if (o["ruleChangesB"] is JsonArray rArr)
        {
            foreach (var item in rArr)
            {
                if (item is JsonObject ro)
                    rules.Add(ParseRuleRequest(ro));
            }
        }

        var services = new List<ModAbaServiceChange>();
        if (o["serviceChangesB"] is JsonArray sArr)
        {
            foreach (var item in sArr)
            {
                if (item is JsonObject so)
                {
                    var change = new ModAbaServiceChange(
                        Str(so, "serviceOrList") ?? string.Empty,
                        Str(so, "partName"),
                        Str(so, "mode") ?? string.Empty,
                        Str(so, "recipe"),
                        Str(so, "server"));
                    if (so.ContainsKey("dns"))
                        change = ApplyAbaServiceDns(change, Str(so, "dns") ?? string.Empty);
                    services.Add(change);
                }
            }
        }

        return new ModAbaTestRequest
        {
            Hypothesis = Str(o, "hypothesis") ?? "Проверка варианта B",
            Targets = StrList(o, "targets"),
            Repeats = Int(o, "repeats") ?? 1,
            ProbeMode = Str(o, "probeMode") ?? "auto",
            PinResolvedIps = Bool(o, "pinResolvedIps") != false,
            MeasureYoutube = Bool(o, "measureYoutube") == true,
            SettingsPatchB = o["settingsPatchB"] is JsonObject sp ? ParseSettingsPatch(sp) : null,
            RuleChangesB = rules,
            ServiceChangesB = services,
            WaitAfterRestartSeconds = Int(o, "waitAfterRestartSeconds") ?? 3,
        };
    }

    // -------------------------------------------------------------------------
    // Построение JSON-схем и ответов
    // -------------------------------------------------------------------------

    private static JsonObject ErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private static JsonObject ToolError(string message) => new()
    {
        ["content"] = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = message,
            },
        },
        ["isError"] = true,
    };

    private static JsonObject ToolDef(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema,
        ["annotations"] = BuildToolAnnotations(name),
    };

    private static JsonObject BuildToolAnnotations(string name)
    {
        bool readOnly = name is "get_status" or "get_settings" or "run_doctor" or "where"
            or "list_services" or "list_user_rules" or "check_route_conflicts" or "list_program_routes" or "list_own_lists"
            or "list_presets_and_recipes" or "list_servers_and_dns" or "get_logs" or "get_watch"
            or "get_network_snapshot" or "get_adapter_dns" or "get_hosts_and_pins" or "get_tg_proxy_status"
            or "list_mods" or "list_mod_actions" or "get_live_tunnel" or "inspect_dns"
            or "probe_site" or "probe_batch" or "probe_page_resources" or "run_blockcheck"
            or "check_dns" or "check_server" or "speed_test";

        bool openWorld = name is "probe_site" or "probe_batch" or "probe_page_resources" or "run_blockcheck"
            or "check_and_refresh_pins" or "check_dns" or "check_youtube" or "check_discord"
            or "check_server" or "pick_tunnel_server_desync" or "speed_test" or "fix_site"
            or "check_updates" or "aba_test" or "control_tg_proxy" or "send_support_report"
            or "invoke_mod_action";

        bool destructive = !readOnly && name is "remove_user_rule" or "remove_program_route" or "remove_own_list"
            or "update_settings" or "set_adapter_dns" or "manage_hosts_pins" or "restore_hosts_backup"
            or "set_mod_enabled" or "manage_server_pool" or "control_engines" or "manage_snapshots"
            or "manage_custom_dns" or "manage_tunnel_settings" or "send_support_report"
            or "invoke_mod_action";

        bool idempotent = readOnly || name is "set_user_rule" or "set_service_route" or "save_own_list"
            or "update_settings" or "set_adapter_dns" or "select_live_server" or "fix_route_order";

        return new JsonObject
        {
            ["readOnlyHint"] = readOnly,
            ["destructiveHint"] = destructive,
            ["idempotentHint"] = idempotent,
            ["openWorldHint"] = openWorld,
        };
    }

    private static JsonObject ResourceDef(string uri, string name, string description) => new()
    {
        ["uri"] = uri,
        ["name"] = name,
        ["description"] = description,
        ["mimeType"] = "application/json",
    };

    private static JsonObject PromptDef(string name, string description, params (string Name, string Desc, bool Required)[] args)
    {
        var arr = new JsonArray();
        foreach (var (n, d, req) in args)
        {
            arr.Add(new JsonObject
            {
                ["name"] = n,
                ["description"] = d,
                ["required"] = req,
            });
        }

        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["arguments"] = arr,
        };
    }

    private static JsonObject EmptySchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
    };

    private static JsonObject Schema(params (string Name, string Type, string Desc, bool Required)[] fields)
    {
        var props = new JsonObject();
        var req = new JsonArray();
        foreach (var (n, t, d, r) in fields)
        {
            props[n] = new JsonObject { ["type"] = t, ["description"] = d };
            if (r) req.Add(n);
        }

        var obj = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (req.Count > 0) obj["required"] = req;
        return obj;
    }

    private static JsonObject SchemaArray(string arrayName, string arrayDesc, bool arrayRequired, params (string Name, string Type, string Desc, bool Required)[] extra)
    {
        var obj = Schema(extra);
        var props = (JsonObject)obj["properties"]!;
        props[arrayName] = new JsonObject
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = arrayDesc,
        };
        if (arrayRequired)
        {
            var req = obj["required"] as JsonArray ?? new JsonArray();
            req.Add(arrayName);
            obj["required"] = req;
        }
        return obj;
    }

    private static JsonObject BuildProgramRouteSchema(bool isAdd)
    {
        var props = new JsonObject
        {
            ["program"] = new JsonObject { ["type"] = "string", ["description"] = "Имя файла программы (например, game.exe)" },
            ["autoFill"] = new JsonObject { ["type"] = "boolean", ["description"] = "Автопополнение доменов/IP из Наблюдения" },
            ["domainsMode"] = new JsonObject { ["type"] = "string", ["description"] = "Режим для доменов программы: proxy, desync, direct, off" },
            ["addressesMode"] = new JsonObject { ["type"] = "string", ["description"] = "Режим для IP-адресов программы: proxy, desync, direct, off" },
            ["domainsRecipe"] = new JsonObject { ["type"] = "string", ["description"] = "Рецепт десинка для доменов (при domainsMode=desync)" },
            ["domainsDns"] = new JsonObject { ["type"] = "string", ["description"] = "Точечный DNS для доменов программы: direct, tunnel, router, direct:<ip>, tunnel:<ip>, ИД профиля, или пустая строка / 'default' для сброса" },
            ["server"] = new JsonObject { ["type"] = "string", ["description"] = "Пул pool:<id> или тег сервера (при mode=proxy)" },
        };

        if (isAdd)
        {
            props["initialDomains"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Начальные домены программы" };
            props["initialAddresses"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Начальные IP/подсети программы" };
            props["position"] = new JsonObject { ["type"] = "string", ["description"] = "Позиция нового правила: top (в начало, по умолчанию) или bottom (в конец)" };
        }
        else
        {
            props["addDomains"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Домены для добавления" };
            props["removeDomains"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Домены для удаления" };
            props["addAddresses"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "IP/CIDR для добавления" };
            props["removeAddresses"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "IP/CIDR для удаления" };
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray("program"),
        };
    }

    private static JsonObject BuildOwnListSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Название своего списка (латиница/цифры/дефис)" },
            ["entries"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Домены и/или IP/CIDR" },
            ["replace"] = new JsonObject { ["type"] = "boolean", ["description"] = "Перезаписать список целиком (false — дописать к существующим)" },
            ["mode"] = new JsonObject { ["type"] = "string", ["description"] = "Режим маршрута: proxy, desync, direct, off" },
            ["recipe"] = new JsonObject { ["type"] = "string", ["description"] = "Рецепт десинка (при mode=desync)" },
            ["server"] = new JsonObject { ["type"] = "string", ["description"] = "Пул или тег сервера (при mode=proxy)" },
            ["dns"] = new JsonObject { ["type"] = "string", ["description"] = "Точечный DNS для правила списка: direct, tunnel, router, direct:<ip>, tunnel:<ip>, ИД профиля, или пустая строка / 'default' для сброса" },
            ["position"] = new JsonObject { ["type"] = "string", ["description"] = "Позиция нового правила списка: top (в начало, по умолчанию) или bottom (в конец)" },
        },
        ["required"] = new JsonArray("name", "entries"),
    };

    private static JsonObject BuildCheckDnsSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["surveyProviders"] = new JsonObject { ["type"] = "boolean", ["description"] = "Проверить доступность и задержку всех DNS-провайдеров (занимает ~5-10 с)" },
            ["checkRouter"] = new JsonObject { ["type"] = "boolean", ["description"] = "Проверить DNS роутера на подмену" },
            ["testHosts"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Список доменов (до 20) для проверки фактического разрешения, FakeIP и сопоставления со Split-DNS" },
            ["testActiveUpstreams"] = new JsonObject { ["type"] = "boolean", ["description"] = "Точечно замерить активные прямой и туннельный DoH/DoT-апстримы" },
            ["testLeakGuard"] = new JsonObject { ["type"] = "boolean", ["description"] = "Проверить блокировку открытого UDP:53 (безопасная проба к 8.8.8.8:53 и 1.1.1.1:53)" },
        },
    };

    private static JsonObject BuildPoolSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["action"] = new JsonObject { ["type"] = "string", ["description"] = "save, remove, exclude_server, include_server" },
            ["poolId"] = new JsonObject { ["type"] = "string", ["description"] = "ID пула (для обновления/удаления; для создания можно не указывать)" },
            ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Название пула (для action=save)" },
            ["servers"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Теги серверов в пуле" },
            ["preferredServer"] = new JsonObject { ["type"] = "string", ["description"] = "Закреплённый сервер в пуле" },
            ["clearPreferred"] = new JsonObject { ["type"] = "boolean", ["description"] = "Вернуть автоподбор внутри пула" },
            ["serverTag"] = new JsonObject { ["type"] = "string", ["description"] = "Тег сервера для exclude_server / include_server" },
        },
        ["required"] = new JsonArray("action"),
    };

    private static JsonObject BuildSettingsPatchSchema()
    {
        var p = new JsonObject
        {
            ["mode"] = new JsonObject { ["type"] = "string", ["description"] = "Selective, ProxyAll, ProxyStrict, DesyncOnly, Bypass" },
            ["desyncEnabled"] = new JsonObject { ["type"] = "boolean" },
            ["tunnelEnabled"] = new JsonObject { ["type"] = "boolean" },
            ["ignoreExclusions"] = new JsonObject { ["type"] = "boolean" },
            ["presetName"] = new JsonObject { ["type"] = "string", ["description"] = "Имя пресета winws2" },
            ["gameFilter"] = new JsonObject { ["type"] = "boolean", ["description"] = "Включить/выключить Game Filter" },
            ["optimizeWinws"] = new JsonObject { ["type"] = "boolean", ["description"] = "Автооптимизация командной строки winws2 (WinwsOptimizer)" },
            ["clearDiscordTune"] = new JsonObject { ["type"] = "boolean", ["description"] = "Сбросить надстройку автонастройки Discord" },
            ["captureWidth"] = new JsonObject { ["type"] = "string", ["description"] = "Preset, Sites или All" },
            ["setFakeSwap"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Подмена фейка: {preset, section, slot, blob}",
                ["properties"] = new JsonObject
                {
                    ["preset"] = new JsonObject { ["type"] = "string" },
                    ["section"] = new JsonObject { ["type"] = "string" },
                    ["slot"] = new JsonObject { ["type"] = "integer" },
                    ["blob"] = new JsonObject { ["type"] = "string" },
                },
            },
            ["clearFakeSwap"] = new JsonObject { ["type"] = "object", ["description"] = "Снять подмену фейка: {preset, section, slot}" },
            ["clearAllFakeSwaps"] = new JsonObject { ["type"] = "boolean" },
            ["youtubeNodes"] = new JsonObject { ["type"] = "boolean" },
            ["youtubeDoubled"] = new JsonObject { ["type"] = "boolean" },
            ["youtubeFarMs"] = new JsonObject { ["type"] = "integer" },
            ["youtubeDropQuic"] = new JsonObject { ["type"] = "boolean" },
            ["youtubeQuicUpgrade"] = new JsonObject { ["type"] = "boolean", ["description"] = "Скрывать заголовок Alt-Svc для YouTube, чтобы браузер не переключался обратно на QUIC" },
            ["clearYoutubeTune"] = new JsonObject { ["type"] = "boolean" },
            ["dnsVia"] = new JsonObject { ["type"] = "string", ["description"] = "Auto, Direct, Tunnel (устаревший синоним dnsMode)" },
            ["dnsMode"] = new JsonObject { ["type"] = "string", ["description"] = "Split, Tunnel, Direct" },
            ["dnsEngineInDesync"] = new JsonObject { ["type"] = "boolean", ["description"] = "Включать DNS-движок NetZapret (TUN + DoH) в режиме Десинк" },
            ["dnsServer"] = new JsonObject { ["type"] = "string", ["description"] = "IP-адрес основного DoH-сервера" },
            ["directDnsServer"] = new JsonObject { ["type"] = "string", ["description"] = "IP-адрес прямого DNS в Split-DNS (или пустая строка)" },
            ["tunnelDnsServer"] = new JsonObject { ["type"] = "string", ["description"] = "IP-адрес туннельного DNS в Split-DNS (или пустая строка)" },
            ["desyncDnsVia"] = new JsonObject { ["type"] = "string", ["description"] = "Direct или Tunnel — путь DNS для категории desync в Split-DNS" },
            ["allowPlaintextTcpFallback"] = new JsonObject { ["type"] = "boolean", ["description"] = "Разрешить откат на открытый TCP:53 (по умолчанию false)" },
            ["autoDesyncDirectDoh"] = new JsonObject { ["type"] = "boolean", ["description"] = "Авто-десинк SNI прямого зарубежного DoH в winws2" },
            ["useRouterForLocalZones"] = new JsonObject { ["type"] = "boolean", ["description"] = "Отправлять локальные зоны (.lan/.local) в роутер LAN" },
            ["ignoreRouteDns"] = new JsonObject { ["type"] = "boolean", ["description"] = "Игнорировать персональные настройки dns: в правилах маршрутов (не выключай без явного согласия пользователя)" },
            ["spareDnsServer"] = new JsonObject { ["type"] = "string" },
            ["dnsAuto"] = new JsonObject { ["type"] = "boolean" },
            ["dnsCrypt"] = new JsonObject { ["type"] = "string", ["description"] = "dnscrypt, anonymized, odoh или пустая строка для выключения" },
            ["modDns"] = new JsonObject { ["type"] = "string", ["description"] = "DNS-резолвер от активного мода (modId:resolverId из list_servers_and_dns или пустая строка для сброса)" },
            ["useRouterDns"] = new JsonObject { ["type"] = "boolean" },
            ["routerDnsAddress"] = new JsonObject { ["type"] = "string" },
            ["dnsLeakGuard"] = new JsonObject { ["type"] = "boolean" },
            ["adapterDns"] = new JsonObject { ["type"] = "string", ["description"] = "DNS адаптеров Windows через AdapterDns.ApplyAsync: Keep, Automatic, Resolver" },
            ["autoRepin"] = new JsonObject { ["type"] = "boolean" },
            ["preferredServer"] = new JsonObject { ["type"] = "string", ["description"] = "Тег сервера VPN" },
            ["clearPreferredServer"] = new JsonObject { ["type"] = "boolean", ["description"] = "Вернуться на автоподбор" },
            ["tunnelBypassPrograms"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Полный список программ (*.exe), идущих мимо туннеля напрямую (пустой массив очищает список)" },
            ["addTunnelBypassPrograms"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Добавить программы (*.exe) в прямой обход туннеля" },
            ["removeTunnelBypassPrograms"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Убрать программы (*.exe) из прямого обхода туннеля" },
            ["warpCard"] = new JsonObject { ["type"] = "boolean", ["description"] = "Показывать карточку WARP в туннеле (false также выключает WARP)" },
            ["warpEnabled"] = new JsonObject { ["type"] = "boolean" },
            ["localProxyCard"] = new JsonObject { ["type"] = "boolean", ["description"] = "Показывать карточку локального прокси (false также выключает локальный прокси)" },
            ["bypassWhenTunnelDead"] = new JsonObject { ["type"] = "boolean" },
            ["killSwitchCard"] = new JsonObject { ["type"] = "boolean", ["description"] = "Показывать карточку Kill Switch (false также выключает Kill Switch)" },
            ["killSwitch"] = new JsonObject { ["type"] = "boolean" },
            ["foreignExitsOnly"] = new JsonObject { ["type"] = "boolean" },
            ["stableFirst"] = new JsonObject { ["type"] = "boolean" },
            ["hideVpnFromRussianApps"] = new JsonObject { ["type"] = "boolean" },
            ["replaceSilentServer"] = new JsonObject { ["type"] = "boolean" },
            ["verifyTraffic"] = new JsonObject { ["type"] = "boolean", ["description"] = "Проверять, что через выбранный сервер реально идёт трафик (проба в начале и сторожем)" },
            ["tlsFragment"] = new JsonObject { ["type"] = "string", ["description"] = "Фрагментация TLS до сервера: Off, Records или Packets" },
            ["tunnelServerDesync"] = new JsonObject { ["type"] = "boolean", ["description"] = "Пропускать TCP-подключения к серверам VPN через десинк winws2" },
            ["tunnelServerDesyncRecipe"] = new JsonObject { ["type"] = "string", ["description"] = "Рецепт десинка для серверов VPN (или пустая строка для multidisorder)" },
            ["tunStack"] = new JsonObject { ["type"] = "string", ["description"] = "Стек TUN-адаптера sing-box: Gvisor, Mixed или System" },
            ["tunnelIpv6"] = new JsonObject { ["type"] = "string", ["description"] = "IPv6 внутри туннеля: Auto, On или Off" },
            ["fakeIpInFullTunnel"] = new JsonObject { ["type"] = "boolean", ["description"] = "Выдавать FakeIP в режиме «Туннель» (false помогает играм вроде Photon/Unity и Albion Online)" },
            ["realityMlkem"] = new JsonObject { ["type"] = "boolean" },
            ["realityMlkemAuto"] = new JsonObject { ["type"] = "boolean" },
            ["fakeIpMemory"] = new JsonObject { ["type"] = "boolean", ["description"] = "Сохранять таблицу FakeIP в файле кэша между перезапусками sing-box" },
            ["selectiveRouting"] = new JsonObject { ["type"] = "boolean" },
            ["deadPoolToDefault"] = new JsonObject { ["type"] = "boolean" },
            ["exitCheckSeconds"] = new JsonObject { ["type"] = "integer", ["description"] = "Интервал сторожа активного сервера в секундах (0 — выключен, или 5..600)" },
            ["fullCheckMinutes"] = new JsonObject { ["type"] = "integer", ["description"] = "Интервал полной проверки серверов в минутах (1..1440)" },
            ["autoPickPerEntry"] = new JsonObject { ["type"] = "integer", ["description"] = "Сколько серверов с одинаковым входом проверять при автоподборе (0 — без ограничения, или 1..20)" },
            ["pingUrl"] = new JsonObject { ["type"] = "string", ["description"] = "URL проверки задержки серверов: cloudflare, google, microsoft, пустая строка (сброс на Cloudflare) или http(s)://..." },
            ["pingTimeoutSeconds"] = new JsonObject { ["type"] = "integer", ["description"] = "Таймаут одной проверки задержки сервера в секундах (1..30)" },
            ["measureOnStart"] = new JsonObject { ["type"] = "boolean", ["description"] = "Мерить серверы сразу при старте туннеля" },
            ["refreshSubscriptionWhenNoLiveExits"] = new JsonObject { ["type"] = "boolean", ["description"] = "Обновлять подписки автоматически, если не осталось живых серверов" },
            ["serverMemoryDays"] = new JsonObject { ["type"] = "integer", ["description"] = "Сколько дней помнить историю проверок серверов (0 — не запоминать, или 1..365)" },
            ["clearServerMemory"] = new JsonObject { ["type"] = "boolean", ["description"] = "Очистить сохранённую историю проверок серверов" },
            ["localProxyOn"] = new JsonObject { ["type"] = "boolean" },
            ["localProxyPort"] = new JsonObject { ["type"] = "integer" },
            ["localProxyLan"] = new JsonObject { ["type"] = "boolean" },
            ["localProxyPool"] = new JsonObject { ["type"] = "string" },
            ["hybridProxyOnly"] = new JsonObject { ["type"] = "boolean" },
            ["telegramProxy"] = new JsonObject { ["type"] = "boolean" },
            ["telegramProxyPort"] = new JsonObject { ["type"] = "integer" },
            ["telegramProxyLan"] = new JsonObject { ["type"] = "boolean", ["description"] = "Принимать подключения к TG Proxy из локальной сети (LAN)" },
            ["telegramProxyAlways"] = new JsonObject { ["type"] = "boolean" },
            ["telegramProxyAuto"] = new JsonObject { ["type"] = "boolean" },
            ["telegramProxyDirect"] = new JsonObject { ["type"] = "boolean" },
            ["telegramProxyDirectOther"] = new JsonObject { ["type"] = "boolean" },
            ["telegramProxyCfTimeout"] = new JsonObject { ["type"] = "integer", ["description"] = "Таймаут подключения TG Proxy к домену Cloudflare (2..30 с)" },
            ["telegramProxyCfTls"] = new JsonObject { ["type"] = "string", ["description"] = "Режим TLS ступеней Cloudflare в TG Proxy: Tls, HttpFallback или NoTls" },
            ["telegramProxySocks"] = new JsonObject { ["type"] = "boolean" },
            ["telegramProxySocksPort"] = new JsonObject { ["type"] = "integer" },
            ["telegramProxyWorkerDomains"] = new JsonObject { ["type"] = "string" },
            ["learnDiscordVoice"] = new JsonObject { ["type"] = "boolean" },
            ["learnRobloxServers"] = new JsonObject { ["type"] = "boolean" },
            ["learnArcRaidersServers"] = new JsonObject { ["type"] = "boolean" },
            ["logsEnabled"] = new JsonObject { ["type"] = "boolean" },
            ["offerReportSend"] = new JsonObject { ["type"] = "boolean", ["description"] = "Предлагать отправку диагностического отчёта при сбоях в окне" },
        };

        return new JsonObject { ["type"] = "object", ["properties"] = p };
    }

    private static JsonObject BuildTunnelSettingsToolSchema()
    {
        var p = new JsonObject
        {
            ["action"] = new JsonObject { ["type"] = "string", ["description"] = "get (прочитать настройки туннеля и заметки), update (изменить указанные поля), add_bypass_program (добавить *.exe в прямой обход), remove_bypass_program (убрать *.exe из обхода), clear_server_memory (очистить историю проверок серверов)" },
            ["program"] = new JsonObject { ["type"] = "string", ["description"] = "Для add_bypass_program / remove_bypass_program: имя файла программы (например, game.exe)" },
            ["programs"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Необязательный список программ (*.exe) для add_bypass_program / remove_bypass_program" },
            ["settings"] = new JsonObject { ["type"] = "object", ["description"] = "Необязательный вложенный объект с полями настроек туннеля для action=update (те же поля можно передавать прямо на верхнем уровне)" },
            ["preferredServer"] = new JsonObject { ["type"] = "string", ["description"] = "Закрепить конкретный сервер VPN по тегу" },
            ["clearPreferredServer"] = new JsonObject { ["type"] = "boolean", ["description"] = "Снять закрепление сервера и вернуться к автоподбору" },
            ["tunnelBypassPrograms"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Полностью заменить список программ (*.exe), идущих мимо туннеля (пустой массив очищает список)" },
            ["addTunnelBypassPrograms"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Добавить программы (*.exe) в обход туннеля" },
            ["removeTunnelBypassPrograms"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Убрать программы (*.exe) из обхода туннеля" },
            ["warpCard"] = new JsonObject { ["type"] = "boolean", ["description"] = "Показывать карточку WARP (false также выключает WARP)" },
            ["warpEnabled"] = new JsonObject { ["type"] = "boolean", ["description"] = "Включить/выключить WARP как запасной/основной выход" },
            ["localProxyCard"] = new JsonObject { ["type"] = "boolean", ["description"] = "Показывать карточку локального прокси (false также выключает локальный прокси)" },
            ["localProxyOn"] = new JsonObject { ["type"] = "boolean", ["description"] = "Включить/выключить локальный HTTP/SOCKS прокси" },
            ["localProxyPort"] = new JsonObject { ["type"] = "integer", ["description"] = "Порт локального прокси (1024..65535, не совпадает с портом TG Proxy)" },
            ["localProxyLan"] = new JsonObject { ["type"] = "boolean", ["description"] = "Принимать подключения к локальному прокси из локальной сети" },
            ["localProxyPool"] = new JsonObject { ["type"] = "string", ["description"] = "ID пула серверов для локального прокси (пустая строка — общий выход)" },
            ["hybridProxyOnly"] = new JsonObject { ["type"] = "boolean", ["description"] = "В «Гибриде» не поднимать системный TUN, работать только через локальный прокси" },
            ["bypassWhenTunnelDead"] = new JsonObject { ["type"] = "boolean", ["description"] = "При падении туннеля пускать трафик напрямую вместо блокировки" },
            ["killSwitchCard"] = new JsonObject { ["type"] = "boolean", ["description"] = "Показывать карточку Kill Switch (false также выключает Kill Switch)" },
            ["killSwitch"] = new JsonObject { ["type"] = "boolean", ["description"] = "Блокировать трафик, если туннель упал (только в полном «Туннеле»)" },
            ["foreignExitsOnly"] = new JsonObject { ["type"] = "boolean", ["description"] = "Использовать только зарубежные выходы VPN" },
            ["stableFirst"] = new JsonObject { ["type"] = "boolean", ["description"] = "При автоподборе предпочитать стабильные узлы с меньшим разбросом задержки" },
            ["hideVpnFromRussianApps"] = new JsonObject { ["type"] = "boolean", ["description"] = "Скрывать VPN от российских сервисов и приложений (напрямую мимо туннеля)" },
            ["replaceSilentServer"] = new JsonObject { ["type"] = "boolean", ["description"] = "Автоматически менять молчащий сервер при потере отдачи" },
            ["verifyTraffic"] = new JsonObject { ["type"] = "boolean", ["description"] = "Проверять, что через активный сервер реально проходит трафик" },
            ["tlsFragment"] = new JsonObject { ["type"] = "string", ["description"] = "Фрагментация TLS до сервера VPN: Off, Records или Packets" },
            ["tunnelServerDesync"] = new JsonObject { ["type"] = "boolean", ["description"] = "Десинк winws2 для TCP-подключений к заблокированным серверам VPN" },
            ["tunnelServerDesyncRecipe"] = new JsonObject { ["type"] = "string", ["description"] = "Рецепт десинка для серверов VPN (или пустая строка для multidisorder)" },
            ["tunStack"] = new JsonObject { ["type"] = "string", ["description"] = "Стек TUN-адаптера sing-box: Gvisor, Mixed или System" },
            ["tunnelIpv6"] = new JsonObject { ["type"] = "string", ["description"] = "Режим IPv6 внутри туннеля: Auto, On или Off" },
            ["fakeIpInFullTunnel"] = new JsonObject { ["type"] = "boolean", ["description"] = "Выдавать FakeIP в режиме «Туннель» (false для игр, конфликтующих с 198.18.x.x)" },
            ["realityMlkem"] = new JsonObject { ["type"] = "boolean", ["description"] = "Включить постквантовый обмен ключами ML-KEM для Reality" },
            ["realityMlkemAuto"] = new JsonObject { ["type"] = "boolean", ["description"] = "Автоматически включать ML-KEM для совместимых Reality-узлов" },
            ["fakeIpMemory"] = new JsonObject { ["type"] = "boolean", ["description"] = "Сохранять таблицу FakeIP в файле кэша между перезапусками sing-box" },
            ["selectiveRouting"] = new JsonObject { ["type"] = "boolean", ["description"] = "Включить пулы серверов (Selective Routing)" },
            ["deadPoolToDefault"] = new JsonObject { ["type"] = "boolean", ["description"] = "Перенаправлять мёртвый пул на основной выход VPN" },
            ["exitCheckSeconds"] = new JsonObject { ["type"] = "integer", ["description"] = "Интервал сторожа активного сервера в секундах (0 — выключен, или 5..600)" },
            ["fullCheckMinutes"] = new JsonObject { ["type"] = "integer", ["description"] = "Интервал полной проверки серверов в минутах (1..1440)" },
            ["autoPickPerEntry"] = new JsonObject { ["type"] = "integer", ["description"] = "Сколько серверов с одинаковым входом проверять при автоподборе (0 — без ограничения, 1..20)" },
            ["pingUrl"] = new JsonObject { ["type"] = "string", ["description"] = "URL проверки задержки серверов: cloudflare, google, microsoft, пустая строка (сброс на Cloudflare) или http(s)://..." },
            ["pingTimeoutSeconds"] = new JsonObject { ["type"] = "integer", ["description"] = "Таймаут проверки задержки сервера в секундах (1..30)" },
            ["measureOnStart"] = new JsonObject { ["type"] = "boolean", ["description"] = "Мерить серверы сразу при старте туннеля" },
            ["refreshSubscriptionWhenNoLiveExits"] = new JsonObject { ["type"] = "boolean", ["description"] = "Автоматически обновлять подписки, если не осталось живых серверов" },
            ["serverMemoryDays"] = new JsonObject { ["type"] = "integer", ["description"] = "Сколько дней хранить память о проверках серверов (0 — выключено, 1..365)" },
            ["clearServerMemory"] = new JsonObject { ["type"] = "boolean", ["description"] = "Очистить сохранённую историю проверок серверов" },
        };

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = p,
            ["required"] = new JsonArray("action"),
        };
    }

    private static JsonObject BuildAbaSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["hypothesis"] = new JsonObject { ["type"] = "string", ["description"] = "Что проверяем на фазе B (например, 'Включить Game Filter' или 'Пресет Universal V13 YT FIX')" },
            ["targets"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Домены для сравнения (1..10)" },
            ["repeats"] = new JsonObject { ["type"] = "integer", ["description"] = "Число повторов пробы в каждой фазе (1..3, по умолчанию 1)" },
            ["probeMode"] = new JsonObject { ["type"] = "string", ["description"] = "auto, desync или tunnel" },
            ["pinResolvedIps"] = new JsonObject { ["type"] = "boolean", ["description"] = "Фиксировать IP из A1 на фазы B и A2 (по умолчанию true)" },
            ["measureYoutube"] = new JsonObject { ["type"] = "boolean", ["description"] = "Мерить узлы видео YouTube в каждой фазе" },
            ["waitAfterRestartSeconds"] = new JsonObject { ["type"] = "integer", ["description"] = "Пауза стабилизации после перезапуска (1..15 с, по умолчанию 3)" },
            ["settingsPatchB"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Любые поля из update_settings для временного применения на фазе B (presetName, gameFilter, optimizeWinws, captureWidth, setFakeSwap, tunnelServerDesync, tunStack, fakeIpInFullTunnel, dnsMode и др.)",
            },
            ["ruleChangesB"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] = "Временные правила для фазы B (массив объектов как в set_user_rule)",
                ["items"] = new JsonObject { ["type"] = "object" },
            },
            ["serviceChangesB"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] = "Временные маршруты частей сервисов для фазы B (массив объектов как в set_service_route)",
                ["items"] = new JsonObject { ["type"] = "object" },
            },
        },
        ["required"] = new JsonArray("hypothesis"),
    };

    private static JsonObject BuildBlockCheckSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["services"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Необязательный фильтр по именам сервисов каталога (если пусто — весь каталог)" },
            ["mode"] = new JsonObject { ["type"] = "string", ["description"] = "auto, direct, desync или tunnel" },
            ["maxHosts"] = new JsonObject { ["type"] = "integer", ["description"] = "Максимум доменов за прогон (1..150, по умолчанию 60)" },
            ["includeAllResults"] = new JsonObject { ["type"] = "boolean", ["description"] = "Включать ли также все открытые сайты (по умолчанию false — возвращаются сводка + проблемные)" },
        },
    };

    private static JsonObject BuildPinCheckSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["action"] = new JsonObject { ["type"] = "string", ["description"] = "check (проверить адреса текущих пинов), refresh (автозамена мёртвых пинов посредников), pick (подобрать пины через PinPicker)" },
            ["hosts"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Для action=pick: домены для подбора пина" },
            ["apply"] = new JsonObject { ["type"] = "boolean", ["description"] = "Для action=pick: сразу записать найденные пины в hosts" },
        },
        ["required"] = new JsonArray("action"),
    };

    private static JsonObject BuildHostsManageSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["action"] = new JsonObject { ["type"] = "string", ["description"] = "pin, unpin, enable_solution, disable_solution, enable_lines, disable_lines, remove_lines" },
            ["entries"] = new JsonObject { ["type"] = "object", ["description"] = "Для action=pin: объект вида {\"domain.com\": [\"1.2.3.4\"]} или {\"domain.com\": \"1.2.3.4\"}" },
            ["withDesync"] = new JsonObject { ["type"] = "boolean", ["description"] = "Для action=pin: пометить пин как требующий десинка (адреса самого сервиса)" },
            ["viaIntermediaryKey"] = new JsonObject { ["type"] = "string", ["description"] = "Для action=pin: ключ профиля посредника из get_hosts_and_pins (для 6-часовой автозамены)" },
            ["note"] = new JsonObject { ["type"] = "string", ["description"] = "Комментарий к записи" },
            ["names"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Для action=unpin: домены для снятия пина" },
            ["solutionId"] = new JsonObject { ["type"] = "string", ["description"] = "Для enable_solution/disable_solution: id или имя решения из get_hosts_and_pins" },
            ["lineNumbers"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" }, ["description"] = "Для enable_lines/disable_lines/remove_lines: номера строк hosts" },
        },
        ["required"] = new JsonArray("action"),
    };

    private static JsonObject BuildInvokeModActionSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["modId"] = new JsonObject { ["type"] = "string", ["description"] = "Идентификатор активного мода из list_mod_actions (например, adblock)" },
            ["actionId"] = new JsonObject { ["type"] = "string", ["description"] = "Идентификатор действия из list_mod_actions (например, check_domain, allow_domain)" },
            ["arguments"] = new JsonObject { ["type"] = "object", ["description"] = "Словарь аргументов действия (ключи из описания параметров в list_mod_actions)" },
        },
        ["required"] = new JsonArray("modId", "actionId"),
    };

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ParseHostIpMap(JsonObject? obj)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (obj is null)
            return map;

        foreach (var kv in obj)
        {
            if (kv.Value is JsonArray arr)
            {
                var list = arr.Where(x => x?.GetValueKind() == JsonValueKind.String).Select(x => x!.GetValue<string>()).ToList();
                if (list.Count > 0)
                    map[kv.Key] = list;
            }
            else if (kv.Value?.GetValueKind() == JsonValueKind.String)
            {
                map[kv.Key] = [kv.Value.GetValue<string>()];
            }
        }

        return map;
    }

    private static IReadOnlyList<int> IntList(JsonObject? o, string key)
    {
        if (o?[key] is not JsonArray arr)
            return [];

        var list = new List<int>(arr.Count);
        foreach (var item in arr)
        {
            if (item?.GetValueKind() == JsonValueKind.Number && item.AsValue().TryGetValue<int>(out var v))
                list.Add(v);
        }
        return list;
    }

    private static string? Str(JsonObject? o, string key) =>
        o?[key]?.GetValueKind() == JsonValueKind.String ? o[key]!.GetValue<string>() : null;

    private static bool? Bool(JsonObject? o, string key) =>
        o?[key]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? o[key]!.GetValue<bool>() : null;

    private static int? Int(JsonObject? o, string key) =>
        o?[key]?.GetValueKind() == JsonValueKind.Number && o[key]!.AsValue().TryGetValue<int>(out var v) ? v : null;

    private static IReadOnlyList<string> StrList(JsonObject? o, string key)
    {
        if (o?[key] is not JsonArray arr)
            return [];

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (item?.GetValueKind() == JsonValueKind.String)
                list.Add(item.GetValue<string>());
        }
        return list;
    }
}
