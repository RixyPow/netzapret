using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace NetZapret.App.ViewModels;

/// <summary>
/// Пункт боковой навигации окна с группой, ключом векторной иконки из <c>Theme/Icons.axaml</c> и заголовком.
/// </summary>
public sealed class NavItem : ObservableObject
{
    private bool _isSelected;

    public NavItem(
        string key,
        string group,
        string iconKey,
        string title,
        bool isGroupStart,
        Action<NavItem> onSelect)
    {
        Key = key;
        Group = group;
        IconKey = iconKey;
        Title = title;
        IsGroupStart = isGroupStart;
        SelectCommand = new RelayCommand(() => onSelect(this));
    }

    public string Key { get; }

    public string Group { get; }

    public string IconKey { get; }

    public string Title { get; }

    public bool IsGroupStart { get; }

    public bool ShowGroupHeader => IsGroupStart && !string.IsNullOrEmpty(Group);

    public IRelayCommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
