using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверяет постановку диагноза по совокупности проб.
/// </summary>
/// <remarks>
/// Сами пробы здесь не участвуют — они ходят в сеть, и результат их зависит
/// от того, что сегодня закрыто у оператора. Проверяется чистая часть: как из
/// четырёх исходов получается вывод «чем лечить». Каждый случай ниже взят из
/// настоящего прогона, и половина — из тех, где вывод был неверен.
/// </remarks>
public class BlockCheckTests
{
    private static ProbeOutcome Ok() => new() { Ok = true };

    // Started = true: в этих проверках неудачный исход означает «разговор
    // начался и умер», а не «соединение не поднялось». Различать их стало
    // нужно после замера 2026-09-16 — часть площадок отшивает четвёртое
    // подряд соединение с одного адреса, и несостоявшийся замер данных
    // нельзя выдавать за обрыв у сайта.
    private static ProbeOutcome No() => new() { Ok = false, Started = true, Detail = "нет ответа за 6 с" };

    private static ProbeOutcome Rst() => new() { Ok = false, Reset = true, Started = true, Detail = "соединение разорвано" };

    [Fact]
    public void Working_tls_means_open()
    {
        Assert.Equal(BlockKind.None, BlockCheck.Classify(Ok(), Ok(), Ok(), Ok()));
    }

    /// <summary>Рукопожатие само по себе больше не считается ответом.</summary>
    /// <remarks>
    /// Случай <c>steamcommunity.com</c>, ради которого проба данных и заведена:
    /// TCP встал, оба рукопожатия прошли, HTTP отвечает — а сайт не открывается,
    /// потому что поток умирает на четырнадцатой тысяче байт. Прежний
    /// классификатор называл это «доступен», и пользователь остался один
    /// на один с молчащим сайтом и бодрым отчётом.
    /// </remarks>
    [Fact]
    public void Handshake_without_data_is_a_stall()
    {
        Assert.Equal(BlockKind.Stall, BlockCheck.Classify(Ok(), Ok(), Ok(), No()));
    }

    /// <summary>В ячейке рукопожатия — версия, на которой сошлись.</summary>
    /// <remarks>
    /// Заменило прежнее «одной работающей версии достаточно». Тот случай —
    /// <c>instagram.com</c> и <c>facebook.com</c>, где не отвечает старый TLS,
    /// а новый работает, — теперь не может возникнуть вовсе: версии
    /// предлагаются обе сразу, одним рукопожатием, и сторона берёт свою.
    /// Проверять нечего там, где выбор делает не проба.
    /// </remarks>
    [Fact]
    public void The_cell_says_which_version_was_agreed()
    {
        Assert.Equal("1.3", (Report(BlockKind.None) with { Version = "1.3" }).DescribeTls());
        Assert.Equal("1.2", (Report(BlockKind.None) with { Version = "1.2" }).DescribeTls());

        // Не сошлись — в ячейке причина, а не выдуманная версия.
        Assert.Equal("RST", (Report(BlockKind.TlsDpi) with { Tls = Rst() }).DescribeTls());
    }

    /// <remarks>Почерк <c>twitter.com</c>: TCP встал, рукопожатие оборвали.</remarks>
    [Fact]
    public void Reset_during_handshake_is_dpi()
    {
        Assert.Equal(BlockKind.TlsDpi, BlockCheck.Classify(Ok(), Rst(), Ok(), No()));
    }

    /// <remarks>
    /// Тихое отбрасывание — <c>sndcdn.com</c>, <c>notion.so</c>. Обрыва нет,
    /// но и ответа нет, а TCP при этом жив: лечится тем же десинком.
    /// </remarks>
    [Fact]
    public void Silent_drop_after_tcp_is_dpi()
    {
        Assert.Equal(BlockKind.TlsDpi, BlockCheck.Classify(Ok(), No(), Ok(), No()));
    }

    /// <remarks>
    /// Прежде отвечало «закрыт полностью» — и это противоречило соседнему
    /// столбцу, где HTTP стоял «ок». Раз 80-й порт отвечает, маршрут до хоста
    /// жив, и закрыт именно 443.
    /// </remarks>
    [Fact]
    public void Dead_443_with_live_80_is_port_block()
    {
        Assert.Equal(BlockKind.HttpsPort, BlockCheck.Classify(No(), No(), Ok(), No()));
    }

    /// <remarks>Молчание по всем протоколам — <c>rutor.info</c>.</remarks>
    [Fact]
    public void Silence_everywhere_is_full_block()
    {
        Assert.Equal(BlockKind.Full, BlockCheck.Classify(No(), No(), No(), No()));
    }

    /// <summary>Десинк предлагается только там, где есть во что вмешиваться.</summary>
    /// <remarks>
    /// Ошибка, которая дороже прочих: посоветовать десинк там, где рукопожатия
    /// не происходит, значит отправить человека крутить пресет впустую.
    /// </remarks>
    [Theory]
    [InlineData(BlockKind.HttpsPort)]
    [InlineData(BlockKind.Full)]
    [InlineData(BlockKind.Sinkhole)]
    public void Blocks_without_handshake_are_cured_by_tunnel_only(BlockKind kind)
    {
        var report = Report(kind);

        Assert.Contains("VPN", report.Remedy());
        Assert.DoesNotContain("десинк", report.Remedy());
    }

    /// <summary>Обрыв потока — сначала другой рецепт, и лишь потом туннель.</summary>
    /// <remarks>
    /// Сперва здесь стояло «только VPN», и рассуждение казалось верным: секция
    /// пресета трогает лишь рукопожатие, а обрыв случается много позже.
    /// Опровергнуто замером — <c>skinsrestorer.net</c> рвался на 13 505 байтах
    /// из 154 921 и вылечился рецептом на ClientHello.
    ///
    /// Объясняется тем, что DPI разбирает соединение на рукопожатии, а убивает
    /// поток позже: сорвав опознание в начале, отменяешь и то, что должно было
    /// случиться потом. Совет «только VPN» уводил от рабочего решения.
    /// </remarks>
    [Fact]
    public void A_stall_is_worth_another_desync_recipe_before_the_tunnel()
    {
        var remedy = Report(BlockKind.Stall).Remedy();

        Assert.Contains("десинк", remedy);
        Assert.Contains("VPN", remedy);
    }

    /// <summary>Отказ резолвера лечится резолвером, а не маршрутом.</summary>
    /// <remarks>
    /// Совет должен быть один. Пока здесь стояло «VPN либо свой DNS», раздел
    /// «Стоит изменить» предлагал сменить маршрут, а итог — сменить резолвер;
    /// человеку оставалось гадать, что из двух.
    /// </remarks>
    [Fact]
    public void Resolver_failure_is_cured_by_resolver()
    {
        var remedy = Report(BlockKind.Dns).Remedy();

        Assert.Contains("DNS", remedy);
        Assert.DoesNotContain("VPN", remedy);
        Assert.DoesNotContain("десинк", remedy);
    }

    /// <remarks>
    /// <c>akamai.net</c> и <c>cloudfront.net</c> записи A не имеют и не имели:
    /// работают только их поддомены. Это свойство домена, а не блокировка,
    /// и в советах ему делать нечего.
    /// </remarks>
    [Fact]
    public void Name_without_address_is_not_actionable()
    {
        Assert.False(Report(BlockKind.NoAddress).Actionable);
        Assert.False(Report(BlockKind.None).Actionable);
    }

    [Theory]
    [InlineData(BlockKind.TlsDpi)]
    [InlineData(BlockKind.Stall)]
    [InlineData(BlockKind.HttpsPort)]
    [InlineData(BlockKind.Full)]
    [InlineData(BlockKind.Dns)]
    [InlineData(BlockKind.Sinkhole)]
    public void Real_blocks_are_actionable(BlockKind kind)
    {
        Assert.True(Report(kind).Actionable);
    }

    /// <summary>Отказ сайта по стране — не то же, что отказ канала.</summary>
    /// <remarks>
    /// Случай ChatGPT. Десинк отрабатывал безупречно — рукопожатие за семь
    /// сотых секунды, — а Cloudflare с московского узла отвечал 403. Всё,
    /// что мы умеем мерить, говорило «доступен», и по своим меркам было право:
    /// работала связь, отказывал сайт. Десинк тут бессилен, он влияет на вид
    /// соединения для DPI, а решение принимает сайт, уже разобрав запрос.
    /// </remarks>
    [Fact]
    public void A_site_refusing_by_country_is_not_available()
    {
        var refused = new ProbeOutcome { Ok = true, Refused = true };

        Assert.Equal(BlockKind.GeoBlock, BlockCheck.Classify(Ok(), Ok(), Ok(), refused));
        Assert.Contains("VPN", Report(BlockKind.GeoBlock).Remedy());
        Assert.Contains("десинк не поможет", Report(BlockKind.GeoBlock).Remedy());
    }

    /// <summary>
    /// 403, который страну не назвал, — не отказ по стране.
    /// </summary>
    /// <remarks>
    /// Отчёт владельца 27.10: themoviedb.org «отказывает по стране», а в
    /// браузере открыт. 403 был проверкой на робота самого TMDB, без метки
    /// Cloudflare. Тексты ниже — ответы того же вечера, сняты curl.
    /// </remarks>
    [Theory]
    [InlineData("This service is not available in your region.", "This service is not available in your region")]
    [InlineData("You are blocked This request has been blocked. To comply with applicable export control and economic "
        + "sanctions laws, Miro takes measures to restrict access from countries and regions not falling under Miro's "
        + "Support Policy .", "restrict access from countries and regions")]
    [InlineData("{\"error\":{\"message\":\"Country, region, or territory not supported\",\"code\":\"unsupported_country_region_territory\"}}",
        "Country, region, or territory not supported")]
    [InlineData("Сервис недоступен в вашей стране.", "Сервис недоступен в вашей стране")]
    public void A_refusal_that_names_the_country_is_read_as_one(string text, string phrase)
    {
        var said = BlockCheck.RegionPhrase(text);

        Assert.NotNull(said);
        Assert.Contains(phrase, said);
        Assert.True(said!.Length <= 124);
    }

    [Theory]
    [InlineData("Just a moment... - The Movie Database (TMDb) Checking your browser... Please enable JavaScript and cookies to continue.")]
    [InlineData("HTTP not supported")]
    [InlineData("403 Forbidden nginx")]
    [InlineData("Страница недоступна")]
    [InlineData(null)]
    public void A_refusal_without_a_country_is_not_read_as_one(string? text)
    {
        Assert.Null(BlockCheck.RegionPhrase(text));
    }

    [Fact]
    public void A_bot_check_is_known_by_its_words_and_scripts_do_not_count()
    {
        // Страница TMDB: в скрипте «cookies blocked», у x.ai — challenge-platform.
        // Решает то, что видно на странице.
        var tmdb = BlockCheck.VisibleText(
            "<html><head><title>Just a moment... - The Movie Database (TMDb)</title></head><body>"
            + "<p>Checking your browser...</p><script>// cookies blocked, or the client keeps changing address\n</script></body></html>");

        Assert.True(BlockCheck.LooksLikeBotCheck(tmdb));
        Assert.Null(BlockCheck.RegionPhrase(tmdb));
        Assert.DoesNotContain("cookies blocked", tmdb);

        var xai = BlockCheck.VisibleText(
            "<body>This service is not available in your region.<script>a.src='/cdn-cgi/challenge-platform/scripts/jsd/main.js'</script></body>");

        Assert.Equal("This service is not available in your region.", xai);
        Assert.False(BlockCheck.LooksLikeBotCheck(xai));
    }

    /// <summary>
    /// Проверка на робота ddosfilter перед lolz.team узнаётся в обоих видах.
    /// </summary>
    /// <remarks>
    /// 05.11: пробе — капча altcha на 1330 Б, браузеру — заглушка на 370 Б со скриптом
    /// <c>/_dfjs/b.js</c>, который замерзал на 16 092 Б. Разметка — ответы того дня, сжаты.
    /// </remarks>
    [Fact]
    public void A_ddosfilter_wall_is_known_in_both_forms()
    {
        var captcha = BlockCheck.VisibleText(
            "<html><head><title>Проверка безопасности</title><script src=\"https://cdn.jsdelivr.net/gh/altcha-org/altcha/dist/altcha.min.js\" "
            + "type=\"module\"></script></head><body><div class=\"title\">🤖🛡️ Проверка безопасности.</div><div class=\"subtitle\">"
            + "Подтвердите, что вы человек и мы вас сразу пропустим! 🚀</div><altcha-widget id=\"captcha\" challengeurl=\"/_dfh/captask\">"
            + "</altcha-widget></body></html>");

        const string stub = "<html><head><link rel=\"icon\" href=\"data:,\"></head><body><script type=\"text/javascript\" "
            + "src=\"/_dfjs/b.js\"></script><script>document.addEventListener('DOMContentLoaded',() => {main(\"a\", \"b\", \"c\");});"
            + "</script><noscript>Please enable JavaScript and cookies</noscript></body></html>";

        Assert.True(BlockCheck.LooksLikeBotCheck(captcha));
        Assert.True(BlockCheck.LooksLikeBotCheck(BlockCheck.VisibleText(stub)));

        // Скрипт заглушки — своей зоны: его проба и докачивает.
        Assert.Equal(["/_dfjs/b.js"], PageAssets.SameSite("lolz.team", stub));
    }

    /// <summary>Одностраничное приложение без JavaScript — не проверка на робота.</summary>
    [Theory]
    [InlineData("<noscript>You need to enable JavaScript to run this app.</noscript><div id=\"root\"></div>")]
    [InlineData("<h1>Добро пожаловать</h1><p>Безопасность ваших данных — наш приоритет.</p>")]
    public void An_ordinary_small_page_is_not_a_wall(string html)
    {
        Assert.False(BlockCheck.LooksLikeBotCheck(BlockCheck.VisibleText(html)));
    }

    /// <summary>
    /// За проверкой на робота сайт не «доступен»: подбор маршрута по такому замеру не судит.
    /// </summary>
    [Fact]
    public void Behind_a_wall_the_site_is_not_called_open()
    {
        var wall = Report(BlockKind.None) with
        {
            Data = new ProbeOutcome { Ok = true, BotWall = true, Detail = "вместо сайта — проверка на робота, 1330 Б" },
        };

        Assert.False(wall.Opens);
        Assert.True(wall.BehindBotWall);
        Assert.Equal("за проверкой на робота", wall.Describe());
        Assert.Equal(Reach.Unknown, wall.Reach);
        Assert.Equal("проверка на робота", wall.Brief());
        Assert.Contains("1330", wall.Why);
        Assert.Contains("браузере", wall.Remedy());

        var open = Report(BlockKind.None);

        Assert.True(open.Opens);
        Assert.False(open.BehindBotWall);
        Assert.Equal("доступен", open.Describe());
    }

    [Fact]
    public void A_bare_refusal_is_its_own_verdict()
    {
        var forbidden = new ProbeOutcome { Ok = true, Forbidden = true };

        Assert.Equal(BlockKind.Forbidden, BlockCheck.Classify(Ok(), Ok(), Ok(), forbidden));
        Assert.Contains("браузере", Report(BlockKind.Forbidden).Remedy());
        Assert.True(Report(BlockKind.Forbidden).Actionable);
    }

    /// <summary>Оборванный CNAME лечится подстановкой адреса, а не маршрутом.</summary>
    /// <remarks>
    /// Случай <c>tr.rbxcdn.com</c>: Roblox отдаёт по нему ссылки на превью,
    /// а имя — CNAME на <c>trns1.rbxcdn.com</c>, у которого записи A нет
    /// ни у одного резолвера. Прежде это попадало в «нет адреса — лечить
    /// нечего», хотя картинки у людей не грузились.
    /// </remarks>
    [Fact]
    public void Broken_cname_needs_an_address_not_a_route()
    {
        var remedy = Report(BlockKind.BrokenCname).Remedy();

        Assert.Contains("адрес", remedy);
        Assert.DoesNotContain("VPN", remedy);
        Assert.DoesNotContain("десинк", remedy);
        Assert.True(Report(BlockKind.BrokenCname).Actionable);
    }

    /// <summary>Ответ-заглушка узнаётся по адресу.</summary>
    /// <remarks>
    /// Случай <c>image.tmdb.org</c>: сеть доставки отшивает регион, отдавая
    /// петлю. Стучаться туда и объявлять хост закрытым — значит назвать
    /// чужой отказ своим.
    /// </remarks>
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.5.5.5", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("95.100.176.225", false)]
    [InlineData("1.1.1.1", false)]
    public void Stub_addresses_are_recognised(string address, bool expected)
    {
        Assert.Equal(expected, BlockCheck.IsStub(System.Net.IPAddress.Parse(address)));
    }

    /// <summary>Внутри туннеля DPI не при чём.</summary>
    /// <remarks>
    /// <para>
    /// DPI видит шифрованный поток к серверу подписки и не знает, какое имя
    /// внутри. Значит рукопожатие оборвал не он, а туннель: не дотянулся,
    /// отказал по своим причинам либо вышел там, где хост закрыт.
    /// </para>
    /// <para>
    /// В живом отчёте таких строк оказалось шесть из девяти. Всем им
    /// предлагался десинк — вмешательство в рукопожатие, которого DPI
    /// не видел.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(BlockKind.TlsDpi)]
    [InlineData(BlockKind.Stall)]
    [InlineData(BlockKind.Full)]
    [InlineData(BlockKind.HttpsPort)]
    public void Failures_inside_the_tunnel_are_not_blamed_on_dpi(BlockKind direct)
    {
        var (tcp, tls, http, data) = Outcomes(direct);

        Assert.Equal(direct, BlockCheck.Classify(tcp, tls, http, data));
        Assert.Equal(
            BlockKind.TunnelFailed,
            BlockCheck.Classify(tcp, tls, http, data, throughTunnel: true));
    }

    /// <summary>Отказ сайта туннель не переименовывает.</summary>
    /// <remarks>
    /// 403 приходит от самого сайта и через туннель означает ровно то же:
    /// он отказал. Списать это на трубу значило бы потерять единственный
    /// вердикт, который честно указывает на страну.
    /// </remarks>
    [Fact]
    public void A_refusal_by_the_site_survives_the_tunnel()
    {
        var refused = new ProbeOutcome { Ok = true, Refused = true };

        Assert.Equal(
            BlockKind.GeoBlock,
            BlockCheck.Classify(Ok(), Ok(), Ok(), refused, throughTunnel: true));
    }

    [Fact]
    public void A_working_target_stays_working_through_the_tunnel()
    {
        Assert.Equal(
            BlockKind.None,
            BlockCheck.Classify(Ok(), Ok(), Ok(), Ok(), throughTunnel: true));
    }

    /// <summary>
    /// Отказ согласования через туннель — не вина туннеля.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отказ согласования приходит словами: сторона ответила, что нашей
    /// версии не даёт. Чтобы этот ответ до нас дошёл, туннель должен был
    /// доставить и запрос, и ответ, — то есть он как раз сработал.
    /// </para>
    /// <para>
    /// Прежде такое переименовывалось в «туннель не доставил» из соображения,
    /// что закрывшийся выход подписки выглядит так же. Соображение неверно:
    /// замер 2026-09-16 на четырёх видах поведения собеседника — принял
    /// и закрыл, подождал и закрыл, оборвал с RST, молчит — даёт IOException
    /// либо отмену по сроку, но ни разу не отказ согласования.
    /// </para>
    /// <para>
    /// В отчёте противоречие стояло двумя строками подряд: вердикт «туннель
    /// не доставил» и причина «сторона не согласовала TLS 1.3 — это её
    /// настройка, не фильтр». speedtest.net и nflxvideo.net числились
    /// мёртвыми, работая.
    /// </para>
    /// </remarks>
    [Fact]
    public void A_version_refusal_through_the_tunnel_is_not_the_tunnels_fault()
    {
        var refused = new ProbeOutcome { Ok = false, Unsupported = true };

        Assert.Equal(
            BlockKind.Handshake,
            BlockCheck.Classify(Ok(), refused, No(), No(), throughTunnel: true));
    }

    /// <summary>Молчание и обрыв через туннель по-прежнему его вина.</summary>
    [Theory]
    [InlineData(BlockKind.TlsDpi)]
    [InlineData(BlockKind.Full)]
    [InlineData(BlockKind.HttpsPort)]
    [InlineData(BlockKind.Stall)]
    public void Silence_through_the_tunnel_still_blames_it(BlockKind kind)
    {
        var (tcp, tls, http, data) = Outcomes(kind);

        Assert.Equal(
            BlockKind.TunnelFailed,
            BlockCheck.Classify(tcp, tls, http, data, throughTunnel: true));
    }

    /// <summary>Совет по нему — про сервер, а не про рецепт.</summary>
    [Fact]
    public void A_tunnel_failure_points_at_the_server()
    {
        var remedy = Report(BlockKind.TunnelFailed).Remedy();

        Assert.Contains("сервер", remedy);
        Assert.DoesNotContain("DPI", Report(BlockKind.TunnelFailed).Describe());
        Assert.True(Report(BlockKind.TunnelFailed).Actionable);
    }

    /// <summary>Наборы исходов, дающие каждый вид без туннеля.</summary>
    private static (ProbeOutcome, ProbeOutcome, ProbeOutcome, ProbeOutcome) Outcomes(BlockKind kind) =>
        kind switch
        {
            BlockKind.TlsDpi => (Ok(), Rst(), Ok(), No()),
            BlockKind.Stall => (Ok(), Ok(), Ok(), No()),
            BlockKind.HttpsPort => (No(), No(), Ok(), No()),
            _ => (No(), No(), No(), No()),
        };

    /// <summary>Конец заголовков находится по пустой строке.</summary>
    /// <remarks>
    /// Нужно, чтобы отличить «тело пришло целиком» от «поток убили». Пока
    /// длина заголовков не вычиталась, полученное завышалось на их размер,
    /// и страница объявлялась дочитанной раньше, чем приходила.
    /// </remarks>
    [Fact]
    public void The_end_of_the_headers_is_found()
    {
        var response = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello");

        Assert.Equal(response.Length - 5, BlockCheck.HeaderLength(response, response.Length));
    }

    /// <remarks>
    /// Заголовки, не поместившиеся в первую порцию, дают ноль: полагаться
    /// на длину тела тогда нельзя, и признак завершения не применяется.
    /// </remarks>
    [Fact]
    public void Headers_split_across_reads_give_zero()
    {
        var partial = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n");

        Assert.Equal(0, BlockCheck.HeaderLength(partial, partial.Length));
    }

    /// <remarks>Пустое тело — тоже законченный ответ.</remarks>
    [Fact]
    public void A_response_without_a_body_still_ends()
    {
        var response = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\n\r\n");

        Assert.Equal(response.Length, BlockCheck.HeaderLength(response, response.Length));
    }

    /// <summary>У каждого исхода есть, что сказать человеку.</summary>
    /// <remarks>
    /// Перечислены все члены перечисления, а не выбранные: добавить вид
    /// блокировки и забыть его назвать — ровно та ошибка, из-за которой
    /// в отчёте появился бы пустой вердикт.
    /// </remarks>
    [Theory]
    [MemberData(nameof(AllKinds))]
    public void Every_kind_is_named(BlockKind kind)
    {
        var report = Report(kind);

        Assert.False(string.IsNullOrWhiteSpace(report.Describe()));
        Assert.False(string.IsNullOrWhiteSpace(report.Remedy()));
    }

    public static TheoryData<BlockKind> AllKinds
    {
        get
        {
            var data = new TheoryData<BlockKind>();

            foreach (BlockKind kind in Enum.GetValues<BlockKind>())
                data.Add(kind);

            return data;
        }
    }

    /// <summary>
    /// Короткий совет есть у каждого вида и умещается в строку итога.
    /// </summary>
    /// <remarks>
    /// Итог проверки перечисляет виды разом (08.11): длинный совет у каждого
    /// снова сложил бы стену текста. Отказ по стране — не десинк и короткий.
    /// </remarks>
    [Fact]
    public void Every_kind_has_a_short_remedy()
    {
        foreach (var kind in Enum.GetValues<BlockKind>())
        {
            var brief = Report(kind).RemedyBrief();

            Assert.False(string.IsNullOrWhiteSpace(brief), kind.ToString());
            Assert.True(brief.Length <= 40, $"{kind}: {brief}");
        }

        Assert.Contains("VPN", Report(BlockKind.GeoBlock).RemedyBrief());
        Assert.DoesNotContain("десинк", Report(BlockKind.GeoBlock).RemedyBrief());
        Assert.Contains("пин", (Report(BlockKind.GeoBlock) with { PinFirst = true }).RemedyBrief());
    }

    private static TargetReport Report(BlockKind kind) => new()
    {
        Host = "example.org",
        Tcp = Ok(),
        Tls = Ok(),
        Http = Ok(),
        Data = Ok(),
        Kind = kind,
    };

    /// <summary>
    /// Правило ведёт в туннель, а замер пошёл мимо — это надо называть.
    /// </summary>
    /// <remarks>
    /// Прежде вердикт про туннель ставился по ответу движка правил, и никто
    /// не проверял, что соединение вправду туда ушло. Расходятся они легко:
    /// пин в hosts бьёт любой резолв, правило может быть перекрыто более
    /// ранним, а в ветке с честным резолвером проба берёт настоящие адреса
    /// в обход fakeip. Во всех трёх случаях измерялся прямой путь,
    /// а подписывалось это «туннель не доставил».
    /// </remarks>
    [Fact]
    public void A_rule_that_promised_the_tunnel_but_went_direct_is_named()
    {
        var missed = Report(BlockKind.Full) with { ExpectedTunnel = true, Tunnelled = false };

        Assert.True(missed.TunnelMissed);
    }

    /// <summary>Совпали намерение и дело — говорить не о чем.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Nothing_is_claimed_when_the_path_matches_the_rule(bool expected, bool tunnelled)
    {
        var report = Report(BlockKind.Full) with { ExpectedTunnel = expected, Tunnelled = tunnelled };

        Assert.False(report.TunnelMissed);
    }

    /// <summary>
    /// Fakeip — единственный признак туннеля, видный снаружи.
    /// </summary>
    /// <remarks>
    /// Проба опирается на него, решая, через что прошёл замер. Настоящий
    /// адрес означает прямой путь, какое бы правило на имя ни стояло.
    /// </remarks>
    [Theory]
    [InlineData("198.18.0.1", true)]
    [InlineData("198.19.255.254", true)]
    [InlineData("142.250.74.14", false)]
    [InlineData("127.0.0.1", false)]
    public void Only_a_fakeip_address_means_the_tunnel(string address, bool expected)
    {
        Assert.Equal(expected, TunnelHealth.IsFakeIp(System.Net.IPAddress.Parse(address)));
    }

    /// <summary>
    /// Подменный адрес без туннеля на машине — от роутера, и совет — про роутер.
    /// </summary>
    /// <remarks>
    /// Обсуждение #8: Podkop на роутере, на ПК ни одного VPN-клиента, а проверка
    /// советовала закрыть VPN-клиент.
    /// </remarks>
    [Fact]
    public void A_fakeip_with_no_tunnel_on_the_machine_comes_from_the_router()
    {
        Assert.Equal(BlockKind.RouterFakeIp, BlockCheck.FakeIpSource([]));
        Assert.Equal(BlockKind.ForeignFakeIp,
            BlockCheck.FakeIpSource([new NetZapret.Core.Diagnostics.OtherTunnel("Happ", "sing-tun Tunnel")]));

        var remedy = Report(BlockKind.RouterFakeIp).Remedy();

        Assert.Contains("роутер", remedy);
        Assert.DoesNotContain("VPN-клиент", remedy);
        Assert.True(Report(BlockKind.RouterFakeIp).Actionable);
    }

    private static HelloResult Hello(HelloAnswer answer, string detail = "") => new(answer, detail, TimeSpan.FromMilliseconds(50));

    /// <summary>
    /// «DPI по TLS» делится пробой с чужим именем на тот же адрес (вики zapret.moe,
    /// «Инспекторы ТСПУ», 27.10): режут имя, пропускают только разрешённые или режут адрес.
    /// </summary>
    [Fact]
    public void A_foreign_name_tells_a_name_block_from_an_address_block()
    {
        // С чужим именем ответил ServerHello или alert — дошло: режут своё имя.
        Assert.Equal(BlockKind.TlsDpi, BlockCheck.ByNames(Hello(HelloAnswer.Accepted), null).Kind);
        Assert.Equal(BlockKind.TlsDpi, BlockCheck.ByNames(Hello(HelloAnswer.Refused, "unrecognized_name"), null).Kind);

        // С нейтральным молчит, с разрешённым отвечает — белый список подсети.
        Assert.Equal(BlockKind.TlsWhiteOnly,
            BlockCheck.ByNames(Hello(HelloAnswer.Silence, "ответа нет"), Hello(HelloAnswer.Accepted)).Kind);

        // Ни с каким — режут адрес.
        Assert.Equal(BlockKind.TlsByAddress,
            BlockCheck.ByNames(Hello(HelloAnswer.Silence, "ответа нет"), Hello(HelloAnswer.Reset, "сброшено")).Kind);
    }

    /// <summary>
    /// Имя с одним частным адресом — не провал туннеля: zapret.moe 27.10 — запись A 192.168.0.1.
    /// </summary>
    [Theory]
    [InlineData(new[] { "192.168.0.1" }, "192.168.0.1")]
    [InlineData(new[] { "10.0.0.5", "127.0.0.1" }, "10.0.0.5")]
    [InlineData(new[] { "192.168.0.1", "104.26.0.147" }, null)]
    [InlineData(new[] { "104.26.0.147" }, null)]
    [InlineData(new string[0], null)]
    public void A_name_with_only_a_home_address_is_named_so(string[] addresses, string? expected)
    {
        Assert.Equal(expected, BlockCheck.PrivateOnly(addresses));
    }

    /// <summary>
    /// Чужой сертификат — не «доступен»: elevenlabs.io 27.10, пин на прокси с сертификатом instaposts.halahala.ru.
    /// </summary>
    [Fact]
    public void A_foreign_certificate_is_not_an_open_site()
    {
        var foreign = new DnsSpoofResult
        {
            Verdict = DnsVerdict.ForeignCertificate,
            Detail = "по адресу отвечает не «elevenlabs.io», а «instaposts.halahala.ru»",
        };

        var (kind, tcp) = BlockCheck.WithSpoof(BlockKind.None, Ok(), foreign);

        Assert.Equal(BlockKind.Dns, kind);
        Assert.Contains("instaposts.halahala.ru", tcp.Detail);
        Assert.Contains("пин", Report(BlockKind.Dns).Remedy());

        // Чистый сертификат и уже закрытое имя — как были.
        Assert.Equal(BlockKind.None, BlockCheck.WithSpoof(BlockKind.None, Ok(), DnsSpoofResult.Clean).Kind);
        Assert.Equal(BlockKind.TlsDpi, BlockCheck.WithSpoof(BlockKind.TlsDpi, Ok(), foreign).Kind);
    }

    /// <summary>
    /// Одно молчание нейтрального имени белым списком не считается: после ответа
    /// на разрешённое оно спрашивается ещё раз (obsidian.md, 27.10 22:20).
    /// </summary>
    [Fact]
    public async Task A_single_silence_of_the_neutral_name_is_asked_again()
    {
        async Task<(BlockKind Kind, List<string> Asked)> Run(params HelloAnswer[] answers)
        {
            var asked = new List<string>();
            var next = new Queue<HelloAnswer>(answers);

            var (kind, _) = await BlockCheck.AskNamesAsync(name =>
            {
                asked.Add(name);
                return Task.FromResult(Hello(next.Dequeue(), "ответа нет"));
            });

            return (kind, asked);
        }

        var transient = await Run(HelloAnswer.Silence, HelloAnswer.Accepted, HelloAnswer.Accepted);

        Assert.Equal(BlockKind.TlsDpi, transient.Kind);
        Assert.Equal([BlockCheck.NameProbeNeutral, BlockCheck.NameProbeAllowed, BlockCheck.NameProbeNeutral], transient.Asked);

        var white = await Run(HelloAnswer.Silence, HelloAnswer.Accepted, HelloAnswer.Silence);

        Assert.Equal(BlockKind.TlsWhiteOnly, white.Kind);

        // Без ответа на разрешённое повтора нет: адрес молчит на оба.
        var address = await Run(HelloAnswer.Silence, HelloAnswer.Silence);

        Assert.Equal(BlockKind.TlsByAddress, address.Kind);
        Assert.Equal(2, address.Asked.Count);

        // Нейтральное ответило с первого раза — разрешённое не спрашивается.
        var name = await Run(HelloAnswer.Accepted);

        Assert.Equal(BlockKind.TlsDpi, name.Kind);
        Assert.Single(name.Asked);
    }

    /// <summary>
    /// Закрытие без слова по адресу не судит: так закрывает и сервер, не знающий
    /// имени (вики: «сервер сам отвергает чужое имя»).
    /// </summary>
    [Fact]
    public void A_silent_close_is_not_taken_for_an_address_block()
    {
        var (kind, said) = BlockCheck.ByNames(
            Hello(HelloAnswer.Silence, BrowserHello.ClosedSilently), Hello(HelloAnswer.Silence, BrowserHello.ClosedSilently));

        Assert.Equal(BlockKind.TlsDpi, kind);
        Assert.Contains("закрывает молча", said);
    }

    [Fact]
    public void The_new_tls_verdicts_say_what_heals_them()
    {
        Assert.Contains("4pda", Report(BlockKind.TlsWhiteOnly).Remedy());
        Assert.Contains("десинк по имени не поможет", Report(BlockKind.TlsByAddress).Remedy());
        Assert.NotEqual("нет адреса у имени", Report(BlockKind.TlsWhiteOnly).Describe());
        Assert.NotEqual("нет адреса у имени", Report(BlockKind.TlsByAddress).Describe());
    }

    [Theory]
    [InlineData("h3=\":443\"; ma=86400", true)]
    [InlineData("h3-29=\":443\", h3=\":443\"; ma=2592000", true)]
    [InlineData("h3-29=\":443\"; ma=86400", false)]
    [InlineData("clear", false)]
    [InlineData(null, false)]
    public void Http3_is_offered_only_by_a_final_h3_entry(string? altSvc, bool offered) =>
        Assert.Equal(offered, BlockCheck.OffersHttp3(altSvc));

    [Theory]
    [InlineData("store.akamai.steamstatic.com", "/public/shared/css/motiva_sans.css")]
    [InlineData("community.akamai.steamstatic.com", "/public/shared/css/motiva_sans.css")]
    [InlineData("store.fastly.steamstatic.com", "/public/shared/css/motiva_sans.css")]
    [InlineData("community.fastly.steamstatic.com", "/public/shared/css/motiva_sans.css")]
    [InlineData("shared.akamai.steamstatic.com", "/")]
    [InlineData("example.com", "/")]
    public void Steam_cdn_roots_use_real_asset_path_instead_of_403_root(string host, string expectedPath) =>
        Assert.Equal(expectedPath, BlockCheck.DefaultProbePath(host));

    [Fact]
    public async Task PickWorkingAlternative_finds_live_ip_from_another_resolver_when_cloudflare_also_gives_dead_pool()
    {
        var dead = new HashSet<string>(StringComparer.Ordinal) { "2.21.173.32", "2.21.173.35" };

        var hit = await BlockCheck.PickWorkingAlternativeAsync(
            ["Cloudflare", "Google", "Quad9"],
            dead,
            (provider, _) => Task.FromResult<IReadOnlyList<string>>(provider switch
            {
                "Cloudflare" => ["2.21.89.73", "2.21.173.32"],
                "Google" => ["2.17.144.35", "2.17.144.42"],
                "Quad9" => ["2.18.64.218"],
                _ => [],
            }),
            (ip, _) => Task.FromResult(ip.StartsWith("2.17.", StringComparison.Ordinal)),
            CancellationToken.None);

        Assert.NotNull(hit);
        Assert.Equal("Google", hit!.Value.Provider);
        Assert.Equal("2.17.144.35", hit.Value.Address);
    }

    [Fact]
    public async Task PickWorkingAlternative_skips_stubs_private_and_fakeip_and_returns_null_when_all_dead()
    {
        var dead = new HashSet<string>(StringComparer.Ordinal) { "2.21.173.32" };
        var probed = new List<string>();

        var hit = await BlockCheck.PickWorkingAlternativeAsync(
            ["Google", "Cloudflare"],
            dead,
            (provider, _) => Task.FromResult<IReadOnlyList<string>>(provider switch
            {
                "Google" => ["127.0.0.1", "192.168.1.1", "198.18.0.5", "2.21.173.32"],
                "Cloudflare" => ["2.21.89.91"],
                _ => [],
            }),
            (ip, _) =>
            {
                lock (probed)
                    probed.Add(ip);
                return Task.FromResult(false);
            },
            CancellationToken.None);

        Assert.Null(hit);
        Assert.Equal(["2.21.89.91"], probed);
    }

    [Fact]
    public async Task PickWorkingAlternative_returns_without_waiting_for_hung_resolver()
    {
        var dead = new HashSet<string>(StringComparer.Ordinal) { "2.21.173.32" };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var hit = await BlockCheck.PickWorkingAlternativeAsync(
            ["Cloudflare", "Google"],
            dead,
            async (provider, ct) =>
            {
                if (provider == "Cloudflare")
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);

                return ["2.17.144.35"];
            },
            (ip, _) => Task.FromResult(ip == "2.17.144.35"),
            cts.Token);

        Assert.NotNull(hit);
        Assert.Equal("Google", hit!.Value.Provider);
        Assert.Equal("2.17.144.35", hit.Value.Address);
    }

    [Fact]
    public void PickAlternateAddresses_prefers_different_slash24_and_skips_silent_and_fakeip()
    {
        var all = new[]
        {
            System.Net.IPAddress.Parse("162.159.128.233"),
            System.Net.IPAddress.Parse("162.159.128.234"),
            System.Net.IPAddress.Parse("198.18.0.15"),
            System.Net.IPAddress.Parse("162.159.135.232"),
            System.Net.IPAddress.Parse("162.159.137.232"),
            System.Net.IPAddress.Parse("162.159.138.232"),
        };

        var silent = new HashSet<string>(StringComparer.Ordinal) { "162.159.135.232" };
        var picked = BlockCheck.PickAlternateAddresses(all, all[0], silent, maxCount: 2);

        Assert.Equal(2, picked.Count);
        Assert.Equal("162.159.137.232", picked[0].ToString());
        Assert.Equal("162.159.138.232", picked[1].ToString());
    }

    [Fact]
    public async Task BlockCheckSession_caches_name_probes_per_ip_across_concurrent_calls()
    {
        var session = new BlockCheck.Session();
        var ip = System.Net.IPAddress.Parse("104.26.1.147");
        int calls = 0;

        async Task<(BlockKind, string)> RunOnce() =>
            await session.NamesForAsync(ip, async _ =>
            {
                Interlocked.Increment(ref calls);
                await Task.Delay(30);
                return (BlockKind.TlsDpi, "с example.com прошло");
            }, CancellationToken.None);

        var results = await Task.WhenAll(RunOnce(), RunOnce(), RunOnce(), RunOnce());

        Assert.Equal(1, calls);
        Assert.All(results, r => Assert.Equal(BlockKind.TlsDpi, r.Item1));
    }

    [Fact]
    public void BlockCheckDiff_parses_saved_report_and_computes_opened_broken_and_youtube_delta()
    {
        const string prevText = """
            Проверка блокировок — 15.12.2026 20:10
            ==============================================================================

            Охват:   все сервисы, быстрая
            Движки:  работали — сеть видна уже с обходом
            Имён:    4

            ИМЯ                                   TCP     TLS     ПОРТ 80  ДАННЫЕ   ВЕРДИКТ
            ------------------------------------------------------------------------------
            discord.com                           ок      нет     —        —        DPI по TLS
            youtube.com                           ок      1.3     —        ок       доступен
            itch.io                               ок      1.3     —        нет      обрыв после рукопожатия
            chatgpt.com [чз]                      ок      1.3     —        ок       доступен

            ЗАРУБЕЖНЫЕ УЗЛЫ ВИДЕО YOUTUBE
            ------------------------------------------------------------------------------
            Итог: TCP 18 из 30, QUIC 10 из 30
            """;

        var parsed = BlockCheckDiff.Parse(prevText);
        Assert.Equal("15.12.2026 20:10", parsed.Stamp);
        Assert.Equal(4, parsed.Verdicts.Count);
        Assert.Equal("DPI по TLS", parsed.Verdicts["discord.com"]);
        Assert.Equal("доступен", parsed.Verdicts["chatgpt.com"]);
        Assert.Equal("TCP 18 из 30, QUIC 10 из 30", parsed.YoutubeSummary);

        static TargetReport Make(string host, BlockKind kind) => new()
        {
            Host = host,
            Tcp = new ProbeOutcome { Ok = kind != BlockKind.Full },
            Tls = new ProbeOutcome { Ok = kind == BlockKind.None },
            Http = new ProbeOutcome { Ok = false },
            Data = new ProbeOutcome { Ok = kind == BlockKind.None },
            Kind = kind,
        };

        var current = new[]
        {
            Make("discord.com", BlockKind.None),
            Make("youtube.com", BlockKind.TlsDpi),
            Make("itch.io", BlockKind.Full),
            Make("chatgpt.com", BlockKind.None),
        };

        var cmp = BlockCheckDiff.Compare(parsed, current);
        Assert.Equal(4, cmp.CommonHosts);
        Assert.Single(cmp.Opened);
        Assert.Contains("discord.com", cmp.Opened[0]);
        Assert.Single(cmp.Broken);
        Assert.Contains("youtube.com", cmp.Broken[0]);
        Assert.Single(cmp.Changed);
        Assert.Contains("itch.io", cmp.Changed[0]);
        Assert.Contains("+1 открылось", cmp.SummaryLine);
        Assert.Contains("−1 сломалось", cmp.SummaryLine);
    }
}
