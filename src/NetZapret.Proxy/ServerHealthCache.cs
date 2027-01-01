using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>
/// Запоминает результаты проверки серверов между заходами в меню.
/// </summary>
/// <remarks>
/// <para>
/// Проверка четырнадцати серверов идёт десятки секунд, из которых почти всё
/// время занимают мёртвые: живые отвечают за сотни миллисекунд, мёртвые
/// выбирают таймаут целиком. Повторять это при каждом заходе в список,
/// чтобы получить те же цифры, — плата ни за что.
/// </para>
/// <para>
/// Записи стареют: сервер мог лечь или подняться, и вчерашний замер выдавать
/// за нынешний нельзя. Поэтому у каждой стоит время, а меню показывает,
/// насколько она свежа, и позволяет перепроверить.
/// </para>
/// </remarks>
public sealed record ServerHealth
{
    public required string Tag { get; init; }

    public required bool Success { get; init; }

    /// <summary>Отклик в миллисекундах; <c>null</c> — не измерен.</summary>
    public double? LatencyMs { get; init; }

    public required DateTimeOffset CheckedAt { get; init; }

    /// <summary>
    /// Сколько проверок подряд не прошло; ноль — последняя удалась.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Считается затем, чтобы отличить разовый отказ от смерти. Разовый
    /// случается и у исправного сервера — сеть моргнула, узел перегружен, —
    /// и выводить его из автоподбора по одной неудаче значило бы
    /// разбрасываться теми немногими, что ещё живы.
    /// </para>
    /// <para>
    /// Ведётся самим кэшем, а не тем, кто пишет замер: пишут двое — вкладка
    /// VPN и сторож надзора (с 30.09), — и считать streak в каждом порознь
    /// значило бы завести расходящиеся счётчики.
    /// </para>
    /// </remarks>
    public int Failures { get; init; }

    /// <summary>Исходы последних проверок, новые в конце; не больше <see cref="ServerHealthCache.RecentSize"/>.</summary>
    /// <remarks>
    /// Нужны, чтобы узнать «мигающий» сервер. Счёт промахов подряд его не ловит:
    /// ОБС у SecureWay (замер 29.09) отвечали 2–3 раза из 5 вперемешку, и три
    /// промаха подряд у них не случались.
    /// </remarks>
    public IReadOnlyList<bool> Recent { get; init; } = Array.Empty<bool>();

    /// <summary>Когда была каждая из <see cref="Recent"/>, в том же порядке.</summary>
    /// <remarks>
    /// С 07.10 — чтобы забывать старые замеры по одному, а не всю память разом
    /// (владелец: «можно сделать так чтобы подчищало именно старые замеры а не
    /// всю память?»). В записях до того времени нет; им достаётся время
    /// последней проверки (<see cref="ServerHealthCache.Times"/>) — раньше
    /// неё они были наверняка, так что уйдут не позже срока.
    /// </remarks>
    public IReadOnlyList<DateTimeOffset> RecentAt { get; init; } = Array.Empty<DateTimeOffset>();

    /// <summary>
    /// Отвечает через раз: из последних проверок (не меньше пяти) удачных меньше 80 %.
    /// </summary>
    /// <remarks>
    /// Хотя бы один ответ обязателен (12.10): сервер, не ответивший ни разу,
    /// — не «через раз», а мёртвый. Прежде у ОБС с «0 %» стояло жёлтое
    /// «через раз», а у соседа с «80 %» и промахом последней — красное
    /// «не отвечает», и владелец спросил, почему 0 % жёлтый, а 80 % красный.
    /// Из автоподбора мёртвый уходит и так — по промахам подряд (<see cref="Failures"/>).
    /// </remarks>
    public bool Flaky
    {
        get
        {
            int answered = Recent.Count(ok => ok);
            return Recent.Count >= 5 && answered > 0 && answered * 5 < Recent.Count * 4;
        }
    }

    /// <summary>
    /// Надёжность: сколько процентов последних проверок прошли; <c>null</c> —
    /// проверок меньше <see cref="ReliabilityMinimum"/>.
    /// </summary>
    /// <remarks>
    /// Владелец 12.10: «каждому серверу выведем справа процент его надёжности,
    /// как часто он отвечает». Считается по тем же исходам, что «через раз»
    /// (<see cref="Flaky"/>), — по одной-двум проверкам процент значил бы
    /// «повезло» или «не повезло», а не надёжность.
    /// </remarks>
    public int? Reliability => Recent.Count < ReliabilityMinimum
        ? null
        : (int)Math.Round(100.0 * Recent.Count(ok => ok) / Recent.Count);

    public const int ReliabilityMinimum = 3;

    /// <summary>
    /// Нужен ли этому серверу REALITY постквантовый ключ <c>X25519MLKEM768</c>
    /// (определено автоподбором пробника); <c>null</c> — не определялось.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RealityMlkem { get; init; }

    public TimeSpan Age => DateTimeOffset.Now - CheckedAt;
}

/// <remarks>
/// <para>
/// Пишут в файл двое: окно (замеры вкладки VPN) и надзор (проверки сторожа,
/// с 30.09). Каждый держит свою копию в памяти, и прежде сохранение писало
/// её целиком — чужие записи, сделанные после чтения, пропадали молча.
/// Поэтому копия помнит не только итог, но и что в неё записали
/// (<see cref="_pending"/>), а <see cref="Save"/> под общей блокировкой
/// перечитывает файл и повторяет свои записи поверх — как журнал, а не как
/// снимок. Запись — через временный файл: читающий не увидит обрезанного.
/// </para>
/// </remarks>
public sealed class ServerHealthCache
{
    private readonly object _sync = new();
    private readonly object _saveLock = new();
    private readonly Dictionary<string, ServerHealth> _entries;

    /// <summary>Записи этой копии, ещё не сохранённые, — в порядке поступления.</summary>
    private readonly List<ServerHealth> _pending = [];

    /// <summary>Чем ограничил <see cref="KeepOnly"/>; <c>null</c> — не ограничивал.</summary>
    private HashSet<string>? _keep;

    private ServerHealthCache(Dictionary<string, ServerHealth> entries)
    {
        _entries = entries;
    }

    /// <summary>
    /// Общая для окна и надзора блокировка файла. Local — сессия одна:
    /// надзор запускается окном под тем же пользователем.
    /// </summary>
    private const string GateName = @"Local\NetZapret.ServerHealth";

    /// <summary>
    /// Берёт блокировку; не дождался за пару секунд — работает без неё.
    /// </summary>
    /// <remarks>
    /// Замеры — вспомогательные цифры: лучше изредка потерять одну запись,
    /// чем повесить сторожа или окно на чужой блокировке.
    /// </remarks>
    private static IDisposable Gate()
    {
        Mutex? mutex = null;

        try
        {
            mutex = new Mutex(false, GateName);

            if (mutex.WaitOne(TimeSpan.FromSeconds(2)))
                return new Held(mutex);
        }
        catch (AbandonedMutexException)
        {
            // Прежний владелец умер, держа блокировку, — теперь она наша.
            return new Held(mutex);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            // Окно с правами администратора создало мьютекс, а nz запущен без
            // повышения: работаем без общей блокировки, запись всё равно атомарная.
            mutex?.Dispose();
            return new Held(null);
        }

        mutex.Dispose();
        return new Held(null);
    }

    private sealed class Held(Mutex? mutex) : IDisposable
    {
        public void Dispose()
        {
            if (mutex is null)
                return;

            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
            finally
            {
                mutex.Dispose();
            }
        }
    }

    public static string DefaultPath => AppPaths.RuntimePath("server-health.json");

    public IReadOnlyDictionary<string, ServerHealth> Entries
    {
        get
        {
            lock (_sync)
                return new Dictionary<string, ServerHealth>(_entries, StringComparer.Ordinal);
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
                return _entries.Count;
        }
    }

    /// <summary>Возраст самой старой записи — по ней и судят о свежести.</summary>
    /// <remarks>
    /// По старейшей, а не по средней: пока хоть один сервер помнится
    /// со вчера, показывать список как свежий нельзя.
    /// </remarks>
    public TimeSpan? OldestAge
    {
        get
        {
            lock (_sync)
                return _entries.Count == 0 ? null : _entries.Values.Max(e => e.Age);
        }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ServerHealthCache Empty() => new(new Dictionary<string, ServerHealth>(StringComparer.Ordinal));

    public static ServerHealthCache Load(string? path = null)
    {
        using var gate = Gate();

        return new ServerHealthCache(Read(path ?? DefaultPath));
    }

    private static Dictionary<string, ServerHealth> Read(string target, bool throwOnBusy = false)
    {
        if (!File.Exists(target))
            return new(StringComparer.Ordinal);

        try
        {
            var raw = Core.AtomicFile.ReadAllTextWithRetry(target, attempts: 4, delayMs: 20);
            var list = JsonSerializer.Deserialize<List<ServerHealth>>(raw, Options);
            var map = new Dictionary<string, ServerHealth>(StringComparer.Ordinal);
            if (list is not null)
            {
                // Не ToDictionary: случайный дубль тега не должен ронять чтение и стирать весь кэш.
                foreach (var entry in list)
                {
                    if (!string.IsNullOrEmpty(entry.Tag))
                        map[entry.Tag] = entry;
                }
            }

            return map;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (throwOnBusy && (ex is IOException or UnauthorizedAccessException))
        {
            // При записи поверх (Save/Prune/Forget) временная блокировка файла не должна
            // восприниматься как пустой кэш — иначе перезапись сотрёт всю историю замеров.
            throw;
        }
        catch (Exception)
        {
            // Испорченный или несовместимый файл — не повод падать:
            // это всего лишь запомненные цифры, они соберутся заново.
            return new(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Перечитывает файл, сохраняя свои несохранённые записи поверх.
    /// </summary>
    /// <remarks>
    /// Для вкладки, которая открыта долго: сторож пишет каждую минуту,
    /// и без перечитывания вкладка показывала бы замер часовой давности.
    /// </remarks>
    public void Reload(string? path = null)
    {
        // Сериализуем с Save() под _saveLock, чтобы Reload() не прочитал старый файл
        // с диска прямо перед записью Save() и не затёр свежие записи в памяти.
        lock (_saveLock)
        {
            Dictionary<string, ServerHealth> fresh;

            using (Gate())
                fresh = Read(path ?? DefaultPath);

            lock (_sync)
            {
                ReplayLocked(fresh);
                ReplaceLocked(fresh);
            }
        }
    }

    /// <summary>Повторяет свои записи и чистку поверх прочитанного с диска (вызывать под <see cref="_sync"/>).</summary>
    private void ReplayLocked(Dictionary<string, ServerHealth> entries)
    {
        foreach (var health in _pending)
            Apply(entries, health);

        if (_keep is { } keep)
        {
            foreach (var tag in entries.Keys.Where(t => !keep.Contains(t)).ToList())
                entries.Remove(tag);
        }
    }

    private void ReplaceLocked(Dictionary<string, ServerHealth> entries)
    {
        _entries.Clear();

        foreach (var (tag, health) in entries)
            _entries[tag] = health;
    }

    public ServerHealth? Find(string tag)
    {
        lock (_sync)
            return _entries.GetValueOrDefault(tag);
    }

    /// <summary>
    /// Записывает замер, продолжая счёт неудач подряд.
    /// </summary>
    /// <remarks>
    /// Счёт ведётся здесь, а не у вызывающего: мест записи три, и считать
    /// его в каждом порознь значило бы завести три расходящихся счётчика.
    /// Пришедшее значение <see cref="ServerHealth.Failures"/> игнорируется
    /// намеренно — оно выводится из прежнего состояния, а не задаётся.
    /// </remarks>
    public void Set(ServerHealth health) => Set(health, Core.PhysicalNetwork.Up);

    /// <param name="health">Замер.</param>
    /// <param name="online">Есть ли сеть; спрашивается только о промахе.</param>
    /// <remarks>
    /// Промах без сети не записывается: он не о сервере. 23.10 после сна Wi-Fi
    /// у владельца подключился в 10:27:37, а прогрев движка с 10:26:20 перебрал
    /// все 58 серверов в поисках живого и каждому записал промах; 24.10 таких
    /// ещё 17. К отчёту 24.10 11:50 «мигающими» стали 45 из 58 — и ушли из
    /// автоподбора, хотя на замере в 11:41 ответили 45.
    /// </remarks>
    internal void Set(ServerHealth health, Func<bool> online)
    {
        if (!health.Success && !online())
            return;

        lock (_sync)
        {
            Apply(_entries, health);
            _pending.Add(health);
        }
    }

    private static void Apply(Dictionary<string, ServerHealth> entries, ServerHealth health)
    {
        var previous = entries.GetValueOrDefault(health.Tag);
        int before = previous?.Failures ?? 0;

        var recent = (previous?.Recent ?? Array.Empty<bool>())
            .Append(health.Success)
            .TakeLast(RecentSize)
            .ToList();

        var recentAt = (previous is null ? Array.Empty<DateTimeOffset>() : Times(previous))
            .Append(health.CheckedAt)
            .TakeLast(RecentSize)
            .ToList();

        entries[health.Tag] = health with
        {
            Failures = health.Success ? 0 : before + 1,
            Recent = recent,
            RecentAt = recentAt,
            // Сторож и Clash API не знают о ML-KEM и пишут null — прежнюю
            // пометку автоподбора затирать нельзя, обновляет только явное bool.
            RealityMlkem = health.RealityMlkem ?? previous?.RealityMlkem,
        };
    }

    /// <summary>
    /// Время каждой проверки из <see cref="ServerHealth.Recent"/>; у записей
    /// без времени (до 07.10) недостающее — время последней проверки.
    /// </summary>
    internal static IReadOnlyList<DateTimeOffset> Times(ServerHealth health)
    {
        int missing = health.Recent.Count - health.RecentAt.Count;

        return missing > 0
            ? Enumerable.Repeat(health.CheckedAt, missing).Concat(health.RecentAt).ToList()
            : health.RecentAt.TakeLast(health.Recent.Count).ToList();
    }

    /// <summary>
    /// Забывает проверки старше <paramref name="cutoff"/>; у кого не осталось ни одной — забывает сервер.
    /// </summary>
    /// <returns>Сколько проверок забыто.</returns>
    /// <remarks>
    /// Счёт неудач подряд пересчитывается по оставшимся: давний промах больше
    /// не держит сервер «мёртвым», а давние промахи вперемешку — «нестабильным».
    /// Файл правится под общей блокировкой; копии в памяти окна и надзора
    /// забытого не воскресят — их <see cref="Save"/> повторяет только свои
    /// новые записи.
    /// </remarks>
    public static int Prune(DateTimeOffset cutoff, string? path = null)
    {
        var target = path ?? DefaultPath;

        using var gate = Gate();

        Dictionary<string, ServerHealth> entries;
        try
        {
            entries = Read(target, throwOnBusy: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        int forgotten = 0;
        bool changed = false;

        foreach (var (tag, health) in entries.ToList())
        {
            var times = Times(health);
            var keep = Enumerable.Range(0, health.Recent.Count).Where(i => times[i] >= cutoff).ToList();

            // Ни одной свежей проверки — и задержка, и время последней такие же
            // старые: сервер забывается целиком.
            if (keep.Count == 0 || health.CheckedAt < cutoff)
            {
                forgotten += health.Recent.Count;
                entries.Remove(tag);
                changed = true;
                continue;
            }

            if (keep.Count == health.Recent.Count)
                continue;

            forgotten += health.Recent.Count - keep.Count;
            changed = true;

            var recent = keep.Select(i => health.Recent[i]).ToList();

            entries[tag] = health with
            {
                Recent = recent,
                RecentAt = keep.Select(i => times[i]).ToList(),
                Failures = recent.AsEnumerable().Reverse().TakeWhile(ok => !ok).Count(),
            };
        }

        if (changed)
            Write(target, entries);

        return forgotten;
    }

    /// <summary>
    /// Забывает названные серверы целиком — «Очистить память замеров» у одной подписки.
    /// </summary>
    /// <returns>Сколько серверов было в памяти и забыто.</returns>
    /// <remarks>
    /// Владелец 07.10: «ты не добавил кнопку очистить память для КОНКРЕТНОЙ
    /// подписки. Кнопка в настройках очищает всю память». Двойник — тот же узел
    /// у другого продавца под тем же тегом — забывается вместе: замер у них один.
    /// </remarks>
    public static int Forget(IEnumerable<string> tags, string? path = null)
    {
        var target = path ?? DefaultPath;
        var forget = new HashSet<string>(tags, StringComparer.Ordinal);

        using var gate = Gate();

        Dictionary<string, ServerHealth> entries;
        try
        {
            entries = Read(target, throwOnBusy: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        int removed = entries.Keys.Count(forget.Contains);

        if (removed == 0)
            return 0;

        foreach (var tag in forget)
            entries.Remove(tag);

        Write(target, entries);
        return removed;
    }

    /// <summary>Самая давняя проверка, что ещё в памяти; памяти нет — <c>null</c>.</summary>
    public DateTimeOffset? OldestCheck()
    {
        lock (_sync)
            return _entries.Values.SelectMany(Times).Cast<DateTimeOffset?>().Min();
    }

    /// <summary>Сколько последних исходов помнить.</summary>
    public const int RecentSize = 10;

    /// <summary>Отвечающие через раз (<see cref="ServerHealth.Flaky"/>) — в автоподборе после стабильных.</summary>
    public IReadOnlyCollection<string> Flaky()
    {
        lock (_sync)
            return _entries.Values.Where(e => e.Flaky).Select(e => e.Tag).ToList();
    }

    /// <summary>Теги серверов REALITY, для которых автоподбор запомнил необходимость ML-KEM.</summary>
    public HashSet<string> RealityMlkemTags()
    {
        lock (_sync)
        {
            return _entries.Values
                .Where(e => e.RealityMlkem == true)
                .Select(e => e.Tag)
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Место сервера в очереди автоподбора: отвечающие, при «Сначала стабильные»
    /// за ними мигающие, затем незамеренные и молчащие.
    /// </summary>
    /// <remarks>
    /// С 29.09 мигающие выводились из автоподбора вовсе, как мёртвые. Владелец
    /// 27.10: «почему сервера с желтыми показателями вовсе выключаются из
    /// автовыбора? они просто должны идти после зеленых». 26.10 у TRUST
    /// неровными были почти все страны, и автоподбору оставалось меньше, чем
    /// отвечало. Тот же порядок — у ленты и сортировки вкладки VPN.
    /// </remarks>
    public static int PickRank(ServerHealth? health, bool stableFirst) => health switch
    {
        { Success: true, Flaky: true } when stableFirst => 1,
        { Success: true } => 0,
        null => 2,
        _ => 3,
    };

    /// <summary>
    /// В каком порядке надзор пробует серверы автоподбора: по <see cref="PickRank"/>,
    /// внутри — по последней задержке.
    /// </summary>
    public IReadOnlyList<string> PickOrder(IEnumerable<string> tags, bool stableFirst)
    {
        Dictionary<string, ServerHealth> snapshot;
        lock (_sync)
            snapshot = new Dictionary<string, ServerHealth>(_entries, StringComparer.Ordinal);

        return tags.OrderBy(tag => PickRank(snapshot.GetValueOrDefault(tag), stableFirst))
            .ThenBy(tag => snapshot.GetValueOrDefault(tag) is { Success: true, LatencyMs: { } ms } ? ms : double.MaxValue)
            .ToList();
    }

    /// <summary>
    /// Теги, которые не отвечали <paramref name="times"/> проверок подряд.
    /// </summary>
    /// <remarks>
    /// Нужны сборке конфига: мёртвый сервер в группе автоподбора не бесплатен.
    /// Движок опрашивает его наравне с живыми, а селектор может на нём осесть
    /// и молчать до следующего замера. У владельца 20.09 таких было семеро
    /// из девяти — подписка работала, но еле-еле.
    /// </remarks>
    public IReadOnlyCollection<string> Dead(int times)
    {
        lock (_sync)
        {
            return _entries.Values
                .Where(e => !e.Success && e.Failures >= times)
                .Select(e => e.Tag)
                .ToList();
        }
    }

    /// <summary>Последняя задержка ответивших серверов, мс — по ней автоподбор берёт лучших с входа.</summary>
    public IReadOnlyDictionary<string, double> Latencies()
    {
        lock (_sync)
        {
            return _entries.Values
                .Where(e => e.Success && e.LatencyMs is not null)
                .ToDictionary(e => e.Tag, e => e.LatencyMs!.Value, StringComparer.Ordinal);
        }
    }

    /// <summary>Оставляет только те записи, что относятся к нынешним серверам.</summary>
    /// <remarks>
    /// Подписка меняется, и без чистки файл копил бы записи об исчезнувших
    /// серверах, а по ним потом судили бы о свежести всего списка.
    /// </remarks>
    public void KeepOnly(IEnumerable<string> tags)
    {
        var keep = new HashSet<string>(tags, StringComparer.Ordinal);

        lock (_sync)
        {
            _keep = _keep is null ? keep : _keep.Intersect(keep).ToHashSet(StringComparer.Ordinal);

            foreach (var tag in _entries.Keys.Where(t => !keep.Contains(t)).ToList())
                _entries.Remove(tag);
        }
    }

    /// <summary>Стирает память замеров целиком — кнопкой или по сроку (<see cref="ServerMemory"/>).</summary>
    /// <remarks>
    /// Удаляется сам файл под общей блокировкой. Копии в памяти окна и надзора
    /// его не воскресят: <see cref="Save"/> повторяет поверх файла только свои
    /// новые записи, а не всё, что копия когда-то прочла.
    /// </remarks>
    public static void Clear(string? path = null)
    {
        var target = path ?? DefaultPath;

        using var gate = Gate();

        if (File.Exists(target))
            File.Delete(target);
    }

    /// <summary>
    /// Сохраняет свои записи поверх того, что в файле сейчас.
    /// </summary>
    /// <remarks>
    /// Не снимок копии, а её записи, повторённые на свежепрочитанном файле:
    /// так проверки сторожа, пришедшие после того, как окно прочитало файл,
    /// не затираются замером вкладки — и наоборот.
    /// </remarks>
    public void Save(string? path = null)
    {
        var target = path ?? DefaultPath;

        // Сериализуем сохранения одного экземпляра внутри процесса, чтобы два
        // параллельных Save() не затирали друг другу _pending и итоговый файл.
        lock (_saveLock)
        {
            try
            {
                using var gate = Gate();

                var merged = Read(target, throwOnBusy: true);
                List<ServerHealth> pendingCopy;
                HashSet<string>? keepCopy;

                lock (_sync)
                {
                    pendingCopy = [.. _pending];
                    keepCopy = _keep is null ? null : new HashSet<string>(_keep, StringComparer.Ordinal);
                }

                foreach (var health in pendingCopy)
                    Apply(merged, health);

                if (keepCopy is not null)
                {
                    foreach (var tag in merged.Keys.Where(t => !keepCopy.Contains(t)).ToList())
                        merged.Remove(tag);
                }

                Write(target, merged);

                lock (_sync)
                {
                    // За время дисковой записи могли прийти новые Set() или KeepOnly() — применяем их поверх.
                    int savedCount = pendingCopy.Count;

                    if (_pending.Count > savedCount)
                    {
                        for (int i = savedCount; i < _pending.Count; i++)
                            Apply(merged, _pending[i]);

                        _pending.RemoveRange(0, savedCount);
                    }
                    else
                    {
                        _pending.Clear();
                    }

                    if (ReferenceEquals(_keep, keepCopy) || (_keep is not null && keepCopy is not null && _keep.SetEquals(keepCopy)))
                    {
                        _keep = null;
                    }
                    else if (_keep is { } latestKeep)
                    {
                        foreach (var tag in merged.Keys.Where(t => !latestKeep.Contains(t)).ToList())
                            merged.Remove(tag);
                    }

                    ReplaceLocked(merged);
                }
            }
            catch (Exception)
            {
                // Не сохранилось — переживём: в следующий раз проверим заново.
                // Свои записи копия помнит и повторит при следующем сохранении.
            }
        }
    }

    /// <summary>
    /// Пишет записи через временный файл: читающий без блокировки (или не
    /// дождавшийся её) увидит прежний файл или новый, но не обрезанный.
    /// </summary>
    private static void Write(string target, Dictionary<string, ServerHealth> entries) =>
        Core.AtomicFile.WriteAllText(target, JsonSerializer.Serialize(entries.Values.ToList(), Options));
}
