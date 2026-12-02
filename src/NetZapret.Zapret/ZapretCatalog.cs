using Microsoft.Data.Sqlite;

namespace NetZapret.Zapret;

/// <summary>Набор адресов, из которого берутся ответы.</summary>
/// <remarks>
/// Профили — это конкурирующие наборы прокси для одних и тех же имён.
/// «XBOX DNS», «Comss DNS» и прочие отвечают на те же восемьсот доменов
/// разными адресами, и работают они у разных людей по-разному: адрес живёт,
/// пока живёт чужой узел за ним.
/// </remarks>
public sealed record CatalogProfile
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Сколько имён профиль покрывает.</summary>
    public int Answers { get; init; }
}

/// <summary>Сервис в каталоге Zapret.</summary>
public sealed record CatalogService
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary><c>ai</c>, <c>other</c> либо <c>direct</c>.</summary>
    public required string Category { get; init; }

    /// <summary>
    /// <c>dns</c> — адрес берётся из выбранного профиля;
    /// <c>hosts</c> — адрес зашит в каталоге.
    /// </summary>
    /// <remarks>
    /// Различие существенное. Сервису вида <c>dns</c> нужен профиль, и смена
    /// профиля меняет ему адрес; у сервиса вида <c>hosts</c> адрес один
    /// и профиль ему не нужен.
    /// </remarks>
    public required string Kind { get; init; }

    public int Domains { get; init; }
}

/// <summary>
/// Читает каталог сервисов, который Zapret возит с собой.
/// </summary>
/// <remarks>
/// <para>
/// В каталоге лежит то, ради чего люди правят hosts руками: адреса чужих
/// прокси для сервисов, закрывающихся от России самостоятельно. ChatGPT,
/// Spotify, Claude — их не пропускает не оператор, а они сами, и ни десинк,
/// ни туннель тут не помогают; помогает только адрес посредника.
/// </para>
/// <para>
/// Читаем живьём, где он стоит, а копируем только проверенное. Восемьсот
/// доменов и семь наборов обновляются вместе с Zapret, и адреса живут, пока
/// живёт узел за ними, — слепая копия устарела бы за недели и врала бы
/// молча. С 23.09 рабочие записи снимаются в config/catalog.zapret.yaml
/// командой <c>nz catalog</c>, каждая — после живой проверки: без Zapret
/// автоподбору пина иначе не с чем работать.
/// </para>
/// <para>
/// Адреса отсюда попадают в hosts только пином — по выбору человека в окне
/// пина, после живой проверки (PinPicker), и в наш собственный блок файла.
/// Прежде здесь стояло «в hosts не пишем, отдаём своим резолвером»: так
/// было до пинов, и своего резолвера с подстановкой больше нет.
/// </para>
/// </remarks>
public sealed class ZapretCatalog
{
    private readonly string _path;

    private ZapretCatalog(string path) => _path = path;

    /// <summary>Где каталог лежит внутри установки Zapret.</summary>
    public static string RelativePath { get; } = Path.Combine("system", "hosts_catalog.sqlite3");

    /// <summary>
    /// Находит каталог; <c>null</c>, если Zapret не установлен или каталога в нём нет.
    /// </summary>
    /// <remarks>
    /// Отсутствие — не ошибка. Каталог появился в Zapret не сразу, и у части
    /// установок его нет; программа обязана работать и без него, просто без
    /// этого раздела.
    /// </remarks>
    public static ZapretCatalog? Discover(string? zapretRoot = null)
    {
        // Перебираются все известные корни, а не берётся выбранный для
        // движка. Каталог может лежать не там: встроенная копия возит
        // winws2 со списками, а каталог появился позже и в старых сборках
        // его нет — но рядом стоит установка, где он есть.
        foreach (var root in ZapretPaths.Candidates(zapretRoot))
        {
            var path = Path.Combine(root, RelativePath);

            if (File.Exists(path))
                return new ZapretCatalog(path);
        }

        return null;
    }

    private SqliteConnection Open()
    {
        // Только на чтение и без пула соединений: файл принадлежит другой программе,
        // а пул SQLite держал бы открытый дескриптор после Dispose и мешал её обновлению.
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    public IReadOnlyList<CatalogProfile> Profiles()
    {
        var result = new List<CatalogProfile>();

        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();

            command.CommandText = """
                select p.profile_id, p.name, count(a.ip_address)
                from dns_profiles p
                left join dns_answers a on a.profile_id = p.profile_id
                where p.enabled = 1
                group by p.profile_id, p.name, p.sort_order
                order by p.sort_order
                """;

            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                result.Add(new CatalogProfile
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    Answers = reader.GetInt32(2),
                });
            }
        }
        catch (Exception)
        {
            // Схему ведём не мы: она может измениться с обновлением Zapret.
            // Пустой список честнее падения — раздел просто не появится.
        }

        return result;
    }

    public IReadOnlyList<CatalogService> Services()
    {
        var result = new List<CatalogService>();

        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();

            command.CommandText = """
                select s.service_id, s.name, s.category, s.kind, count(d.domain_id)
                from services s
                left join domains d on d.service_id = s.service_id
                group by s.service_id, s.name, s.category, s.kind, s.sort_order
                order by s.kind, s.sort_order
                """;

            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                result.Add(new CatalogService
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    Category = reader.GetString(2),
                    Kind = reader.GetString(3),
                    Domains = reader.GetInt32(4),
                });
            }
        }
        catch (Exception)
        {
        }

        return result;
    }

    /// <summary>
    /// Все имена каталога с указанием, какому сервису они принадлежат.
    /// </summary>
    /// <remarks>
    /// Одним запросом. Спрашивать по сервису — семьдесят три обращения к базе
    /// на каждую перерисовку списка, то есть на каждое нажатие клавиши;
    /// заметно это станет не сразу, но станет.
    /// </remarks>
    public IReadOnlyDictionary<string, List<string>> NamesByService()
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();

            command.CommandText = """
                select service_id, hostname from domains
                union all
                select service_id, hostname from hosts_entries
                """;

            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                var service = reader.GetString(0);

                if (!result.TryGetValue(service, out var names))
                    result[service] = names = [];

                names.Add(reader.GetString(1));
            }
        }
        catch (Exception)
        {
        }

        return result;
    }

    /// <summary>
    /// Адреса для названных сервисов.
    /// </summary>
    /// <param name="serviceIds">Что включено человеком.</param>
    /// <param name="profileId">Какой набор адресов брать для сервисов вида <c>dns</c>.</param>
    /// <remarks>
    /// <para>
    /// Сервисы вида <c>hosts</c> берут адрес из собственной таблицы и профиля
    /// не спрашивают; вида <c>dns</c> — из выбранного профиля. Смешивать их
    /// нельзя: у первых профиля попросту нет, и требование его выбрать
    /// закрыло бы половину каталога ни за чем.
    /// </para>
    /// <para>
    /// При нескольких адресах на имя берётся первый по приоритету — так же,
    /// как поступает hosts, где действует первая совпавшая строка.
    /// </para>
    /// <para>
    /// Без IPv6 в сети (<paramref name="ipV6"/> = <c>false</c>) адреса IPv6
    /// пропускаются, и имя получает первый IPv4. У сервисов вида <c>hosts</c>
    /// IPv6 нередко стоит первым: у instagram.com из семи адресов первые два —
    /// IPv6, и пин на него в сети без IPv6 мёртв (владелец 06.10: «делай учет ipv6»).
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, string> Answers(
        IReadOnlyCollection<string> serviceIds,
        string? profileId,
        bool ipV6 = true)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (serviceIds.Count == 0)
            return result;

        try
        {
            using var connection = Open();

            var wanted = string.Join(",", serviceIds.Select((_, i) => $"$s{i}"));

            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"""
                    select h.hostname, h.ip_address
                    from hosts_entries h
                    join services s on s.service_id = h.service_id
                    where s.kind = 'hosts' and h.service_id in ({wanted})
                    order by h.priority
                    """;

                Bind(command, serviceIds);
                Read(command, result);
            }

            if (profileId is not null)
            {
                using var command = connection.CreateCommand();

                command.CommandText = $"""
                    select d.hostname, a.ip_address
                    from dns_answers a
                    join domains d on d.domain_id = a.domain_id
                    join services s on s.service_id = d.service_id
                    where s.kind = 'dns' and a.profile_id = $p and d.service_id in ({wanted})
                    order by a.priority
                    """;

                command.Parameters.AddWithValue("$p", profileId);
                Bind(command, serviceIds);
                Read(command, result);
            }
        }
        catch (Exception)
        {
        }

        return result;

        static void Bind(SqliteCommand command, IReadOnlyCollection<string> ids)
        {
            int i = 0;

            foreach (var id in ids)
                command.Parameters.AddWithValue($"$s{i++}", id);
        }

        void Read(SqliteCommand command, Dictionary<string, string> into)
        {
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                var address = reader.GetString(1);

                if (!ipV6 && address.Contains(':'))
                    continue;

                // Первый выигрывает: порядок задан приоритетом, и затирать
                // его следующей строкой значит игнорировать этот приоритет.
                into.TryAdd(reader.GetString(0), address);
            }
        }
    }

    /// <summary>
    /// Все ответы каталога на имя: каждого набора и зашитые, с названием источника.
    /// </summary>
    /// <remarks>
    /// Для автоподбора пина: он проверяет всех, а не того, кого выбрали.
    /// Имя сравнивается и с зоной — каталог хранит <c>api.openai.com</c>,
    /// а спрашивают, бывает, <c>openai.com</c>.
    /// </remarks>
    public IReadOnlyList<Core.PinCandidate> AnswersFor(string host)
    {
        var result = new List<Core.PinCandidate>();

        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();

            command.CommandText = """
                select p.name, a.ip_address
                from dns_answers a
                join domains d on d.domain_id = a.domain_id
                join dns_profiles p on p.profile_id = a.profile_id
                where d.hostname = $h
                union all
                select 'каталог Zapret', h.ip_address
                from hosts_entries h
                where h.hostname = $h
                """;

            command.Parameters.AddWithValue("$h", host);

            using var reader = command.ExecuteReader();

            while (reader.Read())
                result.Add(new Core.PinCandidate(reader.GetString(1), Core.PinSource.Catalog, reader.GetString(0)));
        }
        catch (Exception)
        {
        }

        return result;
    }

    /// <summary>
    /// Посредники каталога — адреса, стоящие за многими именами сразу.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Такой адрес — не сайт, а прокси по имени в приветствии TLS: он сам идёт
    /// к тому, кого спросили, и потому годится и для имён, которых в каталоге
    /// нет. Замер 23.09: 87.228.47.195 из набора XBOX DNS отдал crunchyroll.com
    /// из Стокгольма, хотя crunchyroll в каталоге нет вовсе.
    /// </para>
    /// <para>
    /// Порог по числу имён отсекает настоящие адреса сетей доставки, которых
    /// в наборе XBOX DNS тоже хватает: у тех по несколько имён. У посредников —
    /// десятки и сотни: Comss — 814, XBOX 87.228.47.195 — 95.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Все записи каталога: ответы каждого набора и зашитые адреса.
    /// </summary>
    /// <remarks>
    /// Для снимка (CatalogSnapshot): его собирают целиком и проверяют
    /// каждую запись, а не только выбранный набор.
    /// </remarks>
    public IReadOnlyList<Core.CatalogRecord> AllRecords()
    {
        var result = new List<Core.CatalogRecord>();

        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();

            command.CommandText = """
                select s.name, d.hostname, a.ip_address, p.name
                from dns_answers a
                join domains d on d.domain_id = a.domain_id
                join services s on s.service_id = d.service_id
                join dns_profiles p on p.profile_id = a.profile_id
                union all
                select s.name, h.hostname, h.ip_address, 'каталог Zapret'
                from hosts_entries h
                join services s on s.service_id = h.service_id
                """;

            using var reader = command.ExecuteReader();

            var raw = new List<(string Service, string Host, string Address, string Source)>();

            while (reader.Read())
                raw.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));

            var names = raw
                .GroupBy(r => r.Address)
                .ToDictionary(g => g.Key, g => g.Select(r => r.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            result.AddRange(raw.Select(r => new Core.CatalogRecord(r.Service, r.Host, r.Address, r.Source, names[r.Address])));
        }
        catch (Exception)
        {
        }

        return result;
    }

    public IReadOnlyList<Core.PinCandidate> Intermediaries(int minNames = 20)
    {
        var result = new List<Core.PinCandidate>();

        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();

            command.CommandText = """
                select min(p.name), a.ip_address, count(*) n
                from dns_answers a
                join dns_profiles p on p.profile_id = a.profile_id
                group by a.ip_address
                having n >= $min
                order by n desc
                """;

            command.Parameters.AddWithValue("$min", minNames);

            using var reader = command.ExecuteReader();

            while (reader.Read())
                result.Add(new Core.PinCandidate(reader.GetString(1), Core.PinSource.Pool, reader.GetString(0)));
        }
        catch (Exception)
        {
        }

        return result;
    }
}
