using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Profiles;
using NetZapret.Core.Programs;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>Отпечаток файлов, от которых зависит пересборка «Маршрутов».</summary>
internal readonly record struct RoutesStamp(
    DateTime SettingsUtc,
    long SettingsLength,
    DateTime RulesUtc,
    long RulesLength,
    DateTime HostsUtc,
    long HostsLength,
    DateTime PresetUtc,
    long PresetLength,
    DateTime OwnDirUtc,
    DateTime ProgramsDirUtc,
    DateTime ProfilesIndexUtc,
    long ProfilesIndexLength);

/// <summary>
/// Всё, что «Маршруты» читают с диска для одной пересборки, — прочитанное в фоне.
/// </summary>
/// <param name="PinZones">Зоны строк по ключу — для пометки пинов: их чтение — сотня файлов списков.</param>
internal sealed record RoutesData(
    AppSettings Settings,
    string? ZapretRoot,
    UserRulesFile Rules,
    ZapretPreset? Preset,
    PresetZones? Zones,
    IReadOnlyDictionary<string, string>? Providers,
    RuleEngine Engine,
    IReadOnlyList<string> Problems,
    IReadOnlyList<(ServiceDefinition Service, IReadOnlyList<ServiceRouting.PartStatus> Parts)> Services,
    IReadOnlyList<string> Pins,
    IReadOnlyDictionary<string, IReadOnlyList<string>> PinZones,
    IReadOnlyList<RouteClash> Clashes,
    RouteShadowReport ShadowReport,
    IReadOnlyDictionary<string, (IReadOnlyList<string> Zones, int AddressCount)> OwnListsInfo,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ProgramListLines,
    IReadOnlyDictionary<string, BitmapSource?> ProgramIconsByKey,
    IReadOnlyList<NetworkProfileSummary> Profiles,
    string? PresetPath,
    RoutesStamp Stamp,
    DateTime ReadAtUtc);

/// <summary>
/// Пересборка «Маршрутов»: чтение в фоне, строки — в потоке окна.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 13.10: «выноси». Сторож подвисаний писал по разделу «поток окна
/// был занят» 470–916 мс на каждую смену маршрута — и до переделки
/// раздела карточками (18:07, 791 мс), и после. Карточки при пересборке
/// с тех пор не трогаются (раскладка 0 мс), а время уходило на чтение:
/// правила со списками, пресет с его списками, модули lua, hosts и зоны
/// сотни списков для пинов — всё в потоке окна.
/// </para>
/// <para>
/// Пересборок подряд бывает несколько (смена маршрута, следом значок,
/// следом отбор) — показывается последняя: <see cref="_reading"/>.
/// </para>
/// </remarks>
public partial class RoutesView
{
    /// <summary>Номер пересборки: прочитанное для устаревшей не показывается.</summary>
    private int _reading;

    private static RoutesView? _shared;

    /// <summary>Прочитанное заранее, при запуске окна (<see cref="Prepare"/>); <c>null</c> — нет или уже взято.</summary>
    private static Task<RoutesData>? _early;

    /// <summary>
    /// Читает «Маршруты» заранее, в фоне, через пару секунд после запуска окна.
    /// </summary>
    /// <remarks>
    /// Первое чтение после запуска — холодное: разбор правил, пресета и списков
    /// впервые, файлы не в кэше. В тесте 13.10 первые карточки появлялись через
    /// 4,1 с против 0,3 с у повторного чтения, и всё это время раздел стоял
    /// пустым с «Читаю маршруты…» (владелец: «не нравится, как выглядит»).
    /// Через две секунды после запуска — чтобы не отнимать диск у запуска
    /// самого окна и движков.
    /// </remarks>
    public static void Prepare() =>
        _early = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            return ReadAll();
        });

    /// <summary>
    /// Запускает фоновый прогрев «Маршрутов», если раздел ещё не создан и прогрев не идёт
    /// (для первого открытия окна из <c>--tray</c> и после <see cref="Release"/>).
    /// </summary>
    public static void PrepareIfNeeded()
    {
        if (_shared is not null || Volatile.Read(ref _early) is not null)
            return;

        Prepare();
    }

    /// <summary>
    /// Раскодирует значки с диска здесь, в фоне, — сборка строк берёт их из памяти.
    /// </summary>
    /// <remarks>
    /// Первая сборка строк после запуска читала с диска и раскодировала сотню
    /// значков в потоке окна: одна операция на 0,78 с в тесте 13.10. Значки
    /// заморожены (SiteIcons.Decode) — раскодированные в фоне годятся окну.
    /// Имя — то же, что берёт строка (Row) и свой список (OwnRows).
    /// </remarks>
    private static void WarmIcons(RoutesData data)
    {
        var hosts = data.Services
            .SelectMany(s => s.Parts)
            .Select(part => (part.Example ?? part.Part.Name).TrimStart('*', '.'))
            .Concat(data.Rules.Entries
                .Where(e => e.Match == MatchKind.Domain)
                .Select(e => e.Value.TrimStart('*', '.')))
            .Concat(data.OwnListsInfo
                .Select(pair => pair.Value.Zones.FirstOrDefault() ?? OwnLists.NameOf(pair.Key)));

        foreach (var host in hosts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (host.Contains('.') && AddressInput.Normalize(host) is null)
                SiteIcons.Cached(host);
        }
    }

    /// <summary>
    /// Раздел один на всё время работы окна — заходы в него не строят карточки заново.
    /// </summary>
    /// <remarks>
    /// Владелец 13.10: «мне не нравится, как выглядит „читаю маршруты“». Новый
    /// раздел на каждый заход строил сотню карточек с нуля: первая порция —
    /// одна раскладка на 0,19–0,34 с в тесте, у владельца сторож подвисаний
    /// писал 0,38–0,84 с на заходе. Тот же раздел при повторном показе
    /// перечитывает правила в фоне (показ → Reload) и меняет только
    /// изменившиеся карточки (<see cref="Show"/>), так что прошлый заход
    /// не выдаётся за нынешний. Отбор, поиск и раскрытые папки переживают уход.
    /// <para>
    /// С 21.10 раздел и не отцепляется от окна: у него своё место рядом
    /// с остальными разделами, и уход его прячет (MainWindow.OnSection).
    /// Отцепленный при возврате раскладывался заново целиком: в тесте на
    /// настройках владельца уход 135–197 мс и возврат 0,5–0,8 с, у владельца
    /// сторож писал 1,0–1,6 с на возврат; спрятанный — 4–72 мс.
    /// </para>
    /// </remarks>
    /// <param name="host">Место раздела в окне.</param>
    public static RoutesView Shared(System.Windows.Controls.ContentControl host)
    {
        // В тестах и при повторном создании окна на другом диспетчере статический
        // экземпляр от чужого/завершённого Dispatcher нельзя прицеплять к новому host.
        if (_shared is not null
            && (_shared.Dispatcher != host.Dispatcher
                || _shared.Dispatcher.HasShutdownStarted
                || _shared.Dispatcher.HasShutdownFinished))
        {
            Themes.Changed -= _shared.OnThemeChanged;
            _shared = null;
        }

        _shared ??= new RoutesView();

        // Окно пересоздано (раздел остался в прежнем) — отцепить, иначе WPF
        // не даст поставить его в новое: у элемента один родитель. Своё место
        // не трогаем — в этом и смысл.
        if (_shared.Parent is System.Windows.Controls.ContentControl old && old != host)
            old.Content = null;

        if (host.Content != _shared)
            host.Content = _shared;

        return _shared;
    }

    /// <summary>
    /// Отпустить общий раздел — окно закрыто по-настоящему (MainWindow.Release, 15.10).
    /// </summary>
    /// <remarks>
    /// Раздел живёт статически ради быстрых заходов, и после закрытия окна
    /// он держал бы сотню карточек и прочитанные правила. Новое окно построит
    /// новый — прочитанные в фоне правила к тому времени дёшевы (общие списки).
    /// </remarks>
    public static void Release()
    {
        if (_shared is { } shared)
        {
            Themes.Changed -= shared.OnThemeChanged;
            shared._reading++;
            shared._fill++;
            CancelSafely(Interlocked.Exchange(ref shared._icons, null));

            if (shared.Dispatcher.CheckAccess())
            {
                shared._searchDebounce.Stop();
                shared.StopHover();
                shared.ClearMark();

                if (shared.Parent is System.Windows.Controls.ContentControl host)
                    host.Content = null;
            }
        }

        _shared = null;
        _early = null;
    }

    private void Reload() => _ = ReloadAsync();

    private async Task ReloadAsync()
    {
        int reading = ++_reading;
        var statusBefore = Status.Text;

        // Прочитанное заранее — показать сразу (в том числе если прогрев ещё в полёте,
        // чтобы не запускать второй параллельный ReadAll поверх уже идущего).
        // Если с момента прогрева ни один файл настроек/правил/hosts/списков не менялся
        // и прогрев свежий, повторный полный ReadAll не запускаем.
        var early = Interlocked.Exchange(ref _early, null);
        if (early is not null && !early.IsFaulted && !early.IsCanceled)
        {
            RoutesData? prefetched = null;
            try
            {
                // При самом первом показе даём кадру завершить InitializeComponent и
                // смену видимости, чтобы раскладка карточек не накладывалась на них
                // в один длинный синхронный тик (1,6 с в отчёте 03.12).
                if (_cards.Count == 0 && early.IsCompletedSuccessfully)
                {
                    await Dispatcher.Yield(DispatcherPriority.Render);

                    if (reading != _reading || !IsVisible)
                        return;
                }

                prefetched = await early;
            }
            catch (Exception)
            {
                // Прогрев сорвался — ниже выполним обычное чтение с показом ошибки.
            }

            if (reading != _reading || !IsVisible)
                return;

            if (prefetched is not null)
            {
                Apply(prefetched, statusBefore);
                statusBefore = Status.Text;

                if (DateTime.UtcNow - prefetched.ReadAtUtc < TimeSpan.FromMinutes(5))
                {
                    var currentStamp = await Task.Run(() => CurrentStamp(prefetched.PresetPath));
                    if (reading != _reading || !IsVisible || currentStamp == prefetched.Stamp)
                        return;
                }
            }
        }

        RoutesData data;

        try
        {
            data = await Task.Run(ReadAll);
        }
        catch (Exception ex)
        {
            if (reading == _reading && IsVisible)
                Status.Text = "Правила не читаются: " + ex.GetBaseException().Message;

            return;
        }

        if (reading != _reading || !IsVisible)
            return;

        Apply(data, statusBefore);
    }

    private static (DateTime WriteUtc, long Length) FileStamp(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return default;

        try
        {
            var info = new System.IO.FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
        }
        catch (Exception)
        {
            return default;
        }
    }

    private static DateTime DirStamp(string path)
    {
        try
        {
            if (!System.IO.Directory.Exists(path))
                return default;

            var newest = System.IO.Directory.GetLastWriteTimeUtc(path);
            foreach (var file in System.IO.Directory.EnumerateFiles(path))
            {
                var wt = System.IO.File.GetLastWriteTimeUtc(file);
                if (wt > newest)
                    newest = wt;
            }

            return newest;
        }
        catch (Exception)
        {
            return default;
        }
    }

    private static RoutesStamp CurrentStamp(string? presetPath)
    {
        var (sUtc, sLen) = FileStamp(AppSettings.DefaultPath);
        var (rUtc, rLen) = FileStamp(UserRulesFile.DefaultPath);
        var (hUtc, hLen) = FileStamp(HostsFile.DefaultPath);
        var (pUtc, pLen) = FileStamp(presetPath);
        var (prUtc, prLen) = FileStamp(NetworkProfileStore.IndexPath());
        return new RoutesStamp(
            sUtc, sLen,
            rUtc, rLen,
            hUtc, hLen,
            pUtc, pLen,
            DirStamp(System.IO.Path.Combine("config", "lists", "own")),
            DirStamp(System.IO.Path.Combine("config", "lists", "programs")),
            prUtc, prLen);
    }

    /// <summary>Читает всё для пересборки — без обращения к окну.</summary>
    private static RoutesData ReadAll()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var zapretRoot = ZapretPaths.Discover()?.Root;
        var userRules = UserRulesFile.Load();

        ZapretPreset? preset = null;
        string? presetPath = null;
        PresetZones? zones = null;
        IReadOnlyDictionary<string, string>? providers = null;

        try
        {
            if (settings.PresetName is { } name && ZapretPaths.FindPreset(name) is { } path)
            {
                presetPath = path;
                preset = new PresetReader().Load(path);
            }

            zones = preset is null ? null : PresetZones.Build(preset, zapretRoot);

            providers = ZapretPaths.Discover() is { } install
                ? LuaModules.Providers(LuaModules.Scan(install.LuaDirectory))
                : null;
        }
        catch (Exception)
        {
            // Испорченный пресет не повод не показать маршруты: подпись
            // просто скажет, что чинить имя нечем.
        }

        var engine = RuleSetLoader.LoadFor(settings);
        var problems = RuleSetExpander.Expand(engine.RuleSet, zapretRoot);

        var services = ServiceCatalog.All
            .Select(service => (service, ServiceRouting.Describe(service, engine, zapretRoot, userRules)))
            .ToList();

        // Свои списки (OwnLists) читаем один раз в фоне и делим на домены и адреса:
        // раньше OwnRows читал каждый из сотни файлов дважды прямо в потоке окна.
        var ownListsInfo = new Dictionary<string, (IReadOnlyList<string> Zones, int AddressCount)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in userRules.Entries)
        {
            if (entry.Match != MatchKind.HostList || !OwnLists.IsOwn(entry.Value) || ProgramRoutes.IsProgramList(entry.Value))
                continue;

            if (ownListsInfo.ContainsKey(entry.Value))
                continue;

            var names = OwnLists.Names(entry.Value);
            var ownZones = new List<string>(names.Count);
            int addrCount = 0;

            foreach (var n in names)
            {
                if (AddressInput.Normalize(n) is not null)
                    addrCount++;
                else
                    ownZones.Add(n);
            }

            ownListsInfo[entry.Value] = (ownZones, addrCount);
        }

        // Списки доменов/адресов папок программ и гибридных правил MatchKind.Process → Proxy читаем в фоне.
        var programListLines = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var listPrograms = settings.ProgramRoutes.Select(p => p.Program)
            .Concat(userRules.Entries
                .Where(e => e.Match == MatchKind.Process && !e.Off && e.Mode == RoutingMode.Proxy)
                .Select(e => e.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var programName in listPrograms)
        {
            var domainsPath = ProgramRoutes.DomainsPath(programName);
            if (!programListLines.ContainsKey(domainsPath))
                programListLines[domainsPath] = ProgramRoutes.Entries(domainsPath);

            var addressesPath = ProgramRoutes.AddressesPath(programName);
            if (!programListLines.ContainsKey(addressesPath))
                programListLines[addressesPath] = ProgramRoutes.Entries(addressesPath);
        }

        // Перебор ~250 процессов Windows (RunningPrograms.List) и извлечение/запись
        // значков программ (SHGetFileInfo + PNG) — в фоне, без блокировки окна.
        var programNames = settings.ProgramRoutes.Select(p => p.Program)
            .Concat(userRules.Entries.Where(e => e.Match == MatchKind.Process).Select(e => e.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var programIcons = ResolveProgramIcons(programNames);

        IReadOnlyList<string> pins;

        try
        {
            pins = HostsEditor.Pins().Keys.ToList();
        }
        catch (Exception)
        {
            // Нечитаемый hosts не повод не показать раздел.
            pins = [];
        }

        // Зоны — только если есть что помечать: без пинов сотня списков не нужна.
        var pinZones = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        if (pins.Count > 0)
        {
            var keys = services
                .SelectMany(s => s.Item2)
                .Where(part => !part.Part.ByAddress && !part.Part.Bulk)
                .Select(part => RouteKeys.Make(RouteKeys.HostList, part.Part.List))
                .Concat(userRules.Entries
                    .Where(e => e.Match == MatchKind.Domain || (e.Match == MatchKind.HostList && OwnLists.IsOwn(e.Value)))
                    .Select(e => RouteKeys.Make(RouteKeys.Own, e.Value)));

            foreach (var key in keys.Distinct(StringComparer.Ordinal))
            {
                if (key.StartsWith(RouteKeys.Own + "|", StringComparison.Ordinal)
                    && ownListsInfo.TryGetValue(key[(RouteKeys.Own.Length + 1)..], out var cachedOwn))
                {
                    pinZones[key] = cachedOwn.Zones;
                }
                else
                {
                    pinZones[key] = RouteKeys.Zones(key, zapretRoot);
                }
            }
        }

        IReadOnlyList<RouteClash> clashes;

        try
        {
            clashes = RouteClashes.FromRules(userRules.Entries, pins, openToDesync: HostsEditor.DesyncPins());
        }
        catch (Exception)
        {
            clashes = [];
        }

        RouteShadowReport shadowReport;

        try
        {
            shadowReport = RouteShadowing.Analyze(engine.RuleSet, userRules.Entries);
        }
        catch (Exception)
        {
            shadowReport = RouteShadowReport.Empty;
        }

        IReadOnlyList<NetworkProfileSummary> profiles;
        try
        {
            profiles = NetworkProfileStore.ListSummaries(settings, userRules.Entries);
        }
        catch (Exception)
        {
            profiles = [new NetworkProfileSummary(NetworkProfileStore.DefaultId, NetworkProfileStore.DefaultName, true, string.Empty, userRules.Entries.Count, DateTime.UtcNow)];
        }

        var data = new RoutesData(
            settings, zapretRoot, userRules, preset, zones, providers, engine, problems,
            services, pins, pinZones, clashes, shadowReport, ownListsInfo, programListLines, programIcons,
            profiles, presetPath, CurrentStamp(presetPath), DateTime.UtcNow);

        WarmIcons(data);

        return data;
    }

    private static readonly object ProgramPathsLock = new();

    private static Dictionary<string, BitmapSource?> ResolveProgramIcons(IReadOnlyList<string> values)
    {
        var icons = new Dictionary<string, BitmapSource?>(values.Count, StringComparer.OrdinalIgnoreCase);
        if (values.Count == 0)
            return icons;

        Dictionary<string, string>? runningPaths = null;
        bool needRunning = values.Any(v => !v.Contains('\\'));

        if (needRunning)
        {
            lock (ProgramPathsLock)
            {
                if (_programPaths is null || DateTime.UtcNow - _programPathsAt > TimeSpan.FromSeconds(30))
                {
                    _programPaths = RunningPrograms.List()
                        .GroupBy(program => program.Name, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.First().Path, StringComparer.OrdinalIgnoreCase);
                    _programPathsAt = DateTime.UtcNow;
                }

                runningPaths = _programPaths;
            }
        }

        foreach (var value in values)
        {
            icons[value] = value.Contains('\\')
                ? ProgramIcons.Of(value)
                : runningPaths is not null && runningPaths.TryGetValue(value, out var path)
                    ? ProgramIcons.Remember(value, path)
                    : ProgramIcons.Saved(value);
        }

        return icons;
    }
}
