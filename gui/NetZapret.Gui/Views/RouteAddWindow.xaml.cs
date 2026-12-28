using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Programs;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>Начальная вкладка окна «Добавить маршрут».</summary>
public enum RouteAddTab
{
    Site,
    Program,
    File,
}

/// <summary>Что именно выбрал человек в окне «Добавить маршрут».</summary>
public enum RouteAddKind
{
    None,
    Sites,
    Programs,
    Bundle,
    FullRules,
}

/// <summary>
/// Строка программы в окне добавления маршрута: с галочкой, значком и пометкой уже добавленных.
/// </summary>
internal sealed class ProgramPickRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public required DiscoveredProgram Program { get; init; }
    public bool AlreadyAdded { get; init; }
    public bool CanPick => !AlreadyAdded;

    public string DisplayName => Program.DisplayName;
    public string ExeName => Program.ExeName;
    public string Path => Program.Path;

    public string ExeHint => string.Equals(DisplayName, ExeName, StringComparison.OrdinalIgnoreCase)
        ? string.Empty
        : ExeName;

    public Visibility ExeHintShown => ExeHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Badge => AlreadyAdded ? "уже в маршрутах" : Program.Source ?? string.Empty;
    public Visibility BadgeShown => Badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Letter => DisplayName.Length > 0 ? DisplayName[..1].ToUpperInvariant() : "·";
    public double RowOpacity => AlreadyAdded ? 0.58 : 1.0;

    private bool _selected;
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value)
                return;

            _selected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBorder)));
        }
    }

    public Brush RowBorder => (Brush)Application.Current.FindResource(_selected ? "Accent" : "Border");

    public void RefreshTheme() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBorder)));

    private BitmapSource? _icon;
    public BitmapSource? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value))
                return;

            _icon = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconShown)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LetterShown)));
        }
    }

    public Visibility IconShown => _icon is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LetterShown => _icon is null ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// Единое всплывающее окно добавления в «Маршрутах»:
/// 1) сайт, адрес, подсеть или список;
/// 2) программы (запущенные, игры Steam/Epic, установленные или .exe) с множественным выбором;
/// 3) загрузка из файла (.yaml или .txt) с перетаскиванием.
/// </summary>
public partial class RouteAddWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private readonly RuleEngine? _engine;
    private readonly IReadOnlyList<UserRuleEntry> _own;
    private readonly IReadOnlyCollection<string> _reservedFolders;
    private readonly ZapretPreset? _preset;
    private readonly HashSet<string> _existingPrograms;

    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _iconLoad;
    private bool _ready;
    private bool _programsLoading;
    private bool _programsLoaded;

    private readonly List<DiscoveredProgram> _running = [];
    private readonly List<DiscoveredProgram> _games = [];
    private readonly List<DiscoveredProgram> _installed = [];
    private readonly List<DiscoveredProgram> _manualExe = [];

    /// <summary>Выбранные программы по имени .exe (без учёта регистра).</summary>
    private readonly Dictionary<string, DiscoveredProgram> _picked = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<ProgramPickRow> _visibleProgramRows = [];
    private string? _siteRecipe;
    private string? _siteDns;
    private string? _sourceFileName;
    private CancellationTokenSource? _sitePicking;
    private RoutingMode? _siteFixActionMode;
    private string? _progUdpRecipe;

    // --- Итоги окна ---

    public RouteAddKind ResultKind { get; private set; }

    public RouteListPlan? SitePlan { get; private set; }
    public RoutingMode SiteMode { get; private set; } = RoutingMode.Direct;
    public string? SiteFolder { get; private set; }
    public string? SiteRecipe { get; private set; }
    public string? SiteDns { get; private set; }
    public bool SitePrepend { get; private set; } = true;
    public bool SiteAsHostList { get; private set; }
    public string? SiteListName { get; private set; }

    public IReadOnlyList<DiscoveredProgram> SelectedPrograms { get; private set; } = [];
    public RoutingMode ProgramMode { get; private set; } = RoutingMode.Desync;
    public string? ProgramUdpRecipe { get; private set; }

    public RouteImportPlan? FileBundlePlan { get; private set; }
    public IReadOnlyList<UserRuleEntry>? FileFullRules { get; private set; }

    public RouteAddWindow(
        RouteAddTab initialTab = RouteAddTab.Site,
        string initialText = "",
        RuleEngine? engine = null,
        IReadOnlyList<UserRuleEntry>? own = null,
        string? folder = null,
        IReadOnlyCollection<string>? reservedFolders = null,
        ZapretPreset? preset = null,
        IReadOnlyCollection<string>? existingPrograms = null)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        MaxHeight = Math.Min(860, SystemParameters.WorkArea.Height - 40);

        _engine = engine;
        _own = own ?? [];
        _reservedFolders = reservedFolders ?? [];
        _preset = preset;
        _existingPrograms = new HashSet<string>(existingPrograms ?? [], StringComparer.OrdinalIgnoreCase);

        ListBox.Text = initialText;
        FolderBox.Text = folder ?? string.Empty;

        TabSite.IsChecked = initialTab == RouteAddTab.Site;
        TabProgram.IsChecked = initialTab == RouteAddTab.Program;
        TabFile.IsChecked = initialTab == RouteAddTab.File;

        _ready = true;
        SwitchPanels(animate: false);
        UpdateConfirmAndSummary();

        _programSearchDebounce.Tick += (_, _) =>
        {
            _programSearchDebounce.Stop();
            if (IsLoaded && _ready)
                RefreshProgramList();
        };

        Closed += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            _programSearchDebounce.Stop();
            CancelSafely(_sitePicking);
            CancelSafely(Interlocked.Exchange(ref _iconLoad, null));
            // Только отмена без Dispose: фоновые задачи окна (OnSiteAutoPick,
            // EnsureProgramsLoaded, StartProgramIcons) читают _life.Token,
            // а нетаймерный CancellationTokenSource без WaitHandle не утекает.
            CancelSafely(_life);
        };

        Loaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;

            if (initialTab == RouteAddTab.Site)
            {
                ListBox.Focus();
                ListBox.CaretIndex = ListBox.Text.Length;
            }
            else if (initialTab == RouteAddTab.Program)
            {
                ProgramSearch.Focus();
                EnsureProgramsLoaded();
            }
        };
    }

    private readonly System.Windows.Threading.DispatcherTimer _programSearchDebounce =
        new() { Interval = TimeSpan.FromMilliseconds(100) };

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        foreach (var row in _visibleProgramRows)
            row.RefreshTheme();
    }

    private RouteAddTab ActiveTab =>
        TabProgram.IsChecked == true ? RouteAddTab.Program
        : TabFile.IsChecked == true ? RouteAddTab.File
        : RouteAddTab.Site;

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready)
            return;

        if (ActiveTab != RouteAddTab.Site)
            _sitePicking?.Cancel();

        SwitchPanels();
        UpdateConfirmAndSummary();

        if (ActiveTab == RouteAddTab.Program)
        {
            EnsureProgramsLoaded();
            ProgramSearch.Focus();
        }
        else if (ActiveTab == RouteAddTab.Site)
        {
            ListBox.Focus();
        }
    }

    private void SwitchPanels(bool animate = true)
    {
        var tab = ActiveTab;
        SitePanel.Visibility = tab == RouteAddTab.Site ? Visibility.Visible : Visibility.Collapsed;
        ProgramPanel.Visibility = tab == RouteAddTab.Program ? Visibility.Visible : Visibility.Collapsed;
        FilePanel.Visibility = tab == RouteAddTab.File ? Visibility.Visible : Visibility.Collapsed;

        if (animate && IsLoaded)
        {
            FrameworkElement active = tab == RouteAddTab.Program ? ProgramPanel
                : tab == RouteAddTab.File ? FilePanel
                : SitePanel;
            Motion.Reveal(active, dy: 6, ms: 150);
        }
    }

    private void UpdateConfirmAndSummary()
    {
        switch (ActiveTab)
        {
            case RouteAddTab.Site:
                ShowSitePlan();
                break;

            case RouteAddTab.Program:
                ShowProgramSummary();
                break;

            case RouteAddTab.File:
                ShowFileButton();
                break;
        }
    }

    // ==================== Вкладка 1: Сайт или список ====================

    private RoutingMode ChosenSiteMode =>
        SiteVpn.IsChecked == true ? RoutingMode.Proxy
        : SiteDesync.IsChecked == true ? RoutingMode.Desync
        : RoutingMode.Direct;

    private RouteListPlan BuildSitePlan() =>
        RouteListInput.Plan(ListBox.Text, _engine, _own, ChosenSiteMode, toSite: ToSite.IsChecked == true);

    private void OnSiteChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready || ActiveTab != RouteAddTab.Site)
            return;

        if (ChosenSiteMode != RoutingMode.Desync)
            _sitePicking?.Cancel();

        ShowSitePlan();
    }

    private string? FirstSiteProbeHost(RouteListPlan plan)
    {
        if (plan.Sites.Count > 0)
            return plan.Sites[0];

        foreach (var part in RouteListInput.Split(ListBox.Text))
        {
            if (DomainInput.Normalize(part) is { } host)
                return ToSite.IsChecked == true ? WatchEntry.SiteOf(host) : host;
        }

        return null;
    }

    private void SetSiteFixVisible(bool visible)
    {
        SiteFixScroll.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SiteListRow.Height = visible ? new GridLength(76) : new GridLength(1, GridUnitType.Star);
        SiteFixRow.Height = visible ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
    }

    private void UpdateSiteRecipeLabel()
    {
        var title = string.IsNullOrWhiteSpace(_siteRecipe)
            ? null
            : RecipeCatalog.Find(_siteRecipe)?.Title ?? _siteRecipe;
        SiteRecipeButton.Content = title is not null ? title : "По пресету";
    }

    private void UpdateSiteDnsLabel()
    {
        var norm = DnsProfiles.NormalizeId(_siteDns);
        if (norm is null)
        {
            SiteDnsButton.Content = "DNS: по умолчанию";
            return;
        }

        var shortLabel = norm switch
        {
            DnsProfiles.Direct => "прямой",
            DnsProfiles.Tunnel => "туннель",
            DnsProfiles.Router => "роутер",
            _ => DnsProfiles.TryParseCustom(norm, out var addr, out var viaTunnel)
                ? (DnsSurvey.All.FirstOrDefault(p => string.Equals(p.TlsAddress, addr, StringComparison.OrdinalIgnoreCase))?.Name ?? addr)
                    + (viaTunnel ? " (VPN)" : string.Empty)
                : norm,
        };
        SiteDnsButton.Content = "DNS: " + shortLabel;
    }

    private void OnPickSiteDns(object sender, RoutedEventArgs e)
    {
        var subject = ListNameBox.Text.Trim();
        if (subject.Length == 0)
            subject = "нового маршрута";

        var menu = RouteOrderWindow.BuildDnsContextMenu(
            this,
            SiteDnsButton,
            subject,
            _siteDns,
            nextDns =>
            {
                _siteDns = nextDns;
                UpdateSiteDnsLabel();
                ShowSitePlan();
            });
        menu.IsOpen = true;
    }

    private void OnPickSiteRecipe(object sender, RoutedEventArgs e)
    {
        if (_sitePicking is not null)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = SiteRecipeButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        var iconFont = (FontFamily)FindResource("IconFont");
        var accent = (Brush)FindResource("Accent");

        MenuItem MakeItem(string title, string? tip, bool selected, Action onPick)
        {
            var item = new MenuItem { Header = title, ToolTip = tip };
            if (selected)
                item.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };
            item.Click += (_, _) => onPick();
            return item;
        }

        menu.Items.Add(MakeItem(
            "По пресету",
            "Отдельный профиль не создаётся — действуют секции выбранного пресета.",
            string.IsNullOrWhiteSpace(_siteRecipe),
            () =>
            {
                _siteRecipe = null;
                UpdateSiteRecipeLabel();
                ShowSitePlan();
            }));

        if (_preset is not null)
        {
            var probe = FirstSiteProbeHost(BuildSitePlan());
            menu.Items.Add(MakeItem(
                "Выбрать и проверить в окне рецептов…",
                "Открыть полный список рецептов пресета и каталога с проверкой каждого по очереди.",
                false,
                () =>
                {
                    var window = new RecipeWindow(probe ?? "сайта", probe ?? string.Empty, _preset, presetOnlyIfKnown: false)
                    {
                        Owner = this,
                    };

                    if (window.ShowDialog() != true)
                        return;

                    _siteRecipe = string.IsNullOrEmpty(window.Chosen) ? null : window.Chosen;
                    UpdateSiteRecipeLabel();
                    ShowSitePlan();
                }));
        }

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

        foreach (var recipe in RecipeCatalog.All)
        {
            if (recipe.Id.Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase))
                continue;

            bool selected = string.Equals(_siteRecipe, recipe.Id, StringComparison.OrdinalIgnoreCase);
            menu.Items.Add(MakeItem(
                recipe.Title,
                recipe.What,
                selected,
                () =>
                {
                    _siteRecipe = recipe.Id;
                    UpdateSiteRecipeLabel();
                    ShowSitePlan();
                }));
        }

        menu.IsOpen = true;
    }

    private async void OnAutoPickSiteRecipe(object sender, RoutedEventArgs e)
    {
        if (_sitePicking is not null)
        {
            _sitePicking.Cancel();
            return;
        }

        var plan = BuildSitePlan();
        var probe = FirstSiteProbeHost(plan);
        if (probe is null)
            return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _sitePicking = cts;
        var token = cts.Token;

        _siteFixActionMode = null;
        SiteAutoPickButton.Content = "Остановить";
        ButtonGlyph.SetLead(SiteAutoPickButton, "\uE71A");
        SiteRecipeButton.IsEnabled = false;
        Confirm.IsEnabled = false;
        SetSiteFixVisible(true);
        SiteFix.Start();

        var progress = new Progress<string>(text =>
        {
            if (IsLoaded && !token.IsCancellationRequested)
                SiteFix.Now(text);
        });
        var stepDone = new Progress<SiteFixStep>(step =>
        {
            if (IsLoaded && !token.IsCancellationRequested)
            {
                SiteFix.Add(step);
                SiteFixScroll.ScrollToEnd();
            }
        });

        try
        {
            var result = await Task.Run(() => SiteFixer.PickDesyncRecipeAsync(probe, progress, token, stepDone), token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            SiteFix.Finish(result.Steps);
            ShowSiteRecipePick(result);
            SiteFixScroll.ScrollToHome();

            Journal.Write("автоподбор", $"добавление маршрута «{probe}» (рецепт десинка): "
                + string.Join("; ", result.Steps.Select(s => $"{s.Path} — {(s.Works ? "да" : "нет")}, {s.Detail}"))
                + (result.Found is { } found
                    ? $" → {found}" + (result.RecipeId is { } id ? $", рецепт {id}" : string.Empty)
                    : " → не подобран"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (IsLoaded && !_life.IsCancellationRequested)
            {
                SiteFix.Outcome(FixProgress.Glyphs.Warning, "Warn", "Автоподбор остановлен", null);
                SiteFixScroll.ScrollToHome();
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SiteFix.Outcome(FixProgress.Glyphs.Warning, "Warn", "Подбор рецепта не удался", ex.GetBaseException().Message);
                SiteFixScroll.ScrollToHome();
            }
        }
        finally
        {
            if (ReferenceEquals(_sitePicking, cts))
                _sitePicking = null;

            cts.Dispose();

            if (IsLoaded)
            {
                SiteAutoPickButton.Content = "Автоподбор рецепта";
                ButtonGlyph.SetLead(SiteAutoPickButton, "\uE945");
                SiteRecipeButton.IsEnabled = true;

                if (ActiveTab == RouteAddTab.Site)
                    ShowSitePlan();
            }
        }
    }

    internal void ShowSiteRecipePick(SiteFixResult result)
    {
        SetSiteFixVisible(true);

        if (result.Steps.Count == 0)
        {
            _siteFixActionMode = null;
            SiteFix.Outcome(FixProgress.Glyphs.Warning, "Warn", result.Summary, result.Advice);
            return;
        }

        if (result.Found == RoutingMode.Desync)
        {
            _siteFixActionMode = null;
            _siteRecipe = result.RecipeId;
            UpdateSiteRecipeLabel();
            ShowSitePlan();

            if (result.RecipeId is not null)
            {
                SiteFix.Outcome(FixProgress.Glyphs.Ok, "Accent",
                    $"Подобран рецепт «{result.Recipe}»",
                    "Рецепт выбран выше — запишется по «Добавить», заработает после перезапуска движков.");
            }
            else
            {
                SiteFix.Outcome(FixProgress.Glyphs.Ok, "Accent",
                    "Открывается с десинком пресета",
                    "Отдельный рецепт не нужен — оставил «По пресету».");
            }

            return;
        }

        if (result.Ours is { } section)
        {
            _siteFixActionMode = null;
            SiteFix.Outcome(
                FixProgress.Glyphs.Warning,
                "Warn",
                $"Закрывает наш десинк ({section})",
                result.Advice ?? result.Summary);
            return;
        }

        if (result.Found == RoutingMode.Direct)
        {
            _siteFixActionMode = RoutingMode.Direct;
            SiteFix.Outcome(
                FixProgress.Glyphs.Ok,
                "Accent",
                $"{result.Host} открывается напрямую и без десинка",
                result.Advice ?? result.Summary,
                action: "Выбрать «Напрямую»");
            return;
        }

        var lastReport = result.Steps.LastOrDefault(s => s.Report is not null)?.Report;
        bool vpnNotIndicated = lastReport is { BehindBotWall: true } or { ServerUnresponsive: true }
            || lastReport is { Kind: BlockKind.NoAddress or BlockKind.Handshake or BlockKind.NotHttps }
            || result.Steps.Any(s => s.Path.Contains("пин", StringComparison.OrdinalIgnoreCase) && !s.Works);

        if (vpnNotIndicated)
        {
            _siteFixActionMode = null;
            SiteFix.Outcome(FixProgress.Glyphs.Warning, "Warn", result.Summary, result.Advice);
            return;
        }

        _siteFixActionMode = RoutingMode.Proxy;
        SiteFix.Outcome(FixProgress.Glyphs.No, "Danger",
            result.Summary,
            result.Advice,
            action: "Выбрать «Через VPN»");
    }

    private void OnSiteFixAction(object sender, RoutedEventArgs e)
    {
        if (_siteFixActionMode == RoutingMode.Direct)
            SiteDirect.IsChecked = true;
        else if (_siteFixActionMode == RoutingMode.Proxy)
            SiteVpn.IsChecked = true;
    }

    private void ShowSitePlan()
    {
        var plan = BuildSitePlan();
        var mode = ChosenSiteMode;
        bool desync = mode == RoutingMode.Desync;
        var probe = FirstSiteProbeHost(plan);
        bool multi = plan.Count >= 2;
        bool asHostList = multi && SeparateRulesCheck.IsChecked != true;

        SiteDesyncRow.Visibility = desync ? Visibility.Visible : Visibility.Collapsed;
        if (!desync)
            SetSiteFixVisible(false);

        HostListPanel.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        ListNameBox.IsEnabled = asHostList;

        // DNS применяется только когда есть хотя бы один домен (голым IP-правилам DNS не нужен).
        bool canDns = plan.Sites.Count > 0 || plan.Count == 0;
        SiteDnsButton.IsEnabled = canDns;
        if (!canDns && _siteDns is not null)
        {
            _siteDns = null;
            UpdateSiteDnsLabel();
        }

        string? resolvedListName = null;
        bool listNameInvalid = false;
        bool listAlreadyExists = false;

        if (asHostList)
        {
            var suggested = RouteListInput.SuggestListName(plan, FolderBox.Text.Trim(), _sourceFileName);
            Hint.SetText(ListNameBox, $"авто: {suggested} ({OwnLists.PathFor(suggested)})");

            var manual = ListNameBox.Text.Trim();
            if (manual.Length == 0)
            {
                resolvedListName = suggested;
            }
            else
            {
                resolvedListName = OwnLists.Normalize(manual);
                listNameInvalid = resolvedListName is null;
            }

            if (resolvedListName is not null)
                listAlreadyExists = OwnLists.Exists(resolvedListName);
        }

        SiteAutoPickButton.IsEnabled = _sitePicking is not null || probe is not null;
        SiteAutoPickButton.ToolTip = probe is null
            ? "Впишите хотя бы один сайт (например, example.com) — рецепты подбираются по имени сайта."
            : plan.Sites.Count > 1
                ? $"Проверит первый сайт ({probe}) и подберёт рабочий рецепт десинка для всего списка."
                : $"Проверит {probe} и подберёт рабочий рецепт десинка через пробный winws2.";

        var lines = new List<string>();

        if (listNameInvalid)
        {
            lines.Add("Название списка — буквы, цифры, точка, дефис или подчёркивание (до 64 знаков).");
        }
        else if (plan.Count > 0)
        {
            if (asHostList && resolvedListName is not null)
            {
                var path = OwnLists.PathFor(resolvedListName);
                lines.Add(listAlreadyExists
                    ? $"Список «{resolvedListName}» ({path}) уже есть — допишутся новые записи ({plan.Count}), маршрут обновится."
                    : $"Создастся единый список «{resolvedListName}» ({path}, записей: {plan.Count}).");

                if (plan.Overrides.Count > 0)
                    lines.Add($"Из них {plan.Overrides.Count} сейчас идут другим путём по маршруту сервиса — список их перекроет ({Some(plan.Overrides)}).");
            }
            else
            {
                lines.Add($"Добавится: {plan.Count}"
                    + (plan.Overrides.Count > 0
                        ? $" — из них {plan.Overrides.Count} сейчас идут другим путём по маршруту сервиса, своё правило его перекроет ({Some(plan.Overrides)})"
                        : string.Empty)
                    + ".");
            }
        }

        if (plan.AlreadyOwn.Count > 0)
            lines.Add($"Уже есть своим правилом, путь меняется в его строке: {Some(plan.AlreadyOwn)}.");

        if (plan.SameRoute.Count > 0)
            lines.Add($"Уже идут {ModeWords(mode)} по маршруту сервиса — пропущены: {Some(plan.SameRoute)}.");

        if (plan.ProgramOwn.Count > 0)
            lines.Add($"Имена самой программы — пропущены: {Some(plan.ProgramOwn)}.");

        if (plan.NotNames.Count > 0)
            lines.Add($"Не похоже на сайт или адрес: {Some(plan.NotNames)}.");

        if (desync && plan.Count > 0 && !string.IsNullOrWhiteSpace(_siteRecipe))
        {
            var title = RecipeCatalog.Find(_siteRecipe)?.Title ?? _siteRecipe;
            lines.Add($"Рецепт десинка: «{title}»"
                + (plan.Subnets.Count > 0 ? " (для сайтов; адреса и подсети идут без рецепта)." : "."));
        }

        SiteSummary.Text = string.Join("\n", lines);
        SiteSummary.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Confirm.Content = plan.Count == 0
            ? "Добавить"
            : asHostList
                ? (listAlreadyExists ? "Дописать в список" : "Создать список")
                : $"Добавить {plan.Count}";
        Confirm.IsEnabled = plan.Count > 0 && !listNameInvalid && _sitePicking is null;
    }

    // ==================== Вкладка 2: Программы ====================

    private ProgramCategory ActiveCategory =>
        CatGames.IsChecked == true ? ProgramCategory.Games
        : CatInstalled.IsChecked == true ? ProgramCategory.Installed
        : ProgramCategory.Running;

    private RoutingMode ChosenProgramMode =>
        ProgVpn.IsChecked == true ? RoutingMode.Proxy
        : ProgDirect.IsChecked == true ? RoutingMode.Direct
        : RoutingMode.Desync;

    private void EnsureProgramsLoaded()
    {
        if (_programsLoaded || _programsLoading)
            return;

        _programsLoading = true;
        ProgramStatus.Text = "Ищу запущенные программы, игры и установленные приложения…";

        var token = _life.Token;

        _ = Task.Run(() =>
        {
            try
            {
                var running = InstalledPrograms.ListRunning();
                if (token.IsCancellationRequested)
                    return;

                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsLoaded || token.IsCancellationRequested)
                        return;

                    _running.Clear();
                    _running.AddRange(running);
                    RefreshProgramList();
                });

                var games = InstalledPrograms.ListGames();
                if (token.IsCancellationRequested)
                    return;

                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsLoaded || token.IsCancellationRequested)
                        return;

                    _games.Clear();
                    _games.AddRange(games);
                    RefreshProgramList();
                });

                var installed = InstalledPrograms.ListInstalled();
                if (token.IsCancellationRequested)
                    return;

                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsLoaded || token.IsCancellationRequested)
                        return;

                    _installed.Clear();
                    _installed.AddRange(installed);
                    _programsLoaded = true;
                    _programsLoading = false;
                    RefreshProgramList();
                });
            }
            catch (Exception)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _programsLoading = false;
                    if (IsLoaded && !token.IsCancellationRequested)
                        ProgramStatus.Text = "Не удалось прочитать список программ — выберите .exe вручную.";
                });
            }
        }, token);
    }

    private void OnProgramSearch(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
            return;

        if (string.IsNullOrWhiteSpace(ProgramSearch.Text))
        {
            _programSearchDebounce.Stop();
            RefreshProgramList();
            return;
        }

        _programSearchDebounce.Stop();
        _programSearchDebounce.Start();
    }

    private void OnProgramCategoryChanged(object sender, RoutedEventArgs e)
    {
        if (_ready)
            RefreshProgramList();
    }

    private void OnProgramRouteChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready)
            return;

        ProgUdpButton.Visibility = ChosenProgramMode == RoutingMode.Desync
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (ActiveTab == RouteAddTab.Program)
            ShowProgramSummary();
    }

    private void OnPickProgUdp(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = ProgUdpButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        var iconFont = (FontFamily)FindResource("IconFont");
        var accent = (Brush)FindResource("Accent");

        MenuItem MakeItem(string title, string? tip, bool selected, Action onPick)
        {
            var item = new MenuItem { Header = title, ToolTip = tip };
            if (selected)
                item.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };
            item.Click += (_, _) => onPick();
            return item;
        }

        menu.Items.Add(MakeItem(
            "По пресету",
            "Отдельный UDP-профиль не создаётся — действуют секции выбранного пресета.",
            string.IsNullOrWhiteSpace(_progUdpRecipe),
            () =>
            {
                _progUdpRecipe = null;
                UpdateProgUdpLabel();
            }));

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

        foreach (var recipe in UdpRecipeCatalog.All)
        {
            bool selected = string.Equals(_progUdpRecipe, recipe.Id, StringComparison.OrdinalIgnoreCase);
            menu.Items.Add(MakeItem(
                recipe.Title,
                recipe.What,
                selected,
                () =>
                {
                    _progUdpRecipe = recipe.Id;
                    UpdateProgUdpLabel();
                }));
        }

        menu.IsOpen = true;
    }

    private void UpdateProgUdpLabel()
    {
        var info = UdpRecipeCatalog.Find(_progUdpRecipe);
        ProgUdpButton.Content = info is not null ? $"UDP и игры: {info.ShortTitle}" : "UDP и игры: по пресету";
    }

    private void OnPickExeFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите программы",
            Filter = "Программы (*.exe)|*.exe",
            Multiselect = true,
        };

        if (dialog.ShowDialog(this) != true)
            return;

        AddManualExeFiles(dialog.FileNames);
    }

    private void AddManualExeFiles(IEnumerable<string> paths)
    {
        int added = 0;

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                continue;

            var exeName = Path.GetFileName(path);
            if (ProgramRoutes.Normalize(exeName) is not { } normalized)
                continue;

            var program = new DiscoveredProgram(normalized, normalized, path, ActiveCategory, "файл");

            if (!_manualExe.Any(p => string.Equals(p.ExeName, normalized, StringComparison.OrdinalIgnoreCase)))
                _manualExe.Add(program);

            if (!_existingPrograms.Contains(normalized))
            {
                _picked[normalized] = program;
                added++;
            }
        }

        RefreshProgramList();
        if (ActiveTab == RouteAddTab.Program)
            ShowProgramSummary();

        if (added == 0)
            ProgramStatus.Text = "Выбранные файлы уже есть в маршрутах или не являются .exe.";
    }

    private void OnToggleProgramRow(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProgramPickRow row } || row.AlreadyAdded)
            return;

        if (_picked.ContainsKey(row.ExeName))
            _picked.Remove(row.ExeName);
        else
            _picked[row.ExeName] = row.Program;

        // Синхронизируем флажок у всех видимых строк с тем же .exe.
        foreach (var visible in _visibleProgramRows)
        {
            if (string.Equals(visible.ExeName, row.ExeName, StringComparison.OrdinalIgnoreCase))
                visible.Selected = _picked.ContainsKey(row.ExeName);
        }

        if (ActiveTab == RouteAddTab.Program)
            ShowProgramSummary();
    }

    private void OnClearPickedPrograms(object sender, RoutedEventArgs e)
    {
        _picked.Clear();
        foreach (var visible in _visibleProgramRows)
            visible.Selected = false;

        if (ActiveTab == RouteAddTab.Program)
            ShowProgramSummary();
    }

    private void RefreshProgramList()
    {
        var query = ProgramSearch.Text.Trim();

        int runCount = _running.Count(p => InstalledPrograms.Matches(p, query));
        int gameCount = _games.Count(p => InstalledPrograms.Matches(p, query));
        int instCount = _installed.Count(p => InstalledPrograms.Matches(p, query));

        CountRunning.Text = runCount.ToString();
        CountGames.Text = gameCount.ToString();
        CountInstalled.Text = instCount.ToString();

        var source = ActiveCategory switch
        {
            ProgramCategory.Games => _games,
            ProgramCategory.Installed => _installed,
            _ => _running,
        };

        var combined = new List<DiscoveredProgram>();
        var seenExe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Вручную выбранные .exe всегда наверху, чтобы человек видел их в любом разделе.
        foreach (var manual in _manualExe)
        {
            if (InstalledPrograms.Matches(manual, query) && seenExe.Add(manual.ExeName))
                combined.Add(manual);
        }

        foreach (var item in source)
        {
            if (!InstalledPrograms.Matches(item, query))
                continue;

            // В «Запущенных» могут быть разные версии с одним именем в разных папках — показываем все;
            // дублируем только проверку уже добавленного вручную .exe.
            if (ActiveCategory == ProgramCategory.Running)
            {
                if (!_manualExe.Any(m => string.Equals(m.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
                    combined.Add(item);
            }
            else if (seenExe.Add(item.ExeName + "|" + item.Path))
            {
                combined.Add(item);
            }
        }

        _visibleProgramRows.Clear();
        foreach (var item in combined)
        {
            bool exists = _existingPrograms.Contains(item.ExeName);
            _visibleProgramRows.Add(new ProgramPickRow
            {
                Program = item,
                AlreadyAdded = exists,
                Selected = !exists && _picked.ContainsKey(item.ExeName),
            });
        }

        ProgramList.ItemsSource = null;
        ProgramList.ItemsSource = _visibleProgramRows;

        if (_programsLoading && source.Count == 0)
        {
            ProgramStatus.Text = "Сканирую…";
        }
        else if (_visibleProgramRows.Count == 0)
        {
            ProgramStatus.Text = query.Length > 0
                ? $"По «{query}» в этом разделе ничего не нашлось. Посмотрите соседние разделы или нажмите «Выбрать .exe…»."
                : ActiveCategory == ProgramCategory.Games
                    ? "Игр в библиотеках Steam и Epic не нашлось — выберите .exe вручную."
                    : "В этом разделе пусто — выберите .exe вручную.";
        }
        else
        {
            ProgramStatus.Text = $"Показано: {_visibleProgramRows.Count}";
        }

        StartProgramIcons(_visibleProgramRows.ToList());
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void StartProgramIcons(IReadOnlyList<ProgramPickRow> rows)
    {
        var next = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _iconLoad, next));
        var token = next.Token;

        // Захватываем CancellationToken до Task.Run: при закрытии окна _life
        // освобождается, и обращение к _life.IsCancellationRequested из фона
        // бросило бы ObjectDisposedException.
        CancellationToken lifeToken;
        try
        {
            lifeToken = _life.Token;
        }
        catch (ObjectDisposedException)
        {
            Interlocked.CompareExchange(ref _iconLoad, null, next);
            next.Dispose();
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                foreach (var row in rows)
                {
                    if (token.IsCancellationRequested || lifeToken.IsCancellationRequested)
                        return;

                    var icon = ProgramIcons.Of(row.Path);
                    if (icon is null)
                        continue;

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!token.IsCancellationRequested && !lifeToken.IsCancellationRequested && IsLoaded)
                            row.Icon = icon;
                    });
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref _iconLoad, null, next);
                next.Dispose();
            }
        });
    }

    private void ShowProgramSummary()
    {
        int count = _picked.Count;
        ClearPickedButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        ProgUdpButton.Visibility = ChosenProgramMode == RoutingMode.Desync
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (count == 0)
        {
            ProgramSummary.Text = string.Empty;
            ProgramSummary.Visibility = Visibility.Collapsed;
            Confirm.Content = "Добавить";
            Confirm.IsEnabled = false;
            return;
        }

        var names = _picked.Values.Select(p => p.ExeName).ToList();
        var pathWord = ModeWords(ChosenProgramMode);
        var udpNote = ChosenProgramMode == RoutingMode.Desync && UdpRecipeCatalog.Find(_progUdpRecipe) is { } udp
            ? $" ({udp.ShortTitle})"
            : string.Empty;

        ProgramSummary.Text = $"Выбрано {Ru.Count(count, "программа", "программы", "программ")} → {pathWord}{udpNote}: {Some(names)}.";
        ProgramSummary.Visibility = Visibility.Visible;
        Confirm.Content = $"Добавить {count}";
        Confirm.IsEnabled = true;
    }

    // ==================== Вкладка 3: Из файла (и перетаскивание) ====================

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (HasDroppedFiles(e))
        {
            e.Effects = DragDropEffects.Copy;
            DropZone.SetResourceReference(Border.BorderBrushProperty, "Accent");
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        DropZone.SetResourceReference(Border.BorderBrushProperty, "Border");
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        DropZone.SetResourceReference(Border.BorderBrushProperty, "Border");
        e.Handled = true;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        // Если перетащили .exe — сразу добавляем их на вкладке «Программа».
        var exes = files.Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        if (exes.Count > 0)
        {
            TabProgram.IsChecked = true;
            EnsureProgramsLoaded();
            AddManualExeFiles(exes);
            return;
        }

        InspectFile(files[0]);
    }

    private static bool HasDroppedFiles(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop)
        && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 };

    private void OnBrowseFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите файл маршрутов или список сайтов",
            Filter = "Маршруты и списки (*.yaml;*.yml;*.txt)|*.yaml;*.yml;*.txt|Все файлы|*.*",
        };

        if (dialog.ShowDialog(this) == true)
            InspectFile(dialog.FileName);
    }

    /// <summary>Разбирает выбранный или перетащенный файл и показывает предпросмотр.</summary>
    internal void InspectFile(string path)
    {
        FileBundlePlan = null;
        FileFullRules = null;

        if (!File.Exists(path))
        {
            TabFile.IsChecked = true;
            ShowFileError(Path.GetFileName(path), "Файл не найден.");
            return;
        }

        // Текстовый список доменов/адресов — сразу переносим на первую вкладку для выбора пути.
        if (path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                const long maxTxtBytes = 2 * 1024 * 1024;
                var info = new FileInfo(path);
                if (info.Length > maxTxtBytes)
                {
                    TabFile.IsChecked = true;
                    ShowFileError(Path.GetFileName(path), "Текстовый список слишком большой (больше 2 МБ).");
                    return;
                }

                var content = File.ReadAllText(path);
                _sourceFileName = Path.GetFileNameWithoutExtension(path);
                ListBox.Text = content;
                TabSite.IsChecked = true;
                ShowSitePlan();
                SiteSummary.Text = $"Прочитано из файла «{Path.GetFileName(path)}».\n" + SiteSummary.Text;
                return;
            }
            catch (Exception ex)
            {
                TabFile.IsChecked = true;
                ShowFileError(Path.GetFileName(path), "Не удалось прочитать файл: " + ex.GetBaseException().Message);
                return;
            }
        }

        TabFile.IsChecked = true;
        FileNameText.Text = Path.GetFileName(path);
        FilePreviewCard.Visibility = Visibility.Visible;

        try
        {
            if (RouteBundles.Looks(path))
            {
                var bundle = RouteBundles.Read(path);
                var plan = RouteBundles.Plan(
                    bundle,
                    UserRulesFile.Load(),
                    AppSettings.Load(AppSettings.DefaultPath),
                    recipeKnown: _preset is null ? null : name => RecipeResolver.Known(_preset, name));

                FileKindText.Text = "Пакет маршрута";

                if (plan.Steps.Count > 0 && plan.Steps.All(s => s.Action == RouteImportAction.Skip))
                {
                    FileSummary.Text = $"Из файла не загрузится ничего: {plan.Steps[0].Note}.";
                    ShowFileButton();
                    return;
                }

                if (plan.Nothing)
                {
                    FileSummary.Text = $"В файле — {bundle.Caption}, и у вас всё уже так же: менять нечего.";
                    ShowFileButton();
                    return;
                }

                FileBundlePlan = plan;
                FileSummary.Text = FormatBundleSummary(plan);
                ShowFileButton();
                return;
            }

            var incoming = RulesShare.Read(path);
            FileKindText.Text = "Все маршруты";

            if (incoming.Count == 0)
            {
                FileSummary.Text = "В файле нет ни одного маршрута — загружать нечего.";
                ShowFileButton();
                return;
            }

            var current = UserRulesFile.Load().Entries;
            var diff = RulesShare.Compare(current, incoming);

            if (diff.Same)
            {
                FileSummary.Text = "Маршруты в файле совпадают с вашими — менять нечего.";
                ShowFileButton();
                return;
            }

            FileFullRules = incoming;
            FileSummary.Text = FormatFullRulesSummary(diff, incoming);
            ShowFileButton();
        }
        catch (Exception ex)
        {
            ShowFileError(Path.GetFileName(path), "Файл не разобрался — это не маршруты NetZapret? " + ex.GetBaseException().Message);
        }
    }

    private void ShowFileError(string fileName, string message)
    {
        FileNameText.Text = fileName;
        FileKindText.Text = "Ошибка";
        FileSummary.Text = message;
        FilePreviewCard.Visibility = Visibility.Visible;
        ShowFileButton();
    }

    private void ShowFileButton()
    {
        bool ready = FileBundlePlan is not null || FileFullRules is not null;
        Confirm.Content = "Загрузить";
        Confirm.IsEnabled = ready;
    }

    private static string FormatBundleSummary(RouteImportPlan plan)
    {
        var text = new StringBuilder();
        var steps = plan.Steps;

        int Of(RouteImportAction action) => steps.Count(s => s.Action == action);

        text.AppendLine($"{Capital(plan.Bundle.Caption)}: {Ru.Count(steps.Count, "маршрут", "маршрута", "маршрутов")}.");

        if (plan.NewProgram)
            text.AppendLine("Такой программы у вас нет — появится со своими списками.");
        else if (plan.NewFolder)
            text.AppendLine("Такой папки у вас нет — появится.");

        text.AppendLine($"Добавится {Of(RouteImportAction.Add)}, заменится {Of(RouteImportAction.Replace)}, "
            + $"уже так {Of(RouteImportAction.Same)}, пропущено {Of(RouteImportAction.Skip)}.");

        AppendListed(text, "Добавится", steps.Where(s => s.Action == RouteImportAction.Add).Select(s => s.Describe()).ToList());
        AppendListed(text, "Заменится", steps.Where(s => s.Action == RouteImportAction.Replace).Select(s => s.Describe()).ToList());
        AppendListed(text, "Пропущено", steps.Where(s => s.Action == RouteImportAction.Skip).Select(s => s.Describe()).ToList());
        AppendListed(text, "Обратите внимание", steps
            .Where(s => s.Action != RouteImportAction.Skip && s.Note is not null)
            .Select(s => $"{s.Name}: {s.Note}")
            .ToList());

        text.AppendLine();
        text.Append("Прежние правила и заменяемые списки сохранятся копией в runtime.");

        return text.ToString();
    }

    private static string FormatFullRulesSummary(RulesDiff diff, IReadOnlyList<UserRuleEntry> incoming)
    {
        var text = new StringBuilder();
        text.AppendLine($"Всего в файле: {incoming.Count}. Добавится {diff.Added.Count}, уйдёт {diff.Removed.Count}, изменится {diff.Changed.Count}.");

        AppendListed(text, "Добавится", diff.Added.Select(RulesShare.Describe).ToList());
        AppendListed(text, "Уйдёт", diff.Removed.Select(RulesShare.Describe).ToList());
        AppendListed(text, "Изменится", diff.Changed.Select(c => RulesShare.Describe(c.Before, c.After)).ToList());

        var missing = RulesShare.MissingLists(incoming);
        if (missing.Count > 0)
        {
            text.AppendLine();
            text.AppendLine($"Списков нет на этой машине ({missing.Count}): "
                + string.Join(", ", missing.Take(6).Select(RulesShare.NameOf))
                + (missing.Count > 6 ? $" и ещё {missing.Count - 6}." : "."));
        }

        if (RoutePins.PinCount(incoming) is > 0 and var pins)
        {
            text.AppendLine();
            text.AppendLine($"Маршрутов с пином: {pins} — их пины встанут в hosts; прежние снимутся.");
        }

        text.AppendLine();
        text.Append("Ваши маршруты заменятся целиком; прежний файл сохранится копией в runtime.");

        return text.ToString();
    }

    private static void AppendListed(StringBuilder text, string head, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
            return;

        text.AppendLine();
        text.AppendLine(head + ":");

        foreach (var line in lines.Take(6))
            text.AppendLine("  " + line);

        if (lines.Count > 6)
            text.AppendLine($"  и ещё {lines.Count - 6}");
    }

    // ==================== Подтверждение / отмена ====================

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        switch (ActiveTab)
        {
            case RouteAddTab.Site:
            {
                var folder = FolderBox.Text.Trim();

                if (folder.Length > FolderNameWindow.MaxLength)
                {
                    SiteSummary.Text = $"Название папки — не длиннее {FolderNameWindow.MaxLength} знаков.";
                    return;
                }

                if (_reservedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                {
                    SiteSummary.Text = $"«{folder}» — папка программы, выберите другое название.";
                    return;
                }

                var plan = BuildSitePlan();
                if (plan.Count == 0)
                    return;

                bool asHostList = plan.Count >= 2 && SeparateRulesCheck.IsChecked != true;
                string? listName = null;

                if (asHostList)
                {
                    var manual = ListNameBox.Text.Trim();
                    listName = manual.Length > 0
                        ? OwnLists.Normalize(manual)
                        : RouteListInput.SuggestListName(plan, folder.Length == 0 ? null : folder, _sourceFileName);

                    if (listName is null)
                    {
                        SiteSummary.Text = "Название списка — буквы, цифры, точка, дефис или подчёркивание (до 64 знаков).";
                        return;
                    }
                }

                ResultKind = RouteAddKind.Sites;
                SitePlan = plan;
                SiteMode = ChosenSiteMode;
                SiteFolder = folder.Length == 0 ? null : folder;
                SiteRecipe = SiteMode == RoutingMode.Desync ? _siteRecipe : null;
                SiteDns = plan.Sites.Count > 0 ? _siteDns : null;
                SitePrepend = SitePosTop.IsChecked == true;
                SiteAsHostList = asHostList;
                SiteListName = listName;
                DialogResult = true;
                return;
            }

            case RouteAddTab.Program:
            {
                if (_picked.Count == 0)
                    return;

                ResultKind = RouteAddKind.Programs;
                SelectedPrograms = _picked.Values.ToList();
                ProgramMode = ChosenProgramMode;
                ProgramUdpRecipe = ProgramMode == RoutingMode.Desync ? _progUdpRecipe : null;
                DialogResult = true;
                return;
            }

            case RouteAddTab.File:
            {
                if (FileBundlePlan is not null)
                {
                    ResultKind = RouteAddKind.Bundle;
                    DialogResult = true;
                }
                else if (FileFullRules is not null)
                {
                    ResultKind = RouteAddKind.FullRules;
                    DialogResult = true;
                }
                return;
            }
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private static string Some(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" и ещё {names.Count - 5}" : string.Empty);

    private static string ModeWords(RoutingMode mode) => mode switch
    {
        RoutingMode.Proxy => "через VPN",
        RoutingMode.Desync => "десинком",
        _ => "напрямую",
    };

    private static string Capital(string text) =>
        text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
