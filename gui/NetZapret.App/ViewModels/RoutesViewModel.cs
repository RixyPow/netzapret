using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetZapret.App.Services;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;

namespace NetZapret.App.ViewModels;

/// <summary>Кнопка переключения сетевого профиля из <see cref="NetworkProfileStore"/>.</summary>
public sealed class ProfileItemViewModel : ObservableObject
{
    private bool _isActive;

    public ProfileItemViewModel(NetworkProfileSummary summary, Action<ProfileItemViewModel> onSelect)
    {
        Id = summary.Id;
        Name = summary.Name;
        SummaryText = summary.SummaryText;
        RulesCountText = $"Правил: {summary.RulesCount}";
        _isActive = summary.IsActive;
        SelectCommand = new RelayCommand(() => onSelect(this));
    }

    public string Id { get; }

    public string Name { get; }

    public string SummaryText { get; }

    public string RulesCountText { get; }

    public IRelayCommand SelectCommand { get; }

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }
}

/// <summary>Строка маршрута в таблице раздела «Маршруты».</summary>
public sealed class RouteRowViewModel
{
    public RouteRowViewModel(RouteItem item)
    {
        Match = item.Match;
        Value = item.Value;
        Mode = item.Mode;
        Source = item.Source;
        IsOff = item.Off || !item.Enabled;

        MatchLabel = item.Match switch
        {
            MatchKind.Process => "Процесс",
            MatchKind.Domain => "Домен",
            MatchKind.Ip => "IP / сеть",
            MatchKind.IpSet => "Список IP",
            MatchKind.HostList => "Список доменов",
            _ => item.Match.ToString(),
        };

        ModeLabel = item.Off
            ? "Выключено"
            : !item.Enabled
                ? "Отключено"
                : item.Mode switch
                {
                    RoutingMode.Proxy => "Через VPN",
                    RoutingMode.Desync => "Десинк",
                    _ => "Напрямую",
                };

        SourceLabel = item.Source switch
        {
            RuleSource.User => "Своё",
            RuleSource.Setting => "Настройка",
            RuleSource.Fallback => "РФ",
            _ => "Базовое",
        };

        var details = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(item.Recipe))
            details.Add("рецепт: " + item.Recipe);
        if (!string.IsNullOrWhiteSpace(item.Dns))
            details.Add("DNS: " + item.Dns);
        DetailsText = string.Join(" · ", details);
    }

    public MatchKind Match { get; }

    public string MatchLabel { get; }

    public string Value { get; }

    public RoutingMode Mode { get; }

    public string ModeLabel { get; }

    public RuleSource Source { get; }

    public string SourceLabel { get; }

    public bool IsOff { get; }

    public bool IsProxy => !IsOff && Mode == RoutingMode.Proxy;

    public bool IsDesync => !IsOff && Mode == RoutingMode.Desync;

    public string DetailsText { get; }

    public bool HasDetails => !string.IsNullOrEmpty(DetailsText);

    public bool MatchesQuery(string query) =>
        Value.Contains(query, StringComparison.OrdinalIgnoreCase)
        || MatchLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
        || ModeLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
        || SourceLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
        || DetailsText.Contains(query, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// ViewModel раздела «Маршруты»: поиск по правилам пользовательского и базового слоёв
/// и переключение сетевых профилей.
/// </summary>
public sealed class RoutesViewModel : PageViewModelBase
{
    private readonly IEngineAppService _service;
    private readonly Action? _onStateChanged;

    private List<RouteRowViewModel> _allRoutes = [];
    private string _searchQuery = string.Empty;
    private string _activeProfileName = NetworkProfileStore.DefaultName;
    private string _routesSummary = "Правила не загружены";

    public RoutesViewModel(IEngineAppService service, Action? onStateChanged = null)
    {
        _service = service;
        _onStateChanged = onStateChanged;

        ClearSearchCommand = new RelayCommand(() => SearchQuery = string.Empty);
        RefreshCommand = new RelayCommand(Refresh);

        Refresh();
    }

    public override string PageTitle => "Маршруты";

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = [];

    public ObservableCollection<RouteRowViewModel> FilteredRoutes { get; } = [];

    public bool HasRoutes => FilteredRoutes.Count > 0;

    public string ActiveProfileName
    {
        get => _activeProfileName;
        private set => SetProperty(ref _activeProfileName, value);
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasSearchQuery));
                ApplyFilter();
            }
        }
    }

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public string RoutesSummary
    {
        get => _routesSummary;
        private set => SetProperty(ref _routesSummary, value);
    }

    public IRelayCommand ClearSearchCommand { get; }

    public IRelayCommand RefreshCommand { get; }

    public void SwitchProfile(string profileId)
    {
        var item = Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
            OnSelectProfile(item);
    }

    public override void Refresh()
    {
        var settings = _service.LoadSettings();

        Profiles.Clear();
        var profiles = _service.LoadProfiles(settings);
        foreach (var profile in profiles)
            Profiles.Add(new ProfileItemViewModel(profile, OnSelectProfile));

        ActiveProfileName = profiles.FirstOrDefault(p => p.IsActive)?.Name
            ?? NetworkProfileStore.DefaultName;

        _allRoutes = _service.LoadRoutes(settings)
            .Select(item => new RouteRowViewModel(item))
            .ToList();

        ApplyFilter();
    }

    private void OnSelectProfile(ProfileItemViewModel selected)
    {
        if (selected.IsActive)
            return;

        _service.SwitchProfile(selected.Id);
        Refresh();
        _onStateChanged?.Invoke();
    }

    private void ApplyFilter()
    {
        var query = SearchQuery.Trim();
        var matched = string.IsNullOrEmpty(query)
            ? _allRoutes
            : _allRoutes.Where(r => r.MatchesQuery(query)).ToList();

        FilteredRoutes.Clear();
        foreach (var row in matched)
            FilteredRoutes.Add(row);

        OnPropertyChanged(nameof(HasRoutes));
        RoutesSummary = string.IsNullOrEmpty(query)
            ? $"Всего правил: {_allRoutes.Count}"
            : $"Найдено {matched.Count} из {_allRoutes.Count}";
    }
}
