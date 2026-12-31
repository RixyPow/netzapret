using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;

namespace NetZapret.Gui.Views;

/// <summary>
/// Диалог создания, переименования, дублирования и импорта сетевого профиля.
/// </summary>
public partial class ProfileDialog : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private readonly IReadOnlyList<NetworkProfileMeta> _existing;
    private readonly string? _exceptId;

    /// <summary>Подтверждённое название профиля; <c>null</c> при отмене.</summary>
    public string? ChosenName { get; private set; }

    /// <summary>При создании: <c>true</c> — копия текущего профиля, <c>false</c> — чистый профиль.</summary>
    public bool CopyCurrent => BaseCopy.IsChecked == true;

    /// <summary>Переключиться ли на профиль сразу после создания/копирования/импорта.</summary>
    public bool SwitchNow => SwitchNowBox.IsChecked == true;

    private ProfileDialog(IReadOnlyList<NetworkProfileMeta> existing, string? exceptId)
    {
        _existing = existing;
        _exceptId = exceptId;

        InitializeComponent();
        TitleBarTheme.Follow(this);

        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    public static ProfileDialog ForCreate(IReadOnlyList<NetworkProfileMeta> existing, string currentName)
    {
        var dialog = new ProfileDialog(existing, exceptId: null)
        {
            Title = "Новый профиль",
        };

        dialog.Head.Text = "Новый профиль";
        dialog.BaseSection.Visibility = Visibility.Visible;
        dialog.BaseCopyTitle.Text = $"Копия текущего («{currentName}»)";
        dialog.SwitchNowBox.Visibility = Visibility.Visible;
        dialog.SwitchNowBox.IsChecked = true;
        dialog.OkButton.Content = "Создать";
        dialog.NameBox.Text = NetworkProfileStore.SuggestUniqueName("Мобильный", existing);
        return dialog;
    }

    public static ProfileDialog ForRename(IReadOnlyList<NetworkProfileMeta> existing, NetworkProfileMeta target)
    {
        var dialog = new ProfileDialog(existing, exceptId: target.Id)
        {
            Title = "Переименовать профиль",
        };

        dialog.Head.Text = "Переименовать профиль";
        dialog.HeadInfo.Visibility = Visibility.Collapsed;
        dialog.OkButton.Content = "Сохранить";
        dialog.NameBox.Text = target.Name;
        return dialog;
    }

    public static ProfileDialog ForDuplicate(IReadOnlyList<NetworkProfileMeta> existing, NetworkProfileMeta source)
    {
        var dialog = new ProfileDialog(existing, exceptId: null)
        {
            Title = "Дублировать профиль",
        };

        dialog.Head.Text = $"Копия «{source.Name}»";
        dialog.HeadInfo.Visibility = Visibility.Collapsed;
        dialog.SwitchNowBox.Visibility = Visibility.Visible;
        dialog.SwitchNowBox.Content = "Переключиться на копию сразу";
        dialog.SwitchNowBox.IsChecked = true;
        dialog.OkButton.Content = "Создать копию";
        dialog.NameBox.Text = NetworkProfileStore.SuggestUniqueName(source.Name + " (копия)", existing);
        return dialog;
    }

    public static ProfileDialog ForImport(IReadOnlyList<NetworkProfileMeta> existing, ProfileImportPreview preview)
    {
        var dialog = new ProfileDialog(existing, exceptId: null)
        {
            Title = "Импорт профиля",
        };

        dialog.Head.Text = "Импорт профиля";
        dialog.ImportCard.Visibility = Visibility.Visible;
        dialog.ImportSummary.Text = preview.SummaryText;

        var notes = new StringBuilder();
        if (preview.MissingLists.Count > 0)
        {
            var sample = string.Join(", ", preview.MissingLists.Take(4).Select(RulesShare.NameOf));
            var tail = preview.MissingLists.Count > 4 ? $" и ещё {preview.MissingLists.Count - 4}" : string.Empty;
            notes.AppendLine($"Списков нет на этой машине ({preview.MissingLists.Count}): {sample}{tail}.");
        }

        if (preview.OwnListsCount > 0)
            notes.AppendLine($"Правил на свои списки: {preview.OwnListsCount} (файлы списков в config\\lists\\own\\ общие).");

        if (preview.PinCount > 0)
            notes.AppendLine($"Маршрутов с пином: {preview.PinCount} — при выборе профиля пины встанут в hosts.");

        notes.Append("Подписки, ключи и оформление не затрагиваются.");

        dialog.ImportDetails.Text = notes.ToString().TrimEnd();
        dialog.ImportDetails.Visibility = Visibility.Visible;

        dialog.SwitchNowBox.Visibility = Visibility.Visible;
        dialog.SwitchNowBox.IsChecked = true;
        dialog.OkButton.Content = "Импортировать";
        dialog.NameBox.Text = preview.SuggestedName;
        return dialog;
    }

    private void OnNameKey(object sender, KeyEventArgs e)
    {
        Problem.Visibility = Visibility.Collapsed;
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        Problem.Visibility = Visibility.Collapsed;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (!NetworkProfileStore.TryValidateName(NameBox.Text, _existing, out var clean, out var error, _exceptId))
        {
            Problem.Text = error ?? "Некорректное название профиля.";
            Problem.Visibility = Visibility.Visible;
            return;
        }

        ChosenName = clean;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
