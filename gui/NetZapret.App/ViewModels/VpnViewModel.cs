using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetZapret.App.Services;
using NetZapret.Core;

namespace NetZapret.App.ViewModels;

/// <summary>
/// Строка подписки в разделе «VPN»: показывает только имя и участие в пуле (без ссылки-секрета).
/// </summary>
public sealed class SubscriptionItemViewModel : ObservableObject
{
    private readonly Action<SubscriptionItemViewModel, bool> _onToggle;
    private bool _inPool;

    public SubscriptionItemViewModel(SubscriptionInfo info, Action<SubscriptionItemViewModel, bool> onToggle)
    {
        Index = info.Index;
        Name = info.Name;
        _inPool = info.InPool;
        _onToggle = onToggle;
    }

    public int Index { get; }

    public string Name { get; }

    public bool InPool
    {
        get => _inPool;
        set
        {
            if (SetProperty(ref _inPool, value))
            {
                OnPropertyChanged(nameof(StateText));
                _onToggle(this, value);
            }
        }
    }

    public string StateText => InPool ? "В работе (идёт в пул туннеля)" : "Выключена";
}

/// <summary>
/// ViewModel раздела «VPN»: список подписок без раскрытия URL и переключатели
/// Cloudflare WARP, Kill Switch и защиты от утечки DNS.
/// </summary>
public sealed class VpnViewModel : PageViewModelBase
{
    private readonly IEngineAppService _service;
    private readonly Action? _onStateChanged;

    private bool _loading;
    private bool _warpEnabled;
    private bool _killSwitch;
    private bool _dnsLeakGuard;
    private string _subscriptionsSummary = "нет";
    private string _keysNote = string.Empty;
    private string _statusNote = string.Empty;

    public VpnViewModel(IEngineAppService service, Action? onStateChanged = null)
    {
        _service = service;
        _onStateChanged = onStateChanged;
        RefreshCommand = new RelayCommand(Refresh);

        Refresh();
    }

    public override string PageTitle => "VPN";

    public ObservableCollection<SubscriptionItemViewModel> Subscriptions { get; } = [];

    public bool HasSubscriptions => Subscriptions.Count > 0;

    public string SubscriptionsSummary
    {
        get => _subscriptionsSummary;
        private set => SetProperty(ref _subscriptionsSummary, value);
    }

    public string KeysNote
    {
        get => _keysNote;
        private set
        {
            if (SetProperty(ref _keysNote, value))
                OnPropertyChanged(nameof(HasKeysNote));
        }
    }

    public bool HasKeysNote => !string.IsNullOrWhiteSpace(KeysNote);

    public bool WarpEnabled
    {
        get => _warpEnabled;
        set
        {
            if (SetProperty(ref _warpEnabled, value) && !_loading)
            {
                UpdateSettings(s => s with { WarpEnabled = value });
            }
        }
    }

    public bool KillSwitch
    {
        get => _killSwitch;
        set
        {
            if (SetProperty(ref _killSwitch, value) && !_loading)
            {
                UpdateSettings(s => s with { KillSwitch = value });
            }
        }
    }

    public bool DnsLeakGuard
    {
        get => _dnsLeakGuard;
        set
        {
            if (SetProperty(ref _dnsLeakGuard, value) && !_loading)
            {
                UpdateSettings(s => s with { DnsLeakGuard = value });
            }
        }
    }

    public string StatusNote
    {
        get => _statusNote;
        private set => SetProperty(ref _statusNote, value);
    }

    public IRelayCommand RefreshCommand { get; }

    public override void Refresh()
    {
        _loading = true;

        try
        {
            var settings = _service.LoadSettings();
            var overview = _service.LoadSubscriptions(settings);

            Subscriptions.Clear();
            foreach (var item in overview.Items)
                Subscriptions.Add(new SubscriptionItemViewModel(item, OnSubscriptionToggled));

            OnPropertyChanged(nameof(HasSubscriptions));
            SubscriptionsSummary = overview.Summary;
            KeysNote = overview.KeysCount > 0
                ? $"Отдельных ключей: {overview.KeysCount} ({(overview.KeysInPool ? "в работе" : "выключены")}). Ключи и ссылки скрыты."
                : string.Empty;

            WarpEnabled = settings.WarpEnabled;
            KillSwitch = settings.KillSwitch;
            DnsLeakGuard = settings.DnsLeakGuard;

            UpdateStatusNote(settings);
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnSubscriptionToggled(SubscriptionItemViewModel item, bool inPool)
    {
        if (_loading)
            return;

        _service.SetSubscriptionInPool(item.Index, inPool);
        var settings = _service.LoadSettings();
        SubscriptionsSummary = _service.LoadSubscriptions(settings).Summary;
        UpdateStatusNote(settings);
        _onStateChanged?.Invoke();
    }

    private void UpdateSettings(Func<AppSettings, AppSettings> mutate)
    {
        var updated = mutate(_service.LoadSettings());
        _service.SaveSettings(updated);
        UpdateStatusNote(updated);
        _onStateChanged?.Invoke();
    }

    private void UpdateStatusNote(AppSettings settings)
    {
        var notes = new List<string>();

        if (settings.WarpEnabled)
            notes.Add("Включён Cloudflare WARP — серверы подписок поставлены на паузу.");

        if (settings.KillSwitch && !settings.Engines.TunnelTakesAll)
            notes.Add("Kill Switch активен только в режиме «Туннель» (в «Гибриде» прямой трафик разрешён).");

        if (settings.DnsLeakGuard)
            notes.Add("Защита от утечки DNS блокирует прямые запросы на порт 53 мимо TUN при работающем движке.");

        StatusNote = notes.Count > 0
            ? string.Join(" ", notes)
            : "Ссылки подписок и ключи хранятся локально и никогда не отображаются в интерфейсе.";
    }
}
