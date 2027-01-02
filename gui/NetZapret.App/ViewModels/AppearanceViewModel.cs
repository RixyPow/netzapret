using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetZapret.App.Services;
using NetZapret.App.Theme;
using NetZapret.Core;

namespace NetZapret.App.ViewModels;

/// <summary>Карточка темы оформления в разделе «Оформление».</summary>
public sealed class ThemeItemViewModel : ObservableObject
{
    private bool _isSelected;

    public ThemeItemViewModel(ThemeChoice choice, bool isSelected, Action<ThemeItemViewModel> onSelect)
    {
        Choice = choice;
        Id = choice.Id;
        Name = choice.Name;
        AuthorText = string.IsNullOrWhiteSpace(choice.Author) ? "Пользовательская тема" : choice.Author;
        KindLabel = choice.IsLight ? "Светлая" : "Тёмная";
        PreviewBackdrop = new SolidColorBrush(choice.BackdropColor);
        PreviewSurface = new SolidColorBrush(choice.SurfaceColor);
        PreviewAccent = new SolidColorBrush(choice.AccentColor);
        _isSelected = isSelected;
        SelectCommand = new RelayCommand(() => onSelect(this));
    }

    public ThemeChoice Choice { get; }

    public string Id { get; }

    public string Name { get; }

    public string AuthorText { get; }

    public string KindLabel { get; }

    public IBrush PreviewBackdrop { get; }

    public IBrush PreviewSurface { get; }

    public IBrush PreviewAccent { get; }

    public IRelayCommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>
/// ViewModel раздела «Оформление»: выбор темы из <c>themes/</c> с мгновенным применением
/// и настройка скорости анимаций интерфейса.
/// </summary>
public sealed class AppearanceViewModel : PageViewModelBase
{
    private readonly IEngineAppService _service;
    private readonly Action<ThemeChoice>? _onThemeApplied;

    private bool _loading;
    private string _activeThemeName = "Тёмная";
    private bool _animationsEnabled = true;
    private double _animationSpeed = AppSettings.DefaultAnimationSpeed;

    public AppearanceViewModel(IEngineAppService service, Action<ThemeChoice>? onThemeApplied = null)
    {
        _service = service;
        _onThemeApplied = onThemeApplied;

        ResetAnimationSpeedCommand = new RelayCommand(() => AnimationSpeed = AppSettings.DefaultAnimationSpeed);
        RefreshCommand = new RelayCommand(Refresh);

        Refresh();
    }

    public override string PageTitle => "Оформление";

    public ObservableCollection<ThemeItemViewModel> Themes { get; } = [];

    public double MinAnimationSpeed => AppSettings.MinAnimationSpeed;

    public double MaxAnimationSpeed => AppSettings.MaxAnimationSpeed;

    public string ActiveThemeName
    {
        get => _activeThemeName;
        private set => SetProperty(ref _activeThemeName, value);
    }

    public bool AnimationsEnabled
    {
        get => _animationsEnabled;
        set
        {
            if (SetProperty(ref _animationsEnabled, value) && !_loading)
                UpdateSettings(s => s with { Animations = value });
        }
    }

    public double AnimationSpeed
    {
        get => _animationSpeed;
        set
        {
            var clamped = AppSettings.ClampAnimationSpeed(value);
            if (SetProperty(ref _animationSpeed, clamped))
            {
                OnPropertyChanged(nameof(AnimationSpeedLabel));
                if (!_loading)
                    UpdateSettings(s => s with { AnimationSpeed = clamped });
            }
        }
    }

    public string AnimationSpeedLabel =>
        string.Format(CultureInfo.InvariantCulture, "{0:0.00}×", AnimationSpeed);

    public IRelayCommand ResetAnimationSpeedCommand { get; }

    public IRelayCommand RefreshCommand { get; }

    public void SelectTheme(string themeId)
    {
        var item = Themes.FirstOrDefault(t => string.Equals(t.Id, themeId, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
            OnSelectTheme(item);
    }

    public override void Refresh()
    {
        _loading = true;

        try
        {
            var settings = _service.LoadSettings();
            var activeId = string.IsNullOrWhiteSpace(settings.Theme) ? AppTheme.CurrentThemeId : settings.Theme;

            Themes.Clear();
            foreach (var choice in _service.DiscoverThemes())
            {
                bool selected = string.Equals(choice.Id, activeId, StringComparison.OrdinalIgnoreCase);
                Themes.Add(new ThemeItemViewModel(choice, selected, OnSelectTheme));
            }

            ActiveThemeName = Themes.FirstOrDefault(t => t.IsSelected)?.Name ?? AppTheme.Current.Name;
            AnimationsEnabled = settings.Animations;
            AnimationSpeed = AppSettings.ClampAnimationSpeed(settings.AnimationSpeed);
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnSelectTheme(ThemeItemViewModel selected)
    {
        var applied = _service.ApplyTheme(selected.Id);

        foreach (var theme in Themes)
            theme.IsSelected = string.Equals(theme.Id, applied.Id, StringComparison.OrdinalIgnoreCase);

        ActiveThemeName = applied.Name;
        UpdateSettings(s => s with { Theme = applied.Id });
        _onThemeApplied?.Invoke(applied);
    }

    private void UpdateSettings(Func<AppSettings, AppSettings> mutate)
    {
        var updated = mutate(_service.LoadSettings());
        _service.SaveSettings(updated);
    }
}
