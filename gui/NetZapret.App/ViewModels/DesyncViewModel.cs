using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetZapret.App.Services;
using NetZapret.Core;

namespace NetZapret.App.ViewModels;

/// <summary>Вариант настройки ширины перехвата десинка (<see cref="CaptureWidth"/>).</summary>
public sealed record CaptureWidthOption(CaptureWidth Width, string Title, string Hint)
{
    public override string ToString() => Title;
}

/// <summary>Карточка пресета в списке раздела «Десинк».</summary>
public sealed class PresetItemViewModel : ObservableObject
{
    private bool _isSelected;

    public PresetItemViewModel(PresetInfo info, bool isSelected, Action<PresetItemViewModel> onSelect)
    {
        Name = info.Name;
        Description = string.IsNullOrWhiteSpace(info.Description)
            ? $"Файл {info.FileName}"
            : info.Description;
        FileName = info.FileName;
        SectionCountText = info.SectionCount == 1
            ? "1 секция"
            : $"Секций: {info.SectionCount}";
        SourceBadge = info.IsFromMod ? "Мод" : "Встроенный";
        _isSelected = isSelected;
        SelectCommand = new RelayCommand(() => onSelect(this));
    }

    public string Name { get; }

    public string Description { get; }

    public string FileName { get; }

    public string SectionCountText { get; }

    public string SourceBadge { get; }

    public IRelayCommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>
/// ViewModel раздела «Десинк»: выбор пресета из <c>ZapretPaths.PresetFiles</c>,
/// тумблер <see cref="AppSettings.GameFilter"/>, оптимизация winws2 и ширина перехвата.
/// </summary>
public sealed class DesyncViewModel : PageViewModelBase
{
    private readonly IEngineAppService _service;
    private readonly Action? _onStateChanged;

    private bool _loading;
    private string _activePresetName = AppSettings.DefaultPresetName;
    private string _presetCountText = "Пресеты не найдены";
    private bool _gameFilter;
    private bool _optimizeWinws = true;
    private CaptureWidthOption _selectedCaptureOption;

    public DesyncViewModel(IEngineAppService service, Action? onStateChanged = null)
    {
        _service = service;
        _onStateChanged = onStateChanged;

        CaptureOptions =
        [
            new CaptureWidthOption(CaptureWidth.Preset, "Как в пресете", "Порты TCP/UDP заданы автором выбранного пресета."),
            new CaptureWidthOption(CaptureWidth.Sites, "Только сайты (80, 443)", "Минимальная нагрузка: только веб-трафик и QUIC."),
            new CaptureWidthOption(CaptureWidth.All, "Широкий перехват (80, 443–65535)", "Все верхние порты для подбора стратегии и игр."),
        ];

        _selectedCaptureOption = CaptureOptions[0];
        RefreshCommand = new RelayCommand(Refresh);

        Refresh();
    }

    public override string PageTitle => "Десинк";

    public ObservableCollection<PresetItemViewModel> Presets { get; } = [];

    public bool HasPresets => Presets.Count > 0;

    public IReadOnlyList<CaptureWidthOption> CaptureOptions { get; }

    public string ActivePresetName
    {
        get => _activePresetName;
        private set => SetProperty(ref _activePresetName, value);
    }

    public string PresetCountText
    {
        get => _presetCountText;
        private set => SetProperty(ref _presetCountText, value);
    }

    public bool GameFilter
    {
        get => _gameFilter;
        set
        {
            if (SetProperty(ref _gameFilter, value) && !_loading)
                UpdateSettings(s => s with { GameFilter = value });
        }
    }

    public bool OptimizeWinws
    {
        get => _optimizeWinws;
        set
        {
            if (SetProperty(ref _optimizeWinws, value) && !_loading)
                UpdateSettings(s => s with { OptimizeWinws = value });
        }
    }

    public CaptureWidthOption SelectedCaptureOption
    {
        get => _selectedCaptureOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedCaptureOption, value) && !_loading)
            {
                OnPropertyChanged(nameof(CaptureHint));
                UpdateSettings(s => s with { Capture = value.Width });
            }
        }
    }

    public string CaptureHint => SelectedCaptureOption.Hint;

    public IRelayCommand RefreshCommand { get; }

    public void SelectPreset(string presetName)
    {
        var item = Presets.FirstOrDefault(p => string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
            OnSelectPreset(item);
    }

    public override void Refresh()
    {
        _loading = true;

        try
        {
            var settings = _service.LoadSettings();
            var loaded = _service.LoadPresets();

            Presets.Clear();
            foreach (var preset in loaded)
            {
                bool selected = string.Equals(preset.Name, settings.PresetName, StringComparison.OrdinalIgnoreCase);
                Presets.Add(new PresetItemViewModel(preset, selected, OnSelectPreset));
            }

            OnPropertyChanged(nameof(HasPresets));
            ActivePresetName = settings.DescribePreset();
            PresetCountText = loaded.Count == 0
                ? "В папке presets/ не найдено ни одного файла пресета."
                : $"Доступно пресетов: {loaded.Count}";

            GameFilter = settings.GameFilter;
            OptimizeWinws = settings.OptimizeWinws;

            var match = CaptureOptions.FirstOrDefault(o => o.Width == settings.Capture) ?? CaptureOptions[0];
            _selectedCaptureOption = match;
            OnPropertyChanged(nameof(SelectedCaptureOption));
            OnPropertyChanged(nameof(CaptureHint));
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnSelectPreset(PresetItemViewModel selected)
    {
        foreach (var preset in Presets)
            preset.IsSelected = ReferenceEquals(preset, selected);

        ActivePresetName = selected.Name;
        UpdateSettings(s => s with { PresetName = selected.Name });
    }

    private void UpdateSettings(Func<AppSettings, AppSettings> mutate)
    {
        var updated = mutate(_service.LoadSettings());
        _service.SaveSettings(updated);
        _onStateChanged?.Invoke();
    }
}
