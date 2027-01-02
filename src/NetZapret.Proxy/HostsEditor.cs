using System.Net;
using System.Text;
using NetZapret.Core.Platform;

namespace NetZapret.Proxy;

/// <summary>Одна строка файла hosts, как её видит редактор.</summary>
public sealed record HostsEntry
{
    /// <summary>Номер строки в файле, считая с нуля.</summary>
    public required int Line { get; init; }

    public required string Address { get; init; }

    /// <summary>Имена в строке; их бывает несколько.</summary>
    public required IReadOnlyList<string> Names { get; init; }

    /// <summary>Действует ли запись, или закомментирована.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Комментарий в конце строки — обычно подпись, кто её поставил.</summary>
    public string? Note { get; init; }

    public string Describe() => $"{Address} → {string.Join(", ", Names)}";
}

/// <summary>Что известно про адрес, к которому прибиты имена.</summary>
public sealed record PinHealth
{
    public required string Address { get; init; }

    /// <summary>Сколько имён на него смотрит.</summary>
    public required int Names { get; init; }

    /// <summary>Отвечает ли он вообще.</summary>
    public required bool Alive { get; init; }

    /// <summary>
    /// Удалось ли вообще проверить.
    /// </summary>
    /// <remarks>
    /// Непроверенное — не молчащее. Адрес IPv6 в сети без IPv6 молчит
    /// не потому, что мёртв, и объявлять его мёртвым значит советовать
    /// выключить рабочую запись.
    /// </remarks>
    public bool Tested { get; init; } = true;

    /// <summary>Почему не проверяли.</summary>
    public string? Skipped { get; init; }

    public TimeSpan Elapsed { get; init; }
}

/// <summary>Чем кончилась запись в файл.</summary>
public sealed record PinResult
{
    /// <summary>Куда сложена копия прежнего файла.</summary>
    public string? Backup { get; init; }

    /// <summary>Сколько имён осталось в нашем блоке.</summary>
    public required int Pinned { get; init; }

    /// <summary>
    /// Чужие строки на те же имена.
    /// </summary>
    /// <remarks>
    /// Наш блок стоит выше и разбирается первым, но чужая запись никуда
    /// не делась. Человек, который снимет наш пин, получит её — и, не зная
    /// о ней, решит, что снятие не сработало.
    /// </remarks>
    public required IReadOnlyList<string> Shadowed { get; init; }

    /// <summary>
    /// Кто вернул файл к своему умолчанию сразу после записи; <c>null</c> — блок на месте.
    /// </summary>
    /// <remarks>
    /// Запись удаётся, ошибки нет, а через мгновение защитник откатывает
    /// hosts — и сообщить «прибито» значило бы сообщить об успехе того,
    /// чего больше нет. Проверяла это только консоль; окно до 23.09
    /// сообщало успех не глядя.
    /// </remarks>
    public string? RevertedBy { get; init; }

    /// <summary>Что сказать человеку, если блок откатили; <c>null</c> — нечего.</summary>
    public string? Reverted => RevertedBy is null
        ? null
        : $"Записал — и записи уже нет: {RevertedBy} вернул hosts к своему умолчанию. "
          + "Пин на этой машине не живёт, пока файл hosts не внесён в доверенные.";
}

/// <summary>Снятая чужая запись из файла <c>hosts</c> — для точного отката автонастройки.</summary>
public sealed record RemovedForeignHost(string Address, string Name, string? Note);

/// <summary>Итог снятия чужих записей из файла <c>hosts</c>.</summary>
public sealed record ForeignHostsRemoveResult(
    string Backup,
    IReadOnlyList<RemovedForeignHost> Removed,
    string? RevertedBy = null)
{
    /// <summary>Сообщение, если защитник вернул удалённые строки сразу после записи; <c>null</c> — правка удержалась.</summary>
    public string? Reverted => RevertedBy is null
        ? null
        : $"Убрал чужие строки — но {RevertedBy} сразу вернул hosts обратно. "
          + "Внесите файл hosts в доверенные защитника и повторите.";
}

/// <summary>
/// Правит файл hosts: включает, выключает и прибивает записи.
/// </summary>
/// <remarks>
/// <para>
/// Осторожность здесь не формальность, а суть. Файл системный, общий для всех
/// программ, и ведём его не только мы: записи ставит редактор из Zapret GUI,
/// ставят руками, ставят чужие наборы для обхода. Стереть чужую строку значит
/// сломать то, что человек настраивал не у нас и чинить будет не у нас.
/// </para>
/// <para>
/// Отсюда правило, которое не менялось ни разу: перед всякой правкой делается
/// копия рядом с файлом — не «на всякий случай», а потому что единственная
/// ошибка здесь стоит работающей сети. Выключение при этом обратимо своими
/// силами, удаление — только из копии, и спрашивать перед ним обязательно.
/// </para>
/// </remarks>
public static class HostsEditor
{
    /// <summary>
    /// Сериализует операции чтения-изменения-записи файла hosts внутри процесса,
    /// чтобы окно и фоновая автозамена пинов не затирали правки друг друга.
    /// </summary>
    private static readonly object FileLock = new();

    private static string[] ReadLinesLocked(string path)
    {
        lock (FileLock)
            return File.ReadAllLines(path);
    }

    /// <summary>
    /// Разбирает файл построчно, сохраняя и выключенные записи.
    /// </summary>
    /// <remarks>
    /// В отличие от <see cref="HostsFile.Read"/>, который отвечает на вопрос
    /// «во что разрешится имя», здесь нужен сам файл: номера строк, порядок,
    /// закомментированные записи. Иначе редактировать нечего.
    /// </remarks>
    public static IReadOnlyList<HostsEntry> Parse(string? path = null)
    {
        string[] lines;
        try
        {
            lines = ReadLinesLocked(path ?? HostsFile.DefaultPath);
        }
        catch (Exception)
        {
            return [];
        }

        return ParseLines(lines);
    }

    internal static List<HostsEntry> ParseLines(IReadOnlyList<string> lines)
    {
        var entries = new List<HostsEntry>();

        for (int i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            var line = raw.Trim().TrimStart('\uFEFF').Trim();

            if (line.Length == 0)
                continue;

            bool enabled = true;

            // Закомментированная строка может быть выключенной записью,
            // а может быть настоящим комментарием. Отличаем разбором:
            // если после решёток идёт адрес и имя — это запись.
            if (line.StartsWith('#'))
            {
                enabled = false;
                line = line.TrimStart('#').Trim();
            }

            string? note = null;
            int hash = line.IndexOf('#');

            if (hash >= 0)
            {
                note = line[(hash + 1)..].Trim();
                line = line[..hash].Trim();
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2 || !IPAddress.TryParse(parts[0], out var address))
                continue;

            entries.Add(new HostsEntry
            {
                Line = i,
                Address = address.ToString(),
                Names = parts.Skip(1).ToList(),
                Enabled = enabled,
                Note = string.IsNullOrWhiteSpace(note) ? null : note,
            });
        }

        return entries;
    }

    /// <summary>
    /// Удаляет названные строки из файла.
    /// </summary>
    /// <param name="lines">Номера строк из <see cref="HostsEntry.Line"/>.</param>
    /// <returns>Путь к копии, сделанной перед правкой.</returns>
    /// <remarks>
    /// <para>
    /// Здесь долго стояло «только выключение»: чужую запись ведёт кто-то ещё,
    /// и стереть её значит сломать то, что чинить будут не у нас. Владелец
    /// решил иначе 17.09 — в живом файле накопилось семьсот восемьдесят две
    /// чужие записи, половина от программ, которых на машине давно нет,
    /// и выключение оставляет их лежать всё теми же строками.
    /// </para>
    /// <para>
    /// Копия перед правкой обязательна и делается всегда. Это единственное,
    /// что отличает удаление в общем системном файле от потери: отменить
    /// нажатием уже нельзя, а вернуть файл целиком — можно.
    /// </para>
    /// <para>
    /// Удаляются ровно указанные строки. Остальной файл переписывается байт
    /// в байт, включая чужие комментарии, пустые строки и порядок: переписать
    /// «как мы понимаем формат» значит стереть то, чего мы не поняли.
    /// </para>
    /// </remarks>
    public static string Remove(IReadOnlyCollection<int> lines, string? path = null)
    {
        lock (FileLock)
        {
            var target = path ?? HostsFile.DefaultPath;
            var content = File.ReadAllLines(target);
            var backup = Backup(target);

            // По номерам, а не по содержимому: две строки могут совпадать
            // дословно, и удалять «такую же» значило бы снять не ту.
            var drop = lines.Where(i => i >= 0 && i < content.Length).ToHashSet();

            if (drop.Count == 0)
                return backup;

            var kept = new List<string>(content.Length - drop.Count);

            for (int i = 0; i < content.Length; i++)
            {
                if (!drop.Contains(i))
                    kept.Add(content[i]);
            }

            Write(target, [.. kept]);
            return backup;
        }
    }

    /// <summary>
    /// Убирает названные имена из названных строк — и наших, и чужих.
    /// </summary>
    /// <param name="targets">Номер строки из <see cref="HostsEntry.Line"/> и имя в ней.</param>
    /// <returns>Путь к копии и сколько имён ушло на деле.</returns>
    /// <remarks>
    /// <para>
    /// Заведено по просьбе владельца 26.09: поиск по «jetbrains» нашёл
    /// сто двадцать две чужие записи, и все они вели на мёртвый прокси —
    /// удалять такое по одной с вопросом на каждую нельзя. Прежде здесь
    /// стояло «разом не чистим»; то правило писалось против кнопки
    /// «почистить всё», а удаляется только отобранное поиском.
    /// </para>
    /// <para>
    /// Имя, а не строка, потому что в строке их бывает несколько:
    /// «149.154.167.220 t.me api.telegram.org». Поиск по «t.me» снял бы
    /// заодно api.telegram.org, которого человек не выбирал. Строка уходит
    /// целиком, только когда в ней не осталось имён; иначе переписывается
    /// с оставшимися — с тем же адресом, выключенностью и подписью.
    /// </para>
    /// <para>
    /// Одним проходом и одной копией, наши и чужие вместе. Двумя вызовами
    /// не выйдет: копия названа с точностью до секунды, и вторая затёрла
    /// бы первую уже правленым файлом — прежний пропал бы молча.
    /// </para>
    /// <para>
    /// Имя, которого в строке уже нет, пропускается: между показом и нажатием
    /// файл мог переписать кто угодно, и номер строки стал бы чужим.
    /// </para>
    /// </remarks>
    public static (string Backup, int Removed) RemoveNames(
        IReadOnlyCollection<(int Line, string Name)> targets,
        string? path = null)
    {
        lock (FileLock)
        {
            var target = path ?? HostsFile.DefaultPath;
            var content = File.ReadAllLines(target).ToList();
            var backup = Backup(target);

            var entries = ParseLines(content).ToDictionary(e => e.Line);
            int removed = 0;

            // С конца, чтобы удалённая строка не сдвигала номера ещё не тронутых.
            foreach (var group in targets.GroupBy(t => t.Line).OrderByDescending(g => g.Key))
            {
                if (!entries.TryGetValue(group.Key, out var entry))
                    continue;

                var drop = group.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var left = entry.Names.Where(n => !drop.Contains(n)).ToList();
                int gone = entry.Names.Count - left.Count;

                if (gone == 0)
                    continue;

                removed += gone;

                if (left.Count == 0)
                {
                    content.RemoveAt(group.Key);
                    continue;
                }

                content[group.Key] = Format(entry.Enabled, entry.Address, left, entry.Note);
            }

            // Опустевший наш блок уходит вместе с отметками — как и у Unpin:
            // иначе в файле копятся следы от сервисов, которых давно нет.
            var (start, end) = FindBlock(content);

            if (start >= 0 && !Own(content, start, end).Any(l => (Split(l) ?? SplitDisabled(l)) is not null))
            {
                DropBlock(content, start, end);
                int unused = 0;
                RemoveOrphanBlockMarkers(content, keepStart: -1, keepEnd: -1, ref unused);
            }
            else if (start >= 0)
            {
                int unused = 0;
                RemoveOrphanBlockMarkers(content, start, end, ref unused);
            }

            Write(target, content);
            return (backup, removed);
        }
    }

    /// <summary>
    /// Убирает из файла <c>hosts</c> только чужие действующие не-loopback записи для названных имён,
    /// не трогая блок NetZapret, комментарии, заглушки (<c>127.0.0.1</c>/<c>0.0.0.0</c>) и соседние имена в строке.
    /// </summary>
    /// <remarks>
    /// Используется автонастройкой Discord и YouTube (отчёт NZ-C10CEF, 21.12): снимает забытые
    /// строки от Flowseal или сторонних наборов с обязательной резервной копией и списком снятого для отката.
    /// </remarks>
    public static ForeignHostsRemoveResult RemoveForeignNames(
        IReadOnlyCollection<string> names,
        string? path = null)
    {
        if (names.Count == 0)
            return new(string.Empty, []);

        var wanted = names
            .Select(n => n.Trim().TrimEnd('.'))
            .Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (wanted.Count == 0)
            return new(string.Empty, []);

        lock (FileLock)
        {
            var target = path ?? HostsFile.DefaultPath;
            if (!File.Exists(target))
                return new(string.Empty, []);

            var content = File.ReadAllLines(target).ToList();
            var (start, end) = FindBlock(content);
            var nested = start >= 0 ? NestedLines(content, start, end) : [];
            var entries = ParseLines(content);

            var matched = new List<(HostsEntry Entry, List<string> Drop, List<string> Left)>();

            foreach (var entry in entries)
            {
                if (!entry.Enabled)
                    continue;

                bool inOwnBlock = start >= 0 && entry.Line > start && entry.Line < end && !nested.Contains(entry.Line);
                if (inOwnBlock)
                    continue;

                if (!IPAddress.TryParse(entry.Address, out var ip)
                    || IPAddress.IsLoopback(ip)
                    || ip.Equals(IPAddress.Any)
                    || ip.Equals(IPAddress.IPv6Any))
                {
                    continue;
                }

                var drop = new List<string>();
                var left = new List<string>();
                foreach (var name in entry.Names)
                {
                    if (wanted.Contains(name.TrimEnd('.')))
                        drop.Add(name);
                    else
                        left.Add(name);
                }

                if (drop.Count > 0)
                    matched.Add((entry, drop, left));
            }

            if (matched.Count == 0)
                return new(string.Empty, []);

            var backup = Backup(target);
            var removed = new List<RemovedForeignHost>();

            foreach (var (entry, drop, _) in matched)
            {
                foreach (var name in drop)
                    removed.Add(new RemovedForeignHost(entry.Address, name, entry.Note));
            }

            // Правим с конца файла, чтобы удаление строк не сдвигало номера предыдущих.
            for (int i = matched.Count - 1; i >= 0; i--)
            {
                var (entry, _, left) = matched[i];
                if (left.Count == 0)
                    content.RemoveAt(entry.Line);
                else
                    content[entry.Line] = Format(entry.Enabled, entry.Address, left, entry.Note);
            }

            Write(target, content);

            // Перечитываем файл после записи: если антивирус мгновенно откатил hosts
            // и снятые чужие строки вернулись, сообщаем об этом вызывающему коду.
            string? revertedBy = null;
            try
            {
                var after = File.ReadAllLines(target);
                var (afterStart, afterEnd) = FindBlock(after);
                var afterNested = afterStart >= 0 ? NestedLines(after, afterStart, afterEnd) : [];
                var removedPairs = removed
                    .Select(r => (r.Address, r.Name.TrimEnd('.')))
                    .ToHashSet(new AddressNameComparer());

                foreach (var entry in ParseLines(after))
                {
                    if (!entry.Enabled)
                        continue;

                    bool inOwnBlock = afterStart >= 0 && entry.Line > afterStart && entry.Line < afterEnd && !afterNested.Contains(entry.Line);
                    if (inOwnBlock)
                        continue;

                    if (entry.Names.Any(n => removedPairs.Contains((entry.Address, n.TrimEnd('.')))))
                    {
                        revertedBy = WhoReplaced(target) ?? "защитник";
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return new(backup, removed, revertedBy);
        }
    }

    /// <summary>
    /// Возвращает ранее снятые <see cref="RemoveForeignNames"/> чужие записи обратно в <c>hosts</c>
    /// (при откате автонастройки после перезамера или по кнопке «Откатить»).
    /// </summary>
    public static string RestoreForeignEntries(
        IReadOnlyList<RemovedForeignHost> removed,
        string? path = null)
    {
        if (removed.Count == 0)
            return string.Empty;

        lock (FileLock)
        {
            var target = path ?? HostsFile.DefaultPath;
            if (!File.Exists(target))
                return string.Empty;

            var content = File.ReadAllLines(target).ToList();
            var (start, end) = FindBlock(content);
            var nested = start >= 0 ? NestedLines(content, start, end) : [];

            var existing = new HashSet<(string Address, string Name)>(new AddressNameComparer());
            foreach (var entry in ParseLines(content))
            {
                if (!entry.Enabled)
                    continue;

                bool inOwnBlock = start >= 0 && entry.Line > start && entry.Line < end && !nested.Contains(entry.Line);
                if (inOwnBlock)
                    continue;

                foreach (var name in entry.Names)
                    existing.Add((entry.Address, name.TrimEnd('.')));
            }

            var toAdd = new List<string>();
            foreach (var item in removed)
            {
                var key = (item.Address, item.Name.TrimEnd('.'));
                if (!existing.Add(key))
                    continue;

                toAdd.Add(Format(enabled: true, item.Address, [item.Name], item.Note));
            }

            if (toAdd.Count == 0)
                return string.Empty;

            var backup = Backup(target);
            content.AddRange(toAdd);
            Write(target, content);
            return backup;
        }
    }

    private sealed class AddressNameComparer : IEqualityComparer<(string Address, string Name)>
    {
        public bool Equals((string Address, string Name) x, (string Address, string Name) y) =>
            string.Equals(x.Address, y.Address, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Address, string Name) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Address),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }

    /// <summary>
    /// Проверяет, отвечают ли адреса, к которым прибиты имена.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ради этого редактор и заводится. Прибитый мёртвый адрес — чистый вред:
    /// он перебивает и наш маршрут, и обычный DNS, а сам не отвечает, и со
    /// стороны это неотличимо от блокировки.
    /// </para>
    /// <para>
    /// Наблюдалось вживую: 670 имён на один адрес, переставший отвечать,
    /// и «умерший» ChatGPT, который не чинился ни десинком, ни туннелем.
    /// </para>
    /// <para>
    /// Стучимся по 443 — это то, ради чего такие адреса и ставят. Живым
    /// считается ответивший хоть чем-то: отказ в соединении тоже ответ,
    /// он означает, что хост есть.
    /// </para>
    /// </remarks>
    /// <param name="progress">Каждый проверенный адрес — сразу, как ответил или промолчал.</param>
    /// <remarks>
    /// По восемь адресов разом (19.10): раздел проверяет теперь весь файл,
    /// у владельца это 43 адреса, и молчащий ждёт 4 с — по одному вышло бы
    /// под три минуты. Адреса разные, так что залпом в один узел это не бьёт.
    /// </remarks>
    public static async Task<IReadOnlyList<PinHealth>> CheckAsync(
        IReadOnlyList<HostsEntry> entries,
        CancellationToken cancellationToken,
        IProgress<PinHealth>? progress = null)
    {
        var byAddress = entries
            .Where(e => e.Enabled)
            .GroupBy(e => e.Address, StringComparer.Ordinal)
            .ToList();

        var result = new List<PinHealth>();

        // Спрашивается один раз и только если в проверяемых записях реально есть не-заглушечные IPv6:
        // на чисто IPv4-сетях без IPv6-записей это убирает лишнее 3-секундное ожидание до 2001:4860:4860::8888.
        bool needsIpV6Check = byAddress.Any(g =>
            IPAddress.TryParse(g.Key, out var ip)
            && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            && !BlockCheck.IsStub(ip));
        bool haveIpV6 = needsIpV6Check && await HasIpV6Async(cancellationToken);

        using var gate = new SemaphoreSlim(8);

        async Task CheckOne(IGrouping<string, HostsEntry> group)
        {
            // Петля и нули ставят, чтобы имя не открывалось. Это не мёртвый
            // адрес, а намеренная заглушка, и тревожить о ней незачем.
            if (IPAddress.TryParse(group.Key, out var parsed) && BlockCheck.IsStub(parsed))
                return;

            int names = group.Sum(g => g.Names.Count);
            PinHealth health;

            if (!haveIpV6 && parsed?.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                health = new PinHealth
                {
                    Address = group.Key,
                    Names = names,
                    Alive = false,
                    Tested = false,
                    Skipped = "в этой сети нет IPv6",
                };
            }
            else
            {
                await gate.WaitAsync(cancellationToken);

                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    bool alive = await AnswersAsync(group.Key, cancellationToken);

                    health = new PinHealth
                    {
                        Address = group.Key,
                        Names = names,
                        Alive = alive,
                        Elapsed = watch.Elapsed,
                    };
                }
                finally
                {
                    gate.Release();
                }
            }

            lock (result)
                result.Add(health);

            progress?.Report(health);
        }

        await Task.WhenAll(byAddress.Select(CheckOne));

        return result.OrderByDescending(r => r.Names).ToList();
    }

    /// <summary>Есть ли в этой сети IPv6 вообще.</summary>
    /// <remarks>
    /// Проверяется соединением к публичному резолверу Google по IPv6.
    /// Наличие адреса на адаптере не годится: Windows раздаёт себе локальные
    /// адреса и без всякой связи наружу. Открыт и решениям с пином
    /// (<see cref="PinSolutions"/>): адрес IPv6 в hosts без IPv6 в сети — это
    /// лишняя попытка соединения перед каждым IPv4, а решение, живущее только
    /// на IPv6, не работает вовсе.
    /// </remarks>
    public static async Task<bool> HasIpV6Async(CancellationToken cancellationToken)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient(System.Net.Sockets.AddressFamily.InterNetworkV6);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));

            await client.ConnectAsync(IPAddress.Parse("2001:4860:4860::8888"), 53, timeout.Token);
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static async Task<bool> AnswersAsync(string address, CancellationToken cancellationToken, int port = 443)
    {
        try
        {
            var ip = IPAddress.Parse(address);
            // Явно передаём AddressFamily: конструктор TcpClient() без аргументов создаёт сокет IPv4,
            // и ConnectAsync к IPv6-адресу всегда падал с SocketException.
            using var client = new System.Net.Sockets.TcpClient(ip.AddressFamily);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));

            await client.ConnectAsync(ip, port, timeout.Token);
            return true;
        }
        catch (System.Net.Sockets.SocketException ex)
            when (ex.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
        {
            // Отказано — значит хост есть и отвечает, просто не слушает порт.
            // Для нашей цели это живой адрес.
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Копия файла перед правкой.
    /// </summary>
    /// <remarks>
    /// Рядом с оригиналом и с отметкой времени: восстановление должно быть
    /// очевидным действием без нашего участия — переименовать и всё.
    /// </remarks>
    /// <summary>Начало блока, который ведём мы.</summary>
    public const string BlockBegin = "# >>> netzapret begin >>>";

    /// <summary>Конец блока, который ведём мы.</summary>
    public const string BlockEnd = "# <<< netzapret end <<<";

    /// <summary>
    /// Пометка строки нашего блока: этому пину нужен десинк, щит его не берёт.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Пины бывают двух родов, и отличить их по самому файлу нельзя. Пин
    /// на посредника (XBOX DNS, Comss) — чужой узел; рецепт, выверенный
    /// на настоящей сети доставки, рвёт с ним соединение, и щит такой пин
    /// держит правильно. Пин на собственный адрес сервиса (раздел «Напрямую»
    /// Zapret GUI: Meta, Twitter, Google) только выбирает незакрытый адрес,
    /// а имя в приветствии TLS провайдер режет и там — без десинка такой пин
    /// мёртв, и щит его убивает.
    /// </para>
    /// <para>
    /// Замер 06.10, A/B/A через дыру в щите на работающем winws2: chatgpt.com
    /// и notion.so на прокси XBOX — со щитом 20 из 20, под рецептом своей
    /// секции 0 из 10; www.instagram.com, scontent.cdninstagram.com
    /// и abs-0.twimg.com на адресах из каталога — со щитом 0 из 22, под
    /// рецептом 6 из 6. До 06.10 щит брал любой пин (у JohnnyTargo, №18,
    /// Instagram на адресах Meta не открывался ни одним рецептом).
    /// </para>
    /// <para>
    /// Род пина пишется в сам файл, а не в настройки: так его видят все,
    /// кто читает hosts, — щит, «Куда пойдёт соединение», проверка
    /// блокировок, — и пометка не расходится с записью, к которой относится.
    /// Windows комментарий в строке hosts пропускает.
    /// </para>
    /// </remarks>
    public const string DesyncMark = "nz:desync";

    /// <summary>
    /// Прибивает имена к адресам самого сервиса — с пометкой <see cref="DesyncMark"/>.
    /// </summary>
    public static PinResult PinWithDesync(
        IReadOnlyDictionary<string, IReadOnlyList<string>> entries,
        string? path = null,
        string? note = null) => PinMany(entries, path, note, desync: true);

    /// <summary>
    /// Пометка профиля пина в строке нашего блока: <c>nz:via=comss</c> — адрес
    /// отдал посредник с этим ключом (<see cref="Intermediary.Key"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Автозамена (<see cref="PinRefresh"/>) по ней знает, у какого посредника
    /// спрашивать о пине: Zapret GUI так и ведёт пины — по профилю, а не наугад
    /// у всех. Без профиля посредник, переехавший на новый прокси при живом
    /// старом, оставался бы незамеченным, пока старый не умрёт.
    /// </para>
    /// <para>
    /// В файле, а не в настройках, — по той же причине, что и <see cref="DesyncMark"/>:
    /// пометка не расходится с записью. Ключ без пробелов, чтобы читаться одним
    /// словом рядом с <see cref="DesyncMark"/> в одном комментарии.
    /// </para>
    /// </remarks>
    public const string ViaMark = "nz:via=";

    /// <summary>
    /// Имена нашего блока с пометкой <see cref="ViaMark"/> → ключ посредника.
    /// </summary>
    /// <remarks>Только из нашего блока: чужим пометкам не верим, как и <see cref="DesyncMark"/>.</remarks>
    public static IReadOnlyDictionary<string, string> PinsVia(string? path = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var target = path ?? HostsFile.DefaultPath;

        try
        {
            if (!File.Exists(target))
                return result;

            var lines = ReadLinesLocked(target);
            var (start, end) = FindBlock(lines);

            if (start < 0)
                return result;

            foreach (var line in Own(lines, start, end))
            {
                if (Split(line) is { } pair && Via(line) is { } via)
                    result.TryAdd(pair.Name, via);
            }
        }
        catch (IOException)
        {
            // Не прочитался — профилей не видно, автозамена спросит всех посредников.
        }
        catch (UnauthorizedAccessException)
        {
        }

        return result;
    }

    /// <summary>Ключ посредника из пометки <see cref="ViaMark"/>; <c>null</c> — пометки нет.</summary>
    public static string? Via(string line)
    {
        int hash = line.IndexOf('#');

        if (hash < 0)
            return null;

        var comment = line[(hash + 1)..];
        int at = comment.IndexOf(ViaMark, StringComparison.OrdinalIgnoreCase);

        if (at < 0)
            return null;

        var rest = comment[(at + ViaMark.Length)..];
        int stop = 0;

        while (stop < rest.Length && !char.IsWhiteSpace(rest[stop]) && rest[stop] != '#')
            stop++;

        return stop > 0 ? rest[..stop].ToLowerInvariant() : null;
    }

    /// <summary>Комментарий строки нашего блока из двух пометок; пусто — без комментария.</summary>
    private static string Marks(bool desync, string? via)
    {
        var parts = new List<string>(2);

        if (desync)
            parts.Add(DesyncMark);

        if (!string.IsNullOrWhiteSpace(via))
            parts.Add(ViaMark + via);

        return parts.Count == 0 ? string.Empty : " # " + string.Join(' ', parts);
    }

    /// <summary>
    /// Имена нашего блока с пометкой <see cref="DesyncMark"/> — их пины десинку открыты.
    /// </summary>
    /// <remarks>
    /// Только из нашего блока: чужую строку мы не ставили и о её адресе
    /// ничего не знаем.
    /// </remarks>
    public static IReadOnlySet<string> DesyncPins(string? path = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var target = path ?? HostsFile.DefaultPath;

        try
        {
            if (!File.Exists(target))
                return result;

            var lines = ReadLinesLocked(target);
            var (start, end) = FindBlock(lines);

            if (start < 0)
                return result;

            foreach (var line in Own(lines, start, end))
            {
                if (Split(line) is { } pair && Marked(line))
                    result.Add(pair.Name);
            }
        }
        catch (IOException)
        {
            // Не прочитался — значит пометок не видно, и щит поступит
            // по-прежнему: возьмёт пин. Это безопасная сторона.
        }
        catch (UnauthorizedAccessException)
        {
        }

        return result;
    }

    /// <summary>Несёт ли строка пометку <see cref="DesyncMark"/> в комментарии.</summary>
    private static bool Marked(string line)
    {
        int hash = line.IndexOf('#');

        return hash >= 0
            && line[(hash + 1)..].Contains(DesyncMark, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Прибивает имена к адресам в собственном блоке файла.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Свой блок, и притом в начале файла. Первое — чтобы никогда не тронуть
    /// чужую строку: файл ведут и Zapret GUI, и руками, и стереть там
    /// не своё значит сломать то, что чинить будут не у нас. Второе — потому
    /// что при двух записях на одно имя разбор идёт сверху, и блок, дописанный
    /// в конец, проиграл бы чужому пину молча.
    /// </para>
    /// <para>
    /// Возвращается не только путь к копии, но и список чужих строк на те же
    /// имена. Молчать о них нельзя: пока они на месте, имя разрешается дважды,
    /// и предсказать исход по файлу уже не выйдет.
    /// </para>
    /// </remarks>
    /// <param name="entries">Имя и адрес; имена, что уже в блоке, заменяются.</param>
    /// <param name="via">
    /// Профиль имён (<see cref="ViaMark"/>): имя из <paramref name="entries"/> без
    /// ключа здесь пометку теряет — человек прибил его не к посреднику.
    /// </param>
    public static PinResult Pin(
        IReadOnlyDictionary<string, string> entries,
        string? path = null,
        string? note = null,
        IReadOnlyDictionary<string, string>? via = null)
    {
        var many = entries.ToDictionary(
            p => p.Key,
            p => (IReadOnlyList<string>)[p.Value],
            StringComparer.OrdinalIgnoreCase);

        return PinMany(many, path, note, via: via);
    }

    /// <summary>Прибивает имена сразу к нескольким адресам: Windows пробует их по очереди.</summary>
    /// <param name="via">
    /// Профиль имён (<see cref="ViaMark"/>). Имя из <paramref name="entries"/> без ключа
    /// пометку теряет; имя блока, которого нет в <paramref name="entries"/>, но есть
    /// здесь, получает пометку, не меняя адресов (присвоение профиля старому пину).
    /// </param>
    /// <param name="assignedAt">
    /// Адреса, по которым профиль присвоен (снимок блока на начало проверки). Имя, чьи
    /// адреса в блоке с тех пор стали другими, пометку не получает: проверка идёт
    /// минуты, и человек мог за это время прибить имя к своему адресу.
    /// </param>
    public static PinResult Repin(
        IReadOnlyDictionary<string, IReadOnlyList<string>> entries,
        string? path = null,
        string? note = null,
        IReadOnlyDictionary<string, string>? via = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? assignedAt = null) =>
        PinMany(entries, path, note, via: via, assignedAt: assignedAt);

    /// <summary>Наши имена со всеми их адресами; пусто, если блока нет.</summary>
    /// <remarks>
    /// <see cref="Pins"/> отдаёт по одному адресу на имя — последнему. Посредник
    /// XBOX DNS раздаёт по два (.201 и .203, 28.09), и судить о живости имени
    /// по одному значило бы менять пин, у которого второй адрес работает.
    /// </remarks>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> PinsAll(string? path = null)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var target = path ?? HostsFile.DefaultPath;

        if (!File.Exists(target))
            return new Dictionary<string, IReadOnlyList<string>>();

        var lines = ReadLinesLocked(target).ToList();
        var (start, end) = FindBlock(lines);

        if (start >= 0)
        {
            foreach (var line in Own(lines, start, end))
            {
                if (Split(line) is not { } pair)
                    continue;

                if (!result.TryGetValue(pair.Name, out var list))
                    result[pair.Name] = list = [];

                if (!list.Contains(pair.Address, StringComparer.OrdinalIgnoreCase))
                    list.Add(pair.Address);
            }
        }

        return result.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <param name="desync">
    /// Род пина у имён из <paramref name="entries"/>: <c>true</c> — адрес самого
    /// сервиса, строка получает <see cref="DesyncMark"/>. У прочих имён блока
    /// пометка остаётся, какой была.
    /// </param>
    private static PinResult PinMany(
        IReadOnlyDictionary<string, IReadOnlyList<string>> entries,
        string? path,
        string? note,
        bool desync = false,
        IReadOnlyDictionary<string, string>? via = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? assignedAt = null)
    {
        lock (FileLock)
            return PinManyLocked(entries, path, note, desync, via, assignedAt);
    }

    private static PinResult PinManyLocked(
        IReadOnlyDictionary<string, IReadOnlyList<string>> entries,
        string? path,
        string? note,
        bool desync,
        IReadOnlyDictionary<string, string>? via,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? assignedAt)
    {
        var target = path ?? HostsFile.DefaultPath;
        var backup = File.Exists(target) ? Backup(target) : null;
        var lines = File.Exists(target) ? File.ReadAllLines(target).ToList() : [];

        var (start, end) = FindBlock(lines);
        var kept = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var marked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Профиль пина (ViaMark) живёт при перезаписи блока другим сервисом,
        // как и DesyncMark: иначе первое же закрепление стирало бы его у всех.
        var profiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Выключенные в окне строки блока (SetEnabled) переживают перезапись
        // как есть: без этого первое же закрепление стирало бы их молча.
        var disabled = new List<(string Name, string Line)>();

        // Без новой подписи блок сохраняет прежнюю: её пишет окно при закреплении
        // («Claude — XBOX DNS»), а само обновление пинов (PinRefresh) ничего
        // нового о происхождении блока не знает.
        if (note is null && start >= 0 && start + 1 < end
            && lines[start + 1].StartsWith("# ", StringComparison.Ordinal)
            && !lines[start + 1].StartsWith("# Записи ведёт", StringComparison.Ordinal))
        {
            note = lines[start + 1][2..];
        }

        // Уже прибитое нами сохраняется: закрепляют по одному сервису,
        // и переписывать блок целиком значило бы снимать все прежние.
        var nested = new List<string>();
        var at = -1;

        if (start >= 0)
        {
            foreach (var line in Own(lines, start, end))
            {
                if (SplitDisabled(line) is { } off)
                {
                    disabled.Add((off.Name, line.Trim()));
                    continue;
                }

                if (Split(line) is not { } pair)
                    continue;

                if (!kept.TryGetValue(pair.Name, out var list))
                    kept[pair.Name] = list = [];

                if (!list.Contains(pair.Address, StringComparer.OrdinalIgnoreCase))
                    list.Add(pair.Address);

                if (Marked(line))
                    marked.Add(pair.Name);

                if (Via(line) is { } key)
                    profiles.TryAdd(pair.Name, key);
            }

            // Чужой блок внутри нашего — не наш: см. Nested.
            nested = Nested(lines, start, end);
            at = start;
            lines.RemoveRange(start, end - start + 1);
        }

        foreach (var (rawName, addresses) in entries)
        {
            var name = rawName.TrimStart('*', '.');

            // Закрепление заменяет прежний адрес имени: человек выбрал
            // новый набор взамен старого. Род пина — тоже: посредник,
            // прибитый поверх адреса сервиса, пометку терять обязан.
            var list = kept[name] = [];

            if (desync)
                marked.Add(name);
            else
                marked.Remove(name);

            // Профиль — только тот, что прислан с новым адресом: ручной пин
            // поверх посредника его терять обязан.
            if (via is not null
                && (via.TryGetValue(rawName, out var key) || via.TryGetValue(name, out key))
                && !string.IsNullOrWhiteSpace(key))
            {
                profiles[name] = key;
            }
            else
            {
                profiles.Remove(name);
            }

            foreach (var address in addresses)
            {
                if (!list.Contains(address, StringComparer.OrdinalIgnoreCase))
                    list.Add(address);
            }
        }

        // Присвоение профиля имени, чьи адреса не меняются.
        if (via is not null)
        {
            foreach (var (rawName, key) in via)
            {
                var name = rawName.TrimStart('*', '.');

                if (kept.TryGetValue(name, out var now) && !string.IsNullOrWhiteSpace(key)
                    && !entries.Keys.Any(n => string.Equals(n.TrimStart('*', '.'), name, StringComparison.OrdinalIgnoreCase))
                    && (assignedAt is null
                        || (assignedAt.TryGetValue(rawName, out var then) || assignedAt.TryGetValue(name, out then))
                           && now.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(then)))
                {
                    profiles[name] = key;
                }
            }
        }

        var block = new List<string> { BlockBegin };

        if (!string.IsNullOrWhiteSpace(note))
            block.Add("# " + note);

        block.Add("# Записи ведёт NetZapret. Правьте их в окне, «Файл hosts»: при следующей");
        block.Add("# записи всё, что дописано сюда руками, будет потеряно.");

        foreach (var (name, addresses) in kept.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var mark = Marks(marked.Contains(name), profiles.GetValueOrDefault(name));

            foreach (var address in addresses)
                block.Add($"{address} {name}{mark}");
        }

        // Прибитое заново заменяет и выключенную строку того же имени.
        foreach (var (name, line) in disabled)
        {
            if (!entries.Keys.Any(n => string.Equals(n.TrimStart('*', '.'), name, StringComparison.OrdinalIgnoreCase)))
                block.Add(line);
        }

        block.Add(BlockEnd);
        block.Add(string.Empty);

        // Блок встаёт на прежнее место, а впервые — в начало, после шапки
        // из комментариев: она объясняет формат файла, и вытеснять её вниз
        // незачем. Вложенные чужие блоки — прямо перед нашим: их строки
        // стояли выше наших записей и выше и остаются, так что разрешение
        // имён от нашей перезаписи не меняется.
        if (nested.Count > 0)
            block.InsertRange(0, nested);

        int place = at >= 0 ? at : HeaderLength(lines);

        // Убираем случайные бесхозные маркеры нашего блока вне основного блока (отчёт NZ-9CE964, 31.12),
        // не трогая ни одной чужой строки и чужих маркеров.
        RemoveOrphanBlockMarkers(lines, keepStart: -1, keepEnd: -1, ref place);

        // Пустая строка после блока уже есть — вторую не добавляем, иначе
        // каждая перезапись на прежнем месте копила бы их по одной.
        if (place < lines.Count && lines[place].Trim().Length == 0)
            block.RemoveAt(block.Count - 1);

        lines.InsertRange(place, block);

        Write(target, lines);

        return new PinResult
        {
            Backup = backup,
            Pinned = kept.Count,
            Shadowed = Foreign(lines, kept.Keys),

            // Перечитываем своими глазами: см. PinResult.RevertedBy.
            RevertedBy = BlockSurvived(target) ? null : WhoReplaced(target) ?? "защитник",
        };
    }

    /// <summary>Снимает имена из нашего блока; чужих строк не касается.</summary>
    public static PinResult Unpin(IReadOnlyCollection<string> names, string? path = null)
    {
        lock (FileLock)
            return UnpinLocked(names, path);
    }

    private static PinResult UnpinLocked(IReadOnlyCollection<string> names, string? path)
    {
        var target = path ?? HostsFile.DefaultPath;

        if (!File.Exists(target))
            return new PinResult { Pinned = 0, Shadowed = [] };

        var lines = File.ReadAllLines(target).ToList();
        var (start, end) = FindBlock(lines);

        if (start < 0)
            return new PinResult { Pinned = 0, Shadowed = [] };

        var backup = Backup(target);
        var drop = new HashSet<string>(names.Select(n => n.TrimStart('*', '.')), StringComparer.OrdinalIgnoreCase);
        var left = 0;
        var pinned = 0;

        var foreign = NestedLines(lines, start, end);

        // Выключенные строки блока тоже наши: снимаются по имени вместе
        // с действующими и держат блок, пока они в нём есть. Строки
        // вложенного чужого блока не наши и не трогаются.
        for (int i = end - 1; i > start; i--)
        {
            if (foreign.Contains(i))
                continue;

            bool on = Split(lines[i]) is not null;

            if ((Split(lines[i]) ?? SplitDisabled(lines[i])) is not { } pair)
                continue;

            if (drop.Contains(pair.Name))
            {
                lines.RemoveAt(i);
                continue;
            }

            left++;

            if (on)
                pinned++;
        }

        // Пустой блок убирается целиком — иначе в файле копятся наши следы
        // от сервисов, которых давно нет.
        if (left == 0)
        {
            (start, end) = FindBlock(lines);

            if (start >= 0)
                DropBlock(lines, start, end);

            int unused = 0;
            RemoveOrphanBlockMarkers(lines, keepStart: -1, keepEnd: -1, ref unused);
        }
        else
        {
            (start, end) = FindBlock(lines);
            int unused = 0;
            RemoveOrphanBlockMarkers(lines, start, end, ref unused);
        }

        Write(target, lines);

        return new PinResult { Backup = backup, Pinned = pinned, Shadowed = [] };
    }

    /// <summary>
    /// Следы того, что файл hosts переписал за нас кто-то ещё.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Найдено на живой машине: Kaspersky считает изменённый hosts признаком
    /// заражения и заменяет файл своим — от него остаются четыре строки,
    /// <c>localhost</c> и объяснение в комментарии. Всё прибитое исчезает
    /// молча, вместе с нашим блоком и с чужими записями.
    /// </para>
    /// <para>
    /// Для программы это худший из возможных исходов: <see cref="Pins"/>
    /// честно возвращает пустоту, отчёт пишет «прибитых имён нет», и человек
    /// видит средство, которое отрицает работу, только что им проделанную.
    /// Сказать «файл переписали» можно лишь по оставленной записке, поэтому
    /// её и ищем.
    /// </para>
    /// </remarks>
    /// <returns>Кто переписал; <c>null</c> — следов нет.</returns>
    public static string? WhoReplaced(string? path = null)
    {
        var target = path ?? HostsFile.DefaultPath;

        if (!File.Exists(target))
            return null;

        string[] lines;

        try
        {
            lines = ReadLinesLocked(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach (var raw in lines.Take(20))
        {
            var line = raw.Trim();

            if (!line.StartsWith('#'))
                continue;

            // Совпадение по обоим признакам сразу: одно упоминание Касперского
            // ничего не значит — мало ли что человек записал в комментарий, —
            // а вот вместе с «заменён на версию по умолчанию» это его записка.
            bool replaced = line.Contains("replaced", StringComparison.OrdinalIgnoreCase)
                || line.Contains("заменён", StringComparison.OrdinalIgnoreCase)
                || line.Contains("заменен", StringComparison.OrdinalIgnoreCase);

            if (!replaced)
                continue;

            if (line.Contains("Kaspersky", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Касперск", StringComparison.OrdinalIgnoreCase))
            {
                return "Kaspersky";
            }

            // Иные защитники поступают так же и оставляют такую же записку.
            // Имени не знаем, но сам факт замены сказать обязаны.
            if (line.Contains("default version", StringComparison.OrdinalIgnoreCase)
                || line.Contains("версией по умолчанию", StringComparison.OrdinalIgnoreCase))
            {
                return "антивирус";
            }
        }

        return null;
    }

    /// <summary>
    /// Проверяет, что записанный блок и вправду лежит в файле.
    /// </summary>
    /// <remarks>
    /// Не паранойя, а измеренный случай. Запись в hosts удаётся, ошибки нет,
    /// а через мгновение защитник возвращает файл к своему умолчанию — и мы
    /// сообщаем об успехе того, чего больше не существует. Перечитываем
    /// и смотрим своими глазами.
    /// </remarks>
    public static bool BlockSurvived(string? path = null)
    {
        var target = path ?? HostsFile.DefaultPath;

        if (!File.Exists(target))
            return false;

        try
        {
            return FindBlock(ReadLinesLocked(target)).Start >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Имена, которые мы прибили; пусто, если блока нет.</summary>
    public static IReadOnlyDictionary<string, string> Pins(string? path = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var target = path ?? HostsFile.DefaultPath;

        if (!File.Exists(target))
            return result;

        var lines = ReadLinesLocked(target).ToList();
        var (start, end) = FindBlock(lines);

        if (start < 0)
            return result;

        foreach (var line in Own(lines, start, end))
        {
            if (Split(line) is { } pair)
                result[pair.Name] = pair.Address;
        }

        return result;
    }

    /// <summary>
    /// Действующие имена из файла hosts вне блока NetZapret (включая вложенные чужие блоки),
    /// указывающие на реальные не-loopback адреса (исключая 127.x / ::1 / 0.0.0.0 / ::).
    /// </summary>
    /// <remarks>
    /// Нужно диагностике (отчёт NZ-2247AF, 11.12): чужие строки в hosts для Discord / YouTube
    /// попадают в <c>desync-exclude.txt</c> и молча выводят сервисы из-под десинка.
    /// </remarks>
    public static IReadOnlyList<string> ForeignHostNames(string? path = null)
    {
        var target = path ?? HostsFile.DefaultPath;

        if (!File.Exists(target))
            return [];

        return ForeignHostNamesFromLines(ReadLinesLocked(target));
    }

    /// <summary>
    /// Действующие записи из файла hosts вне блока NetZapret вместе с их не-loopback адресами.
    /// Нужно, чтобы отличать чужой hosts от Flowseal (родные адреса Discord 162.159.128–138.x,
    /// которые в NetZapret без пометки <c># nz:desync</c> попадают в щит, отчёт NZ-D886CB, 13.12).
    /// </summary>
    public static IReadOnlyList<(string Name, IReadOnlyList<string> Addresses)> ForeignHostEntries(string? path = null)
    {
        var target = path ?? HostsFile.DefaultPath;

        if (!File.Exists(target))
            return [];

        return ForeignHostEntriesFromLines(ReadLinesLocked(target));
    }

    internal static IReadOnlyList<string> ForeignHostNamesFromLines(IReadOnlyList<string> lines) =>
        ForeignHostEntriesFromLines(lines).Select(e => e.Name).ToList();

    internal static IReadOnlyList<(string Name, IReadOnlyList<string> Addresses)> ForeignHostEntriesFromLines(IReadOnlyList<string> lines)
    {
        var (start, end) = FindBlock(lines);
        var nested = start >= 0 ? NestedLines(lines, start, end) : [];

        var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var entry in ParseLines(lines))
        {
            if (!entry.Enabled)
                continue;

            bool inOwnBlock = start >= 0 && entry.Line > start && entry.Line < end && !nested.Contains(entry.Line);
            if (inOwnBlock)
                continue;

            if (!IPAddress.TryParse(entry.Address, out var ip)
                || IPAddress.IsLoopback(ip)
                || ip.Equals(IPAddress.Any)
                || ip.Equals(IPAddress.IPv6Any))
            {
                continue;
            }

            foreach (var name in entry.Names)
            {
                if (name.Length == 0
                    || !name.Contains('.')
                    || name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!byName.TryGetValue(name, out var addresses))
                {
                    byName[name] = addresses = [];
                    order.Add(name);
                }

                if (!addresses.Contains(entry.Address, StringComparer.OrdinalIgnoreCase))
                    addresses.Add(entry.Address);
            }
        }

        return order.Select(n => (n, (IReadOnlyList<string>)byName[n])).ToList();
    }

    /// <summary>
    /// Похожи ли чужие записи в <c>hosts</c> на файл <c>.service/hosts</c> из Flowseal
    /// (домены Discord прибиты к родным адресам Cloudflare <c>162.159.128–138.x</c>).
    /// </summary>
    public static bool LooksLikeFlowsealDiscordHosts(IReadOnlyList<(string Name, IReadOnlyList<string> Addresses)> entries)
    {
        foreach (var (name, addresses) in entries)
        {
            if (!IsDiscordZone(name))
                continue;

            if (addresses.Any(IsDiscordNativeCloudflareIp))
                return true;
        }

        return false;
    }

    private static bool IsDiscordZone(string name)
    {
        var clean = name.Trim().TrimEnd('.');
        return clean.Equals("discord.com", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".discord.com", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("discordapp.com", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".discordapp.com", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("discordapp.net", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".discordapp.net", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Является ли запись в <c>hosts</c> привязкой домена Discord к его родным адресам Cloudflare
    /// <c>162.159.128–138.x</c> (как в файле <c>.service/hosts</c> из Flowseal).
    /// </summary>
    /// <remarks>
    /// В отличие от сторонних прокси-посредников, это родные адреса Discord — десинк к ним
    /// необходим (отчёты NZ-2247AF, NZ-D886CB, NZ-BEFD6F, NZ-0A5577). Возвращает <c>true</c>,
    /// только если все не-заглушечные адреса записи лежат в <c>162.159.128–138.x</c>; при наличии
    /// стороннего IP-посредника запись по-прежнему считается пином и уходит в щит.
    /// </remarks>
    internal static bool IsFlowsealNativeDiscordEntry(string name, IReadOnlyList<IPAddress> addresses)
    {
        if (!IsDiscordZone(name) || addresses.Count == 0)
            return false;

        bool sawReal = false;
        foreach (var ip in addresses)
        {
            if (HostsFile.IsBlocking(ip))
                continue;

            sawReal = true;
            if (!IsDiscordNativeCloudflareIp(ip))
                return false;
        }

        return sawReal;
    }

    internal static bool IsDiscordNativeCloudflareIp(string address) =>
        IPAddress.TryParse(address, out var ip) && IsDiscordNativeCloudflareIp(ip);

    internal static bool IsDiscordNativeCloudflareIp(IPAddress ip)
    {
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;

        var b = ip.GetAddressBytes();
        return b[0] == 162 && b[1] == 159 && b[2] is >= 128 and <= 138;
    }

    /// <summary>
    /// Наши прибитые имена, лежащие под зонами, — те, что перебьют маршрут.
    /// </summary>
    /// <remarks>
    /// Пин бьёт любое разрешение имени, в том числе наше: прибитое имя
    /// не получает адрес туннеля и уходит мимо VPN, какой маршрут ни выбери.
    /// 23.09 так и выходило с crunchyroll: «через VPN» выбран, а имена
    /// прибиты с прошлой попытки, и 1009 оставался. Окно спрашивает об этом
    /// в миг выбора VPN — отсюда оно узнаёт, о каких именах спрашивать.
    /// </remarks>
    public static IReadOnlyList<string> PinnedUnder(IEnumerable<string> zones, string? path = null)
    {
        var bare = zones.Select(z => z.Trim().TrimStart('*', '.')).Where(z => z.Length > 0).ToList();

        if (bare.Count == 0)
            return [];

        return Pins(path).Keys
            .Where(name => bare.Any(zone => string.Equals(name, zone, StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Границы нашего блока; <c>(-1, -1)</c> — блока нет.</summary>
    private static (int Start, int End) FindBlock(IReadOnlyList<string> lines)
    {
        int start = -1;

        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith(BlockBegin, StringComparison.Ordinal))
                start = i;
            else if (start >= 0 && lines[i].StartsWith(BlockEnd, StringComparison.Ordinal))
                return (start, i);
        }

        return (-1, -1);
    }

    /// <summary>
    /// Строки нашего блока без вложенных чужих блоков.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Zapret GUI ставит свой блок «перед первой строкой-записью»
    /// (<c>_insert_managed_hosts_block</c> в <c>src/hosts/hosts.py</c>,
    /// прочитано 19.10). Наш блок стоит первым, первая запись файла — наша,
    /// и всякий раз, как Zapret GUI применяет пины, его блок встаёт внутрь
    /// нашего: так у владельца 19.10, строки 136–190 внутри 131–275.
    /// Помешать этому мы не можем, значит, обязаны так жить.
    /// </para>
    /// <para>
    /// До 19.10 всё между нашими отметками считалось нашим: 82 записи Zapret GUI
    /// числились нашими пинами, а первое же закрепление стирало его разметку
    /// и переписывало его записи в наш блок как свои.
    /// </para>
    /// </remarks>
    private static IEnumerable<string> Own(IReadOnlyList<string> lines, int start, int end)
    {
        var nested = NestedLines(lines, start, end);

        for (int i = start + 1; i < end; i++)
        {
            if (!nested.Contains(i))
                yield return lines[i];
        }
    }

    /// <summary>Номера строк вложенных чужих блоков — вместе с их отметками.</summary>
    private static HashSet<int> NestedLines(IReadOnlyList<string> lines, int start, int end)
    {
        var result = new HashSet<int>();
        var openStack = new Stack<int>();

        for (int i = start + 1; i < end; i++)
        {
            var text = lines[i].Trim();

            if (text.StartsWith("# >>>", StringComparison.Ordinal))
            {
                openStack.Push(i);
            }
            else if (openStack.Count > 0 && text.StartsWith("# <<<", StringComparison.Ordinal))
            {
                int from = openStack.Pop();
                if (openStack.Count == 0)
                {
                    for (int k = from; k <= i; k++)
                        result.Add(k);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Убирает одиночные бесхозные строки <see cref="BlockBegin"/> / <see cref="BlockEnd"/>
    /// за пределами действующего блока, сдвигая позицию вставки <paramref name="anchor"/>.
    /// </summary>
    private static void RemoveOrphanBlockMarkers(List<string> lines, int keepStart, int keepEnd, ref int anchor)
    {
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            if (keepStart >= 0 && i >= keepStart && i <= keepEnd)
                continue;

            var text = lines[i].Trim().TrimStart('﻿');
            if (!text.StartsWith(BlockBegin, StringComparison.Ordinal)
                && !text.StartsWith(BlockEnd, StringComparison.Ordinal))
            {
                continue;
            }

            lines.RemoveAt(i);
            if (i < anchor)
                anchor--;
        }
    }

    /// <summary>Вложенные чужие блоки дословно, в прежнем порядке.</summary>
    private static List<string> Nested(IReadOnlyList<string> lines, int start, int end) =>
        NestedLines(lines, start, end).Order().Select(i => lines[i]).ToList();

    /// <summary>
    /// Убирает наш блок, оставляя на его месте вложенные чужие.
    /// </summary>
    /// <remarks>
    /// Опустевший наш блок уходит, но блок Zapret GUI внутри него — не наш,
    /// и стереть его значило бы снять чужие пины молча.
    /// </remarks>
    private static void DropBlock(List<string> lines, int start, int end)
    {
        var nested = Nested(lines, start, end);

        lines.RemoveRange(start, end - start + 1);
        lines.InsertRange(start, nested);
    }

    /// <summary>Открывает ли строка чужой блок или раздел (<c># &gt;&gt;&gt;</c>, <c># --- … ---</c>).</summary>
    private static bool OpensForeign(string text) =>
        text.StartsWith("# >>>", StringComparison.Ordinal)
        || (text.StartsWith("# ---", StringComparison.Ordinal) && text.EndsWith("---", StringComparison.Ordinal));

    /// <summary>
    /// Сколько строк занимает шапка файла.
    /// </summary>
    /// <remarks>
    /// Шапка — это комментарии и пустые строки в самом начале. Первая же
    /// запись её заканчивает: вставлять свой блок после чужого пина значит
    /// отдать ему первенство, ради которого блок и ставится наверх.
    /// </remarks>
    private static int HeaderLength(IReadOnlyList<string> lines)
    {
        int i = 0;

        while (i < lines.Count)
        {
            var text = lines[i].Trim().TrimStart('﻿');

            if (text.Length != 0 && !text.StartsWith('#'))
                break;

            // Чужой блок или раздел — уже не шапка: встав после его
            // открывающей строки, наш блок оказался бы внутри чужого.
            if (OpensForeign(text))
                break;

            i++;
        }

        return i;
    }

    /// <summary>Чужие действующие строки на те же имена.</summary>
    private static IReadOnlyList<string> Foreign(IReadOnlyList<string> lines, IEnumerable<string> names)
    {
        var watch = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var (start, end) = FindBlock(lines);
        var nested = start >= 0 ? NestedLines(lines, start, end) : [];
        var found = new List<string>();

        for (int i = 0; i < lines.Count; i++)
        {
            // Вложенный чужой блок — чужие строки, хоть и внутри нашего.
            if (start >= 0 && i >= start && i <= end && !nested.Contains(i))
                continue;

            foreach (var (address, hostName) in SplitAll(lines[i]))
            {
                if (watch.Contains(hostName))
                    found.Add($"{address} {hostName}");
            }
        }

        return found;
    }

    /// <summary>Адрес и все имена действующей строки (многохостовые строки тоже учитываются).</summary>
    private static IEnumerable<(string Address, string Name)> SplitAll(string line)
    {
        var text = line.Trim().TrimStart('﻿');

        if (text.Length == 0 || text.StartsWith('#'))
            yield break;

        var hash = text.IndexOf('#');

        if (hash >= 0)
            text = text[..hash];

        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length < 2 || !IPAddress.TryParse(parts[0], out _))
            yield break;

        for (int i = 1; i < parts.Length; i++)
            yield return (parts[0], parts[i]);
    }

    /// <summary>Адрес и первое имя действующей строки; <c>null</c> — не запись.</summary>
    private static (string Address, string Name)? Split(string line)
    {
        var text = line.Trim().TrimStart('﻿');

        if (text.Length == 0 || text.StartsWith('#'))
            return null;

        var hash = text.IndexOf('#');

        if (hash >= 0)
            text = text[..hash];

        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        return parts.Length >= 2 && IPAddress.TryParse(parts[0], out _)
            ? (parts[0], parts[1])
            : null;
    }

    /// <summary>Адрес и первое имя выключенной строки; <c>null</c> — не выключенная запись.</summary>
    /// <remarks>
    /// Под решёткой должны стоять адрес и имя, иначе это настоящий комментарий —
    /// заголовок нашего блока, подпись сервиса.
    /// </remarks>
    private static (string Address, string Name)? SplitDisabled(string line)
    {
        var text = line.Trim().TrimStart('﻿');

        return text.StartsWith('#') ? Split(text.TrimStart('#')) : null;
    }

    /// <summary>
    /// Включает или выключает имена в названных строках — решёткой в начале строки.
    /// </summary>
    /// <param name="targets">Номер строки из <see cref="HostsEntry.Line"/> и имя в ней.</param>
    /// <returns>Путь к копии и сколько имён сменило состояние.</returns>
    /// <remarks>
    /// <para>
    /// Заведено 19.10 под редизайн раздела: выключенная запись лежит в файле
    /// и возвращается одним нажатием — так пин снимают на время, для замера
    /// A/B/A, не набирая потом адрес заново.
    /// </para>
    /// <para>
    /// Имя, а не строка: в строке их бывает несколько, и выключить
    /// <c>t.me</c> не значит выключить соседний <c>api.telegram.org</c>.
    /// Выбранные имена тогда уходят отдельной строкой сразу под прежней,
    /// с тем же адресом и подписью.
    /// </para>
    /// <para>
    /// Строка правится по свежему разбору; имя, которого в ней уже нет, пропускается —
    /// между показом и нажатием файл мог переписать кто угодно.
    /// </para>
    /// </remarks>
    public static (string Backup, int Changed) SetEnabled(
        IReadOnlyCollection<(int Line, string Name)> targets,
        bool enabled,
        string? path = null)
    {
        lock (FileLock)
        {
            var target = path ?? HostsFile.DefaultPath;
            var content = File.ReadAllLines(target).ToList();

            var entries = ParseLines(content).ToDictionary(e => e.Line);
            int changed = 0;

            // С конца: вставленная строка не должна сдвигать ещё не тронутые.
            foreach (var group in targets.GroupBy(t => t.Line).OrderByDescending(g => g.Key))
            {
                if (!entries.TryGetValue(group.Key, out var entry) || entry.Enabled == enabled)
                    continue;

                var wanted = group.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var picked = entry.Names.Where(wanted.Contains).ToList();
                var rest = entry.Names.Where(n => !wanted.Contains(n)).ToList();

                if (picked.Count == 0)
                    continue;

                changed += picked.Count;

                if (rest.Count == 0)
                {
                    content[group.Key] = Format(enabled, entry.Address, entry.Names, entry.Note);
                    continue;
                }

                content[group.Key] = Format(entry.Enabled, entry.Address, rest, entry.Note);
                content.Insert(group.Key + 1, Format(enabled, entry.Address, picked, entry.Note));
            }

            if (changed == 0)
                return (string.Empty, 0);

            var backup = Backup(target);
            Write(target, content);
            return (backup, changed);
        }
    }

    private static string Format(bool enabled, string address, IEnumerable<string> names, string? note) =>
        (enabled ? string.Empty : "# ") + address + " " + string.Join(' ', names)
        + (note is { } text ? " # " + text : string.Empty);

    private static string Backup(string path)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = $"{path}.netzapret-{stamp}.bak";

        // Две правки в одну секунду не должны перезаписывать копию от первой правки.
        for (int n = 2; File.Exists(backup) && n < 100; n++)
            backup = $"{path}.netzapret-{stamp}-{n}.bak";

        File.Copy(path, backup, overwrite: true);
        PruneBackups(path);
        return backup;
    }

    /// <summary>Сколько последних копий hosts хранить сверх самой первой.</summary>
    internal const int BackupsKept = 3;

    /// <summary>
    /// Убирает лишние копии hosts: остаются самая первая и
    /// <see cref="BackupsKept"/> последних.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Копия делается перед каждой записью, а убирать их было некому: каждый
    /// поставленный или снятый пин добавлял файл в системную папку. 07.10
    /// пользователь нашёл рядом с hosts шесть копий за 11 секунд — «кто все
    /// эти хосты».
    /// </para>
    /// <para>
    /// Первая — hosts до первой правки NetZapret, единственная, по которой
    /// можно вернуть всё как было, поэтому она остаётся. Последние — откат
    /// недавней правки. Промежуточные не нужны никому. Порядок — по имени:
    /// метка времени в нём идёт от года к секунде, и порядок строк совпадает
    /// с порядком времени. Удаляются только файлы ровно нашего вида, с меткой
    /// времени: маска «hosts.netzapret-*» захватила бы любой файл с таким
    /// началом, а папка системная.
    /// </para>
    /// <para>
    /// Не удалось удалить — не беда: запись hosts важнее уборки.
    /// </para>
    /// </remarks>
    internal static void PruneBackups(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            var ours = new System.Text.RegularExpressions.Regex(
                "^" + System.Text.RegularExpressions.Regex.Escape(name) + @"\.netzapret-(\d{8}-\d{6})(?:-(\d+))?\.bak$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(500));

            // Сортируем по (метка времени, номер суффикса), где отсутствие суффикса = 1:
            // лексикографически «-2.bak» стояло бы раньше «.bak» (ASCII '-' < '.') и
            // могло бы занять место «самой первой» копии, удалив оригинал до NetZapret.
            var copies = Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(path))!, name + ".netzapret-*")
                .Select(file => (File: file, Match: ours.Match(Path.GetFileName(file))))
                .Where(x => x.Match.Success)
                .OrderBy(x => x.Match.Groups[1].Value, StringComparer.Ordinal)
                .ThenBy(x => x.Match.Groups[2].Success && int.TryParse(x.Match.Groups[2].Value, out var n) ? n : 1)
                .Select(x => x.File)
                .ToList();

            foreach (var stale in copies.Skip(1).SkipLast(BackupsKept))
            {
                try
                {
                    File.Delete(stale);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Записывает файл без BOM и с концами строк Windows.
    /// </summary>
    /// <remarks>
    /// BOM в hosts ломает разбор первой строки у части программ, а сам файл
    /// исторически ASCII с CRLF. Отступать от этого нам незачем.
    /// </remarks>
    private static void Write(string path, IReadOnlyList<string> lines)
    {
        var content = string.Join("\r\n", lines) + "\r\n";

        // Метка порядка байтов срезается, а не сохраняется. File.ReadAllLines
        // оставляет её в первой строке как обычный символ, и запись возвращала
        // её на место — перед прежней. В этом файле их накопилось уже
        // восемнадцать: каждая правка добавляла ещё одну.
        File.WriteAllText(path, content.TrimStart('﻿'), new UTF8Encoding(false));
    }

    /// <summary>Сбрасывает кэш DNS; без этого правка не вступит в силу.</summary>
    /// <remarks>
    /// Windows держит разрешённые имена с большим сроком жизни, и записи
    /// из hosts в том числе. Без сброса человек правит файл, ничего
    /// не меняется, и он справедливо решает, что редактор не работает.
    /// </remarks>
    public static bool FlushDns()
    {
        if (!OperatingSystem.IsWindows())
            return PlatformServices.Dns?.FlushCache() ?? false;

        try
        {
            var ipconfig = Path.Combine(Environment.SystemDirectory, "ipconfig.exe");
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = File.Exists(ipconfig) ? ipconfig : "ipconfig",
                Arguments = "/flushdns",
                UseShellExecute = false,
                CreateNoWindow = true,
            });

            if (process is null)
                return false;

            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception) { }
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary><see cref="FlushDns"/> не в своём потоке — для окна.</summary>
    /// <remarks>
    /// Окно звало его прямо из обработчиков кнопок, и поток окна стоял
    /// в <c>WaitForExit</c>, пока ipconfig не выйдет: замер 05.11 — 21–96 мс
    /// на тёплой машине, срок — до 10 с. Это и есть «окно ждало — не процессор»
    /// в журнале сторожа. Итог сброса окну не нужен: пин уже записан, а кэш
    /// Windows сбросится чуть позже.
    /// </remarks>
    public static Task<bool> FlushDnsAsync() => Task.Run(FlushDns);
}
