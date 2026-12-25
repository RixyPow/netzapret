using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>
/// Настройки туннеля отдельным окном.
/// </summary>
/// <remarks>
/// <para>
/// Решение владельца 21.09. Вкладка «VPN» разрослась: выключатель, выбор
/// сервера, автоподбор по зарубежным, добавление подписки, обход туннеля,
/// WARP — и под всем этим список подписок, ради которого на вкладку
/// и заходят. Настройки оттесняли его за нижний край.
/// </para>
/// <para>
/// Разделено по тому, как часто открывают: на вкладке подписки, серверы
/// и замеры, здесь — то, что задают однажды.
/// </para>
/// <para>
/// WARP вернулся на вкладку (01.10): он стал выбором пути — либо WARP, либо
/// подписки, — и его выключатель стоит рядом с подписками, которые он ставит на паузу.
/// </para>
/// <para>
/// Вид взят у клиента Happ, и взято там ровно три приёма. Одна карточка
/// на группу вместо карточки на настройку — наши пять настроек занимали
/// пятьсот точек высоты. Справа состояние, а не действие: кнопка
/// с подписью-действием подводила нас дважды, и оба раза владелец говорил,
/// что нужный вариант пропал. Пояснений в строках нет — им место под
/// значком «i».
/// </para>
/// </remarks>
public partial class TunnelSettingsWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);


    private int _memoryGen;
    private bool _closed;
    private bool _clearingMemory;
    private CancellationTokenSource? _tunnelDesyncPickCts;
    private System.Net.IPAddress? _lanAddress;
    private bool _lanLoaded;
    private bool _lanLoading;
    private AppSettings? _lastSettings;

    /// <summary>Что-нибудь изменилось, и движки стоит перезапустить.</summary>
    public bool Changed { get; private set; }

    public TunnelSettingsWindow()
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        PopulateTunnelServerDesyncRecipes();

        Closed += (_, _) =>
        {
            _closed = true;
            // Только отмена: Dispose() выполняет OnTunnelServerDesyncPick в своём finally,
            // чтобы не получить ObjectDisposedException в параллельном await.
            CancelSafely(Interlocked.Exchange(ref _tunnelDesyncPickCts, null));
        };

        // Не выше рабочей области экрана: при масштабе интерфейса 820 точек
        // окна выходили за край, и низ с кнопкой «Закрыть» уходил под панель
        // задач (владелец, 01.10).
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height - 40);

        Show(AppSettings.Load(AppSettings.DefaultPath));
    }

    /// <summary>
    /// Пояснение под строкой — пустое прячется целиком.
    /// </summary>
    /// <remarks>
    /// Пустая строка с полем сверху всё равно занимает место: строка карточки
    /// выходит выше, а выключатель съезжает ниже названия. Владелец 01.10
    /// увидел это, когда в «Куда идёт трафик» стало две таких строки.
    /// </remarks>
    private static void Line(System.Windows.Controls.TextBlock line, string text)
    {
        line.Text = text;
        line.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Show(AppSettings settings)
    {
        var engines = settings.Engines;
        Word(RefreshNoLiveWord, settings.RefreshSubscriptionWhenNoLiveExits);
        RefreshNoLive.IsChecked = settings.RefreshSubscriptionWhenNoLiveExits;

        Word(RussianWord, engines.IgnoreExclusions);
        Russian.IsChecked = engines.IgnoreExclusions;

        // Имеет смысл только при туннеле: без него везти некуда. Живой
        // выключатель у того, чего нет, обещает действие, которого не будет.
        //
        // С 23.09 — при любом туннеле, а не только забравшем всё: настройка
        // сама отправляет в туннель всё, в том числе при включённом десинке.
        Russian.IsEnabled = engines.Tunnel;

        Line(RussianLine, engines.Tunnel
            ? string.Empty
            : "Действует, когда туннель включён.");

        Status.Text = engines.Complaint ?? string.Empty;

        Word(HideVpnWord, settings.HideVpnFromRussianApps);
        HideVpn.IsChecked = settings.HideVpnFromRussianApps;

        // Сказать, когда включённое ничего не делает: «без исключений»
        // отбрасывает все правила «напрямую», а без туннеля прятать не от чего.
        Line(HideVpnLine, !engines.Tunnel
            ? "Действует, когда туннель включён."
            : engines.IgnoreExclusions && settings.HideVpnFromRussianApps
                ? "Сейчас не действует: включено «Игнорировать исключения»."
                : string.Empty);


        Word(ReplaceWord, settings.ReplaceSilentServer);
        Replace.IsChecked = settings.ReplaceSilentServer;

        // Замену ищет сторож, а он молчит при выключенной проверке: предупреждаем,
        // когда настройка включена, а проверка выключена (описание автоподбора — в «i»).
        Line(ReplaceLine, settings.ReplaceSilentServer && settings.ExitCheckSeconds <= 0
            ? "Проверка подключённого сервера выключена — замену искать некому. Включите её ниже."
            : string.Empty);

        bool selective = settings.SelectiveRouting == true;
        Word(SelectiveWord, selective);
        Selective.IsChecked = selective;

        // Как у прочих строк — сказать, когда настройка ничего не делает:
        // пулы при WARP и заведённые пулы при выключенной.
        Line(SelectiveLine, selective
            ? settings.WarpEnabled ? "Сейчас не действует: туннель идёт через WARP." : string.Empty
            : settings.Pools.Count > 0
                ? $"Заведённые пулы ({settings.Pools.Count}) сохранены, но не действуют."
                : string.Empty);

        Word(DeadPoolWord, settings.DeadPoolToDefault);
        DeadPool.IsChecked = settings.DeadPoolToDefault;
        DeadPool.IsEnabled = selective;

        ShowLocalProxy(settings);

        Word(RealityMlkemAutoWord, settings.RealityMlkemAuto);
        RealityMlkemAuto.IsChecked = settings.RealityMlkemAuto;

        Word(RealityMlkemWord, settings.RealityMlkem);
        RealityMlkem.IsChecked = settings.RealityMlkem;

        Word(FakeIpInFullTunnelWord, settings.FakeIpInFullTunnel);
        FakeIpInFullTunnel.IsChecked = settings.FakeIpInFullTunnel;

        Word(FakeIpMemoryWord, settings.FakeIpMemory);
        FakeIpMemory.IsChecked = settings.FakeIpMemory;

        Line(DeadPoolLine, !selective
            ? "Действует, когда включён Selective Routing."
            : settings.Pools.Count == 0
                ? "Своих пулов пока нет — все серверы в пуле по умолчанию."
                : string.Empty);

        Word(BypassWord, settings.BypassWhenTunnelDead);
        Bypass.IsChecked = settings.BypassWhenTunnelDead;

        Word(VerifyWord, settings.VerifyTraffic);
        Verify.IsChecked = settings.VerifyTraffic;

        Word(MeasureOnStartWord, settings.MeasureOnStart);
        MeasureOnStart.IsChecked = settings.MeasureOnStart;

        ShowBypass(settings.BypassWhenTunnelDead);
        ShowBypassPrograms(settings);
        ShowChecks(settings);
    }

    private sealed record BypassProgramRow(string Name, BitmapSource? Icon)
    {
        public Visibility IconShown => Icon is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility GlyphShown => Icon is null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void ShowBypassPrograms(AppSettings settings)
    {
        var programs = TunnelBypassPrograms.Clean(settings.TunnelBypassPrograms);
        var engines = settings.Engines;

        BypassProgramsList.ItemsSource = programs
            .Select(name => new BypassProgramRow(name, ProgramIcons.Saved(name)))
            .ToList();
        BypassProgramsList.Visibility = programs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        Line(BypassProgramsLine, programs.Count == 0
            ? string.Empty
            : !engines.Tunnel
                ? "Сейчас не действует: туннель выключен."
                : engines.IgnoreExclusions
                    ? "Сейчас не действует: включено «Игнорировать исключения»."
                    : string.Empty);
    }

    private void OnOpenProgramRoutes(object sender, RoutedEventArgs e)
    {
        var owner = Owner as MainWindow ?? Application.Current?.MainWindow as MainWindow;
        Close();
        owner?.Open("routes");
    }

    private void OnRemoveBypassProgram(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string name })
            Save(s => TunnelBypassPrograms.Remove(s, name), $"«{name}» убрана из устаревшего списка исключений.");
    }

    /// <summary>Показ идёт — изменение выбора не запись.</summary>
    private bool _showingChecks;

    /// <summary>Ставит выпадающие списки проверки серверов по настройкам.</summary>
    /// <remarks>
    /// Значение, которого нет в списке (правлено руками в файле), ставит
    /// ближайшее — иначе список показал бы пустоту при работающей настройке.
    /// </remarks>
    internal void ShowChecks(AppSettings settings)
    {
        _showingChecks = true;

        try
        {
            Choose(ExitCheckChoice, settings.ExitCheckSeconds);
            Choose(FullCheckChoice, settings.FullCheckMinutes);
            Choose(PerEntryChoice, settings.AutoPickPerEntry);
            Choose(MemoryChoice, settings.ServerMemoryDays);
            Choose(PingTimeoutChoice, settings.PingTimeoutSeconds);

            ShowMemory();

            FragmentChoice.SelectedItem = FragmentChoice.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Tag == settings.TlsFragment.ToString()) ?? FragmentChoice.Items[0];

            Word(TunnelServerDesyncWord, settings.TunnelServerDesync);
            TunnelServerDesyncSwitch.IsChecked = settings.TunnelServerDesync;
            var serverRecipeId = TunnelServerDesync.EffectiveRecipeId(settings.TunnelServerDesyncRecipe);
            TunnelServerDesyncRecipeChoice.SelectedItem = TunnelServerDesyncRecipeChoice.Items
                .OfType<System.Windows.Controls.ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag as string, serverRecipeId, StringComparison.OrdinalIgnoreCase))
                ?? TunnelServerDesyncRecipeChoice.Items.OfType<System.Windows.Controls.ComboBoxItem>().FirstOrDefault();
            TunnelServerDesyncRow.Visibility = settings.TunnelServerDesync || _tunnelDesyncPickCts is not null
                ? Visibility.Visible
                : Visibility.Collapsed;

            TunStackChoice.SelectedItem = TunStackChoice.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Tag == settings.TunStack.ToString()) ?? TunStackChoice.Items[0];

            TunnelIpv6Choice.SelectedItem = TunnelIpv6Choice.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Tag == settings.TunnelIpv6.ToString()) ?? TunnelIpv6Choice.Items[0];

            // Адрес проверки: три известных — пунктами, прочее — «свой адрес»
            // с полем; пустой или негодный в файле — Cloudflare, как и считает Ping.
            var url = Ping.UrlOf(settings);
            string tag = url == Ping.Cloudflare ? "cloudflare"
                : url == Ping.Google ? "google"
                : url == Ping.Microsoft ? "microsoft"
                : "own";

            PingChoice.SelectedItem = PingChoice.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                .First(i => (string)i.Tag == tag);
            PingOwnRow.Visibility = tag == "own" ? Visibility.Visible : Visibility.Collapsed;
            PingOwn.Text = tag == "own" ? url : string.Empty;
        }
        finally
        {
            _showingChecks = false;
        }

        static void Choose(System.Windows.Controls.ComboBox box, int value) =>
            box.SelectedItem = box.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                .OrderBy(i => Math.Abs(int.Parse((string)i.Tag) - value))
                .First();
    }

    private void OnCheckSetting(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_showingChecks || !IsLoaded)
            return;

        static int Value(System.Windows.Controls.ComboBox box) =>
            box.SelectedItem is System.Windows.Controls.ComboBoxItem { Tag: string tag } ? int.Parse(tag) : -1;

        Save(s => s with
        {
            ExitCheckSeconds = Value(ExitCheckChoice) is >= 0 and var sec ? sec : s.ExitCheckSeconds,
            FullCheckMinutes = Value(FullCheckChoice) is > 0 and var min ? min : s.FullCheckMinutes,
            AutoPickPerEntry = Value(PerEntryChoice) is >= 0 and var n ? n : s.AutoPickPerEntry,
            ServerMemoryDays = Value(MemoryChoice) is >= 0 and var days ? days : s.ServerMemoryDays,
            PingTimeoutSeconds = Value(PingTimeoutChoice) is > 0 and var wait ? wait : s.PingTimeoutSeconds,
        }, "Проверка серверов изменена.");
    }

    /// <summary>Что сейчас в памяти замеров: сколько серверов и самая давняя проверка.</summary>
    private void ShowMemory() => _ = RefreshMemoryAsync();

    private async Task RefreshMemoryAsync()
    {
        int gen = ++_memoryGen;

        try
        {
            var memory = await Task.Run(() => ServerHealthCache.Load());

            if (_closed || gen != _memoryGen)
                return;

            MemoryLine.Text = memory.OldestCheck() is { } oldest
                ? $"Серверов в памяти: {memory.Count}, самая давняя проверка — {oldest.ToLocalTime():dd.MM в HH:mm}."
                : "Пусто: серверы ещё не проверялись.";
        }
        catch (Exception)
        {
            // Файл памяти мог не прочитаться — оставляем прежнюю подпись.
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>«Очистить» — вся память замеров разом.</summary>
    private async void OnClearMemory(object sender, RoutedEventArgs e)
    {
        if (_clearingMemory)
            return;

        _clearingMemory = true;
        if (sender is FrameworkElement button)
            button.IsEnabled = false;

        try
        {
            await Task.Run(() => ServerMemory.ClearAll());

            if (_closed)
                return;

            await RefreshMemoryAsync();

            if (_closed)
                return;

            Changed = true;
            Status.Text = "Память замеров очищена: задержки появятся со следующим замером, "
                + "нестабильные вернутся в автоподбор при следующем запуске движков.";
        }
        catch (Exception ex)
        {
            if (!_closed)
                Status.Text = "Не удалось очистить: " + ex.GetBaseException().Message;
        }
        finally
        {
            _clearingMemory = false;
            if (!_closed && sender is FrameworkElement btn)
                btn.IsEnabled = true;
        }
    }

    /// <summary>
    /// Называет состояние словом рядом с тумблером.
    /// </summary>
    /// <remarks>
    /// Одного вида мало: включённое от выключенного у тумблера отличается
    /// положением кружка и оттенком, а это ровно те два признака, что
    /// теряются при беглом взгляде и исчезают у тех, кто плохо различает
    /// цвета. Оттуда же, из Happ: там рядом с каждым тумблером стоит
    /// «Вкл.» или «Выкл.».
    /// </remarks>
    private static void Word(System.Windows.Controls.TextBlock where, bool on) =>
        where.Text = on ? "вкл." : "выкл.";

    private void ShowBypass(bool on)
    {
        BypassLine.Text = on
            ? "При мёртвых выходах трафик пойдёт открыто и с домашнего адреса."
            : "При мёртвых выходах сеть не работает, но мимо туннеля не идёт ничего.";

        BypassInfo.Content = on
            ? "Выход не ответил три проверки подряд — трафик туннеля идёт мимо него, чтобы не легла "
              + "вся сеть, и возвращается, как только выход оживёт. Закрытые сайты на это время "
              + "останутся закрытыми: десинк работает как обычно."
            : "При мёртвых выходах трафик уходит в туннель, то есть в никуда: ничего не идёт "
              + "мимо туннеля даже ценой неработающей сети.\n\nВключайте, если программа нужна "
              + "ради обхода блокировок, а не ради скрытности.";
    }

    /// <summary>
    /// Записывает выбор движков.
    /// </summary>
    /// <remarks>
    /// Через <see cref="AppSettings.With(EngineChoice)"/>, а не правкой полей
    /// по одному: тот пишет заодно и выведенный режим. На языке режимов
    /// говорят конфиг движка, отчёты и консоль, и оставленный отставшим
    /// он развёл бы показания — окно говорило бы одно, движок делал другое.
    /// </remarks>
    private void Choose(Func<EngineChoice, EngineChoice> change, string said)
    {
        Save(s => s.With(change(s.Engines)), said);
    }

    private void OnRussian(object sender, RoutedEventArgs e) =>
        Choose(c => c with { IgnoreExclusions = Russian.IsChecked == true },
            Russian.IsChecked == true
                ? "Всё пойдёт через туннель, исключения не действуют."
                : "Исключения снова действуют: «напрямую» и «десинк» — мимо туннеля.");

    private void OnHideVpn(object sender, RoutedEventArgs e) =>
        Save(s => s with { HideVpnFromRussianApps = HideVpn.IsChecked == true },
            HideVpn.IsChecked == true
                ? "Адрес у российских приложений будет домашним: двенадцать имён пойдут напрямую."
                : "Имена, по которым приложения узнают адрес, снова идут по общим правилам.");

    private void OnReplace(object sender, RoutedEventArgs e) =>
        Save(s => s with { ReplaceSilentServer = Replace.IsChecked == true },
            Replace.IsChecked == true
                ? "Выбранному серверу будет искаться замена, пока он молчит."
                : "Выбранный сервер не подменяется: молчит — туннель ждёт его.");

    private void OnRealityMlkemAuto(object sender, RoutedEventArgs e)
    {
        bool on = RealityMlkemAuto.IsChecked == true;

        Save(s => s with
            {
                RealityMlkemAuto = on,
                RealityMlkem = on ? false : s.RealityMlkem,
            },
            on
                ? "Включён автовыбор постквантового REALITY по каждому серверу (принудительный режим выключен)."
                : "Автовыбор постквантового REALITY выключен: серверы REALITY идут без X25519MLKEM768.");
    }

    private void OnRealityMlkem(object sender, RoutedEventArgs e)
    {
        bool on = RealityMlkem.IsChecked == true;

        Save(s => s with
            {
                RealityMlkem = on,
                RealityMlkemAuto = on ? false : s.RealityMlkemAuto,
            },
            on
                ? "Для всех серверов REALITY принудительно включён X25519MLKEM768 (автовыбор выключен)."
                : "Принудительный постквантовый REALITY выключен: используется короткое рукопожатие без X25519MLKEM768.");
    }

    private void OnFakeIpInFullTunnel(object sender, RoutedEventArgs e) =>
        Save(s => s with { FakeIpInFullTunnel = FakeIpInFullTunnel.IsChecked == true },
            FakeIpInFullTunnel.IsChecked == true
                ? "В режиме «Туннель» снова используются подставные адреса (FakeIP)."
                : "В режиме «Туннель» FakeIP выключен: программы получат настоящие IP от DNS-резолвера.");

    private void OnFakeIpMemory(object sender, RoutedEventArgs e) =>
        Save(s => s with { FakeIpMemory = FakeIpMemory.IsChecked == true },
            FakeIpMemory.IsChecked == true
                ? "Подставные адреса имён через VPN переживут перезапуск движков."
                : "После перезапуска движков подставные адреса раздаются заново, как было до 20.10.");

    private void OnSelective(object sender, RoutedEventArgs e) =>
        Save(s => s with { SelectiveRouting = Selective.IsChecked == true },
            Selective.IsChecked == true
                ? "Selective Routing включён: пулы серверов — на вкладке VPN, над подписками."
                : "Selective Routing выключен: пулов на вкладке нет, маршруты «через VPN» идут через любые серверы.");

    private void OnDeadPool(object sender, RoutedEventArgs e) =>
        Save(s => s with { DeadPoolToDefault = DeadPool.IsChecked == true },
            DeadPool.IsChecked == true
                ? "Молчащий пул уведёт свои маршруты в пул по умолчанию."
                : "Молчащий пул ждёт: его маршруты не открываются, пока он молчит.");

    private void OnVerify(object sender, RoutedEventArgs e)
    {
        bool on = Verify.IsChecked == true;

        Save(s => s with { VerifyTraffic = on },
            on
                ? "Проверка прохода включена: молчащий туннель будет виден."
                : "Проверка прохода выключена: туннель судится по открытому порту.");
    }

    private void OnFragment(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_showingChecks || !IsLoaded
            || FragmentChoice.SelectedItem is not System.Windows.Controls.ComboBoxItem { Tag: string tag }
            || !Enum.TryParse<TlsFragment>(tag, out var mode))
        {
            return;
        }

        Save(s => s with { TlsFragment = mode },
            mode switch
            {
                TlsFragment.Records => "Приветствие TLS серверу пойдёт несколькими записями.",
                TlsFragment.Packets => "Приветствие TLS серверу пойдёт несколькими пакетами — подключение станет медленнее.",
                _ => "Фрагментация выключена: рукопожатие с сервером как есть.",
            });
    }

    private void PopulateTunnelServerDesyncRecipes()
    {
        TunnelServerDesyncRecipeChoice.Items.Clear();

        foreach (var recipe in TunnelServerDesync.Choices)
        {
            TunnelServerDesyncRecipeChoice.Items.Add(new System.Windows.Controls.ComboBoxItem
            {
                Content = recipe.Title,
                Tag = recipe.Id,
                ToolTip = recipe.What,
            });
        }
    }

    private void OnTunnelServerDesync(object sender, RoutedEventArgs e)
    {
        bool on = TunnelServerDesyncSwitch.IsChecked == true;
        Word(TunnelServerDesyncWord, on);
        TunnelServerDesyncRow.Visibility = on || _tunnelDesyncPickCts is not null ? Visibility.Visible : Visibility.Collapsed;

        Save(s => s with { TunnelServerDesync = on },
            on
                ? $"Десинк для серверов VPN включён (рецепт: {TunnelServerDesync.RecipeTitle(AppSettings.Load(AppSettings.DefaultPath).TunnelServerDesyncRecipe)})."
                : "Десинк для серверов VPN выключен: соединения с серверами подписки выведены из перехвата.");
    }

    private void OnTunnelServerDesyncRecipe(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_showingChecks || !IsLoaded
            || TunnelServerDesyncRecipeChoice.SelectedItem is not System.Windows.Controls.ComboBoxItem { Tag: string id })
        {
            return;
        }

        var normalized = TunnelServerDesync.EffectiveRecipeId(id);
        Save(s => s with { TunnelServerDesyncRecipe = normalized == TunnelServerDesync.DefaultRecipeId ? null : normalized },
            $"Рецепт десинка для серверов VPN — «{TunnelServerDesync.RecipeTitle(normalized)}».");
    }

    private async void OnTunnelServerDesyncPick(object sender, RoutedEventArgs e)
    {
        if (_tunnelDesyncPickCts is { } running)
        {
            running.Cancel();
            return;
        }

        var cts = new CancellationTokenSource();
        _tunnelDesyncPickCts = cts;
        TunnelServerDesyncPickButton.Content = "Отмена";
        TunnelServerDesyncRecipeChoice.IsEnabled = false;
        TunnelServerDesyncSwitch.IsEnabled = false;
        Line(TunnelServerDesyncStatus, "Читаю список серверов…");

        var progress = new Progress<string>(msg =>
        {
            if (!_closed)
                Line(TunnelServerDesyncStatus, msg);
        });

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);

            var servers = await Task.Run(async () =>
            {
                var book = SubscriptionBook.Load();
                var sources = book.Pool
                    .Select(e => new PoolSource(e.Name, e.Url))
                    .ToList();
                if (sources.Count == 0 && !string.IsNullOrWhiteSpace(settings.SubscriptionUrl))
                    sources.Add(new PoolSource("Основная", settings.SubscriptionUrl));

                var keys = book.PoolKeys;
                if (sources.Count == 0 && keys.Count == 0)
                    return (IReadOnlyList<ProxyServer>)[];

                var pool = await SubscriptionPool.BuildAsync(sources, cts.Token, keys: keys, deferPanels: true).ConfigureAwait(false);
                return pool.Servers;
            }, cts.Token);

            var result = await Task.Run(
                () => TunnelServerDesyncPicker.PickAsync(settings, servers, progress, cts.Token),
                cts.Token);

            if (_closed)
                return;

            Line(TunnelServerDesyncStatus, result.Summary);
            Status.Text = result.Summary;

            if (result.Found && !string.IsNullOrWhiteSpace(result.RecipeId))
            {
                var chosen = TunnelServerDesync.EffectiveRecipeId(result.RecipeId);
                Save(s => s with
                {
                    TunnelServerDesync = true,
                    TunnelServerDesyncRecipe = chosen == TunnelServerDesync.DefaultRecipeId ? null : chosen,
                }, result.Summary);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
                Line(TunnelServerDesyncStatus, "Подбор рецепта остановлен.");
        }
        catch (Exception ex)
        {
            if (!_closed)
                Line(TunnelServerDesyncStatus, "Не удалось подобрать рецепт: " + ex.GetBaseException().Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _tunnelDesyncPickCts, null, cts);

            cts.Dispose();

            if (!_closed)
            {
                TunnelServerDesyncPickButton.Content = "Подобрать рецепт";
                TunnelServerDesyncRecipeChoice.IsEnabled = true;
                TunnelServerDesyncSwitch.IsEnabled = true;
            }
        }
    }

    private void OnTunStack(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_showingChecks || !IsLoaded
            || TunStackChoice.SelectedItem is not System.Windows.Controls.ComboBoxItem { Tag: string tag }
            || !Enum.TryParse<TunStack>(tag, out var stack))
        {
            return;
        }

        Save(s => s with { TunStack = stack },
            stack switch
            {
                TunStack.Mixed => "Стек TUN — Mixed (TCP через системный стек, UDP через gVisor).",
                TunStack.System => "Стек TUN — System (системный стек Windows для TCP и UDP).",
                _ => "Стек TUN — gVisor (по умолчанию).",
            });
    }

    private void OnTunnelIpv6(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_showingChecks || !IsLoaded
            || TunnelIpv6Choice.SelectedItem is not System.Windows.Controls.ComboBoxItem { Tag: string tag }
            || !Enum.TryParse<TunnelIpv6Mode>(tag, out var mode))
        {
            return;
        }

        Save(s => s with { TunnelIpv6 = mode },
            mode switch
            {
                TunnelIpv6Mode.On => "IPv6 в туннеле включён (если не запрещён в реестре Windows).",
                TunnelIpv6Mode.Off => "IPv6 в туннеле выключен: TUN и FakeIP работают только по IPv4.",
                _ => "IPv6 в туннеле — авто (по реестру и активному сетевому адаптеру Windows).",
            });
    }

    private void OnPingChoice(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_showingChecks || !IsLoaded || PingChoice.SelectedItem is not System.Windows.Controls.ComboBoxItem { Tag: string tag })
            return;

        // «Свой адрес» — сперва поле: пишется по «Сохранить», когда адрес введён.
        if (tag == "own")
        {
            PingOwnRow.Visibility = Visibility.Visible;
            PingOwn.Focus();
            Status.Text = "Введите адрес и нажмите «Сохранить».";
            return;
        }

        var url = tag switch
        {
            "google" => Ping.Google,
            "microsoft" => Ping.Microsoft,
            _ => Ping.Cloudflare,
        };

        Save(s => s with { PingUrl = url == Ping.Cloudflare ? null : url }, $"Адрес проверки — {url}.");
    }

    private void OnPingOwn(object sender, RoutedEventArgs e)
    {
        var url = PingOwn.Text.Trim();

        if (!Ping.IsUrl(url))
        {
            Status.Text = "Нужен полный адрес на http или https, например http://cp.cloudflare.com/generate_204.";
            return;
        }

        Save(s => s with { PingUrl = url }, $"Адрес проверки — {url}.");
    }

    private void OnPingOwnKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
            OnPingOwn(sender, e);
    }

    private void OnMeasureOnStart(object sender, RoutedEventArgs e)
    {
        bool on = MeasureOnStart.IsChecked == true;

        Word(MeasureOnStartWord, on);

        Save(s => s with { MeasureOnStart = on },
            on
                ? "Серверы будут замеряться сами через минуту после запуска программы."
                : "Серверы замеряются только кнопкой «Замерить все».");
    }

    private void OnBypass(object sender, RoutedEventArgs e)
    {
        bool on = Bypass.IsChecked == true;

        ShowBypass(on);

        Save(s => s with { BypassWhenTunnelDead = on },
            on
                ? "Обход включён: при мёртвых выходах сеть продолжит работать мимо туннеля."
                : "Обход выключен: при мёртвых выходах ничего не пойдёт мимо туннеля.");
    }

    /// <summary>
    /// Пишет изменение и говорит о нём.
    /// </summary>
    /// <remarks>
    /// Настройки перечитываются перед каждой записью, а не держатся в поле.
    /// Окно живёт, пока его не закрыли, и за это время их мог поменять
    /// кто-то ещё — вкладка, консоль, правка файла руками. Записав своё
    /// поверх устаревшего снимка, мы бы молча отменили чужое.
    /// </remarks>
    private void Save(Func<AppSettings, AppSettings> change, string said)
    {
        try
        {
            var next = change(AppSettings.Load(AppSettings.DefaultPath));

            next.Save(AppSettings.DefaultPath);
            Show(next);

            Changed = true;
            Status.Text = said + " Применится при следующем запуске движков.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    private void OnRefreshNoLive(object sender, RoutedEventArgs e)
    {
        bool on = RefreshNoLive.IsChecked == true;

        Word(RefreshNoLiveWord, on);

        Save(s => s with { RefreshSubscriptionWhenNoLiveExits = on },
            on
                ? "Когда живых серверов не останется, подписка перечитается сама — не чаще раза в 30 минут."
                : "Подписка перечитывается как прежде: при запуске движков, во вкладке VPN и кнопкой «Обновить».");
    }

    internal void ShowLocalProxy(AppSettings settings)
    {
        _lastSettings = settings;
        bool card = settings.LocalProxyCardShown;
        Word(LocalProxyWord, card);
        LocalProxySwitch.IsChecked = card;

        if (!LocalProxyPortBox.IsKeyboardFocused)
            LocalProxyPortBox.Text = settings.LocalProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture);

        Line(LocalProxyLine, card && settings.LocalProxyOn
            ? $"Прокси включён: {LocalProxy.Address(settings.LocalProxyPort)}."
            : string.Empty);

        Word(LocalProxyLanWord, settings.LocalProxyLan);
        LocalProxyLanSwitch.IsChecked = settings.LocalProxyLan;
        ShowLocalProxyLanLine(settings);

        ShowProxyPool(settings);

        Word(HybridProxyOnlyWord, settings.HybridProxyOnly);
        HybridProxyOnlySwitch.IsChecked = settings.HybridProxyOnly;

        // Сказать, когда включённое ничего не делает — как у прочих строк.
        Line(HybridProxyOnlyLine, !settings.HybridProxyOnly || settings.HybridProxyOnlyActive
            ? string.Empty
            : !settings.LocalProxyActive
                ? "Сейчас не действует: локальный прокси выключен."
                : !settings.Engines.Tunnel
                    ? "Сейчас не действует: туннель выключен."
                    : "Сейчас не действует: туннель забирает всё.");

        bool warp = settings.WarpCardShown;
        Word(WarpCardWord, warp);
        WarpCardSwitch.IsChecked = warp;

        bool ksCard = settings.KillSwitchCardShown;
        Word(KillSwitchCardWord, ksCard);
        KillSwitchCardSwitch.IsChecked = ksCard;
        Line(KillSwitchCardLine, ksCard && settings.KillSwitch
            ? settings.KillSwitchActive
                ? "Kill switch включён."
                : "Kill switch включён, но действует только в режиме «Туннель»."
            : string.Empty);
    }

    private void ShowLocalProxyLanLine(AppSettings settings)
    {
        if (!settings.LocalProxyLan)
        {
            Line(LocalProxyLanLine, string.Empty);
            return;
        }

        if (!settings.LocalProxyActive)
        {
            Line(LocalProxyLanLine, "Сейчас не действует: локальный прокси выключен.");
            return;
        }

        if (_lanLoaded)
        {
            Line(LocalProxyLanLine, _lanAddress is { } lanAddress
                ? $"В сети: {LocalProxy.Address(settings.LocalProxyPort, lanAddress.ToString())} (без пароля)."
                : $"В сети: 0.0.0.0:{settings.LocalProxyPort} (адрес компьютера в Wi-Fi или по кабелю не найден).");
            return;
        }

        Line(LocalProxyLanLine, $"В сети: определяю адрес (порт {settings.LocalProxyPort})…");

        if (_lanLoading)
            return;

        _lanLoading = true;
        _ = LoadLanAddressAsync();
    }

    private async Task LoadLanAddressAsync()
    {
        try
        {
            var address = await Task.Run(PhysicalNetwork.LocalAddress);

            if (_closed)
                return;

            _lanAddress = address;
            _lanLoaded = true;

            if (_lastSettings is { } current)
                ShowLocalProxyLanLine(current);
        }
        catch (Exception)
        {
            if (!_closed)
            {
                _lanAddress = null;
                _lanLoaded = true;
                if (_lastSettings is { } current)
                    ShowLocalProxyLanLine(current);
            }
        }
        finally
        {
            _lanLoading = false;
        }
    }

    /// <summary>
    /// Показать или спрятать карточку прокси; спрятанный прокси выключается.
    /// </summary>
    /// <remarks>
    /// Иначе прокси работал бы, а выключить его было бы негде: выключатель
    /// живёт в карточке.
    /// </remarks>
    private void OnLocalProxyCard(object sender, RoutedEventArgs e)
    {
        bool on = LocalProxySwitch.IsChecked == true;
        bool wasOn = AppSettings.Load(AppSettings.DefaultPath).LocalProxyActive;

        Save(s => on ? s with { LocalProxyCard = true } : s with { LocalProxyCard = false, LocalProxyOn = false },
            on
                ? "Карточка «Локальный прокси» — на вкладке VPN, прокси включается там."
                : wasOn
                    ? "Карточка «Локальный прокси» спрятана, прокси выключен."
                    : "Карточка «Локальный прокси» спрятана.");
    }

    /// <summary>
    /// Показать или спрятать карточку WARP; спрятанный WARP выключается.
    /// </summary>
    private void OnWarpCard(object sender, RoutedEventArgs e)
    {
        bool on = WarpCardSwitch.IsChecked == true;
        bool wasOn = AppSettings.Load(AppSettings.DefaultPath).WarpEnabled;

        Save(s => on ? s with { WarpCard = true } : s with { WarpCard = false, WarpEnabled = false },
            on
                ? "Карточка WARP — на вкладке VPN."
                : wasOn
                    ? "Карточка WARP спрятана, WARP выключен: туннель вернётся к подпискам."
                    : "Карточка WARP спрятана.");
    }

    /// <summary>
    /// Показать или спрятать карточку «Kill switch»; спрятанный kill switch выключается.
    /// </summary>
    private void OnKillSwitchCard(object sender, RoutedEventArgs e)
    {
        bool on = KillSwitchCardSwitch.IsChecked == true;
        bool wasOn = AppSettings.Load(AppSettings.DefaultPath).KillSwitch;

        Save(s => on ? s with { KillSwitchCard = true } : s with { KillSwitchCard = false, KillSwitch = false },
            on
                ? "Карточка «Kill switch» — на вкладке VPN, защита включается там."
                : wasOn
                    ? "Карточка «Kill switch» спрятана, защита выключена."
                    : "Карточка «Kill switch» спрятана.");
    }

    /// <summary>Выбор пула прокси — только при Selective Routing.</summary>
    private void ShowProxyPool(AppSettings settings)
    {
        var pools = settings.EnginePools;
        LocalProxyPoolRow.Visibility = pools.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool was = _showingChecks;
        _showingChecks = true;

        try
        {
            LocalProxyPool.Items.Clear();
            LocalProxyPool.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "Пул по умолчанию", Tag = string.Empty });

            foreach (var pool in pools)
                LocalProxyPool.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = pool.Name, Tag = pool.Id });

            var current = ServerPools.IdOf(settings.LocalProxyServer) ?? string.Empty;
            LocalProxyPool.SelectedItem = LocalProxyPool.Items
                .OfType<System.Windows.Controls.ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Tag == current);
        }
        finally
        {
            _showingChecks = was;
        }
    }

    private void OnLocalProxyPool(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_showingChecks || !IsLoaded
            || LocalProxyPool.SelectedItem is not System.Windows.Controls.ComboBoxItem { Tag: string id, Content: string name })
        {
            return;
        }

        Save(s => s with { LocalProxyPool = id.Length == 0 ? null : id },
            id.Length == 0
                ? "Прокси пойдёт через пул по умолчанию."
                : $"Прокси пойдёт через пул «{name}».");
    }

    private void OnLocalProxyLan(object sender, RoutedEventArgs e)
    {
        bool on = LocalProxyLanSwitch.IsChecked == true;

        Save(s => s with { LocalProxyLan = on },
            on
                ? "Локальный прокси будет принимать соединения из локальной сети (0.0.0.0, без пароля)."
                : "Локальный прокси снова доступен только с этого компьютера (127.0.0.1).");
    }

    private void OnHybridProxyOnly(object sender, RoutedEventArgs e)
    {
        bool on = HybridProxyOnlySwitch.IsChecked == true;

        Save(s => s with { HybridProxyOnly = on },
            on
                ? "В «Гибриде» через VPN пойдёт только локальный прокси, маршруты «через VPN» — мимо туннеля."
                : "Маршруты «через VPN» снова идут в туннель.");
    }

    private void OnLocalProxyPort(object sender, RoutedEventArgs e)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);

        if (!int.TryParse(LocalProxyPortBox.Text.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int port))
        {
            Status.Text = "Порт — число от 1024 до 65535.";
            return;
        }

        if (port == settings.LocalProxyPort)
        {
            Status.Text = $"Порт и так {port}.";
            return;
        }

        if (LocalProxy.Problem(port, settings) is { } problem)
        {
            Status.Text = problem;
            return;
        }

        Save(s => s with { LocalProxyPort = port }, $"Порт локального прокси — {port}.");
    }

    private void OnLocalProxyPortKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
            OnLocalProxyPort(sender, e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
