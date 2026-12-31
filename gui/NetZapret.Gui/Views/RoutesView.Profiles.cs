using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using NetZapret.Core.Profiles;

namespace NetZapret.Gui.Views;

/// <summary>
/// Полоса сетевых профилей на вкладке «Маршруты»: переключение в один клик, создание,
/// переименование, дублирование, экспорт, импорт и удаление.
/// </summary>
public partial class RoutesView
{
    private IReadOnlyList<NetworkProfileSummary> _profiles = [];
    private string _profilesSignature = string.Empty;
    private bool _profileBusy;

    private void ShowProfiles(IReadOnlyList<NetworkProfileSummary> profiles)
    {
        _profiles = profiles;

        var signature = string.Join("|", profiles.Select(p =>
            $"{p.Id}\u001f{p.Name}\u001f{(p.IsActive ? 1 : 0)}\u001f{p.SummaryText}"));

        if (signature == _profilesSignature && ProfilePills.Children.Count == profiles.Count)
            return;

        _profilesSignature = signature;
        ProfilePills.Children.Clear();

        for (int i = 0; i < profiles.Count; i++)
        {
            var profile = profiles[i];
            bool isLast = i == profiles.Count - 1;

            var label = new TextBlock
            {
                Text = profile.Name,
                MaxWidth = 170,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Control.Foreground))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(RadioButton), 1),
            });

            var pill = new RadioButton
            {
                GroupName = "RouteProfile",
                IsChecked = profile.IsActive,
                Tag = profile.Id,
                Content = label,
                Margin = new Thickness(0, 0, isLast ? 0 : 3, 0),
                ToolTip = string.IsNullOrEmpty(profile.SummaryText)
                    ? "Правый клик — переименовать, дублировать, экспорт или удалить"
                    : profile.SummaryText + "\n\nПравый клик — переименовать, дублировать, экспорт или удалить.",
            };
            pill.SetResourceReference(StyleProperty, "Segment");

            var captured = profile;
            pill.Click += async (_, _) => await SwitchProfileAsync(captured.Id);
            pill.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                OpenProfileContextMenu(pill, captured);
            };

            ProfilePills.Children.Add(pill);
        }
    }

    private async Task SwitchProfileAsync(string targetId)
    {
        if (_profileBusy || _filling)
            return;

        var currentActive = _profiles.FirstOrDefault(p => p.IsActive);
        if (currentActive is not null && string.Equals(currentActive.Id, targetId, StringComparison.OrdinalIgnoreCase))
            return;

        _profileBusy = true;
        ProfileBar.IsEnabled = false;

        try
        {
            var outcome = await NetworkProfilesRuntime.SwitchAsync(
                targetId,
                restartEnginesIfRunning: false,
                sourceLabel: "вкладка «Маршруты»");

            if (!IsLoaded)
                return;

            Status.Text = outcome.Message;
            if (outcome.Ok && outcome.ChangedConfig)
                this.Offer(outcome.Message);

            Reload();
        }
        finally
        {
            _profileBusy = false;
            if (IsLoaded)
                ProfileBar.IsEnabled = true;
        }
    }

    private async void OnNewProfile(object sender, RoutedEventArgs e)
    {
        if (_profileBusy)
            return;

        try
        {
            var index = await Task.Run(() => NetworkProfileStore.LoadIndex());
            if (!IsLoaded)
                return;

            var dialog = ProfileDialog.ForCreate(index.Profiles, index.Active.Name);
            dialog.Owner = Window.GetWindow(this);

            if (dialog.ShowDialog() != true || dialog.ChosenName is not { } name)
                return;

            _profileBusy = true;
            ProfileBar.IsEnabled = false;

            var outcome = await NetworkProfilesRuntime.CreateAsync(name, dialog.CopyCurrent, dialog.SwitchNow);
            if (!IsLoaded)
                return;

            Status.Text = outcome.Message;
            if (outcome.Ok && outcome.ChangedConfig)
                this.Offer(outcome.Message);

            Reload();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось создать профиль: " + ex.GetBaseException().Message;
        }
        finally
        {
            _profileBusy = false;
            if (IsLoaded)
                ProfileBar.IsEnabled = true;
        }
    }

    private void OnProfileMenu(object sender, RoutedEventArgs e)
    {
        if (_profileBusy || _profiles.Count == 0)
            return;

        var active = _profiles.FirstOrDefault(p => p.IsActive) ?? _profiles[0];
        OpenProfileContextMenu(ProfileMenuButton, active);
    }

    private void OpenProfileContextMenu(FrameworkElement anchor, NetworkProfileSummary target)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
        };

        var rename = ContextMenuItems.Entry("\uE70F", "Переименовать…", () => _ = RenameProfileAsync(target));
        var duplicate = ContextMenuItems.Entry("\uE8C8", "Дублировать…", () => _ = DuplicateProfileAsync(target));
        var exportItem = ContextMenuItems.Entry("\uE898", "Экспорт в файл…", () => _ = ExportProfileAsync(target));
        var importItem = ContextMenuItems.Entry("\uE896", "Импорт из файла…", () => _ = ImportProfileAsync());

        menu.Items.Add(rename);
        menu.Items.Add(duplicate);
        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });
        menu.Items.Add(exportItem);
        menu.Items.Add(importItem);

        if (_profiles.Count > 1)
        {
            menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });
            var delete = ContextMenuItems.Entry("\uE74D", $"Удалить «{target.Name}»", () => _ = DeleteProfileAsync(target));
            delete.SetResourceReference(ForegroundProperty, "Danger");
            menu.Items.Add(delete);
        }

        menu.IsOpen = true;
    }

    private async Task RenameProfileAsync(NetworkProfileSummary target)
    {
        if (_profileBusy)
            return;

        try
        {
            var index = await Task.Run(() => NetworkProfileStore.LoadIndex());
            if (!IsLoaded)
                return;

            var meta = index.Profiles.FirstOrDefault(p => string.Equals(p.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                ?? new NetworkProfileMeta(target.Id, target.Name, DateTime.UtcNow, DateTime.UtcNow);

            var dialog = ProfileDialog.ForRename(index.Profiles, meta);
            dialog.Owner = Window.GetWindow(this);

            if (dialog.ShowDialog() != true || dialog.ChosenName is not { } name)
                return;

            _profileBusy = true;
            ProfileBar.IsEnabled = false;

            var outcome = await NetworkProfilesRuntime.RenameAsync(target.Id, name);
            if (!IsLoaded)
                return;

            Status.Text = outcome.Message;
            Reload();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось переименовать профиль: " + ex.GetBaseException().Message;
        }
        finally
        {
            _profileBusy = false;
            if (IsLoaded)
                ProfileBar.IsEnabled = true;
        }
    }

    private async Task DuplicateProfileAsync(NetworkProfileSummary target)
    {
        if (_profileBusy)
            return;

        try
        {
            var index = await Task.Run(() => NetworkProfileStore.LoadIndex());
            if (!IsLoaded)
                return;

            var meta = index.Profiles.FirstOrDefault(p => string.Equals(p.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                ?? new NetworkProfileMeta(target.Id, target.Name, DateTime.UtcNow, DateTime.UtcNow);

            var dialog = ProfileDialog.ForDuplicate(index.Profiles, meta);
            dialog.Owner = Window.GetWindow(this);

            if (dialog.ShowDialog() != true || dialog.ChosenName is not { } name)
                return;

            _profileBusy = true;
            ProfileBar.IsEnabled = false;

            var outcome = await NetworkProfilesRuntime.DuplicateAsync(target.Id, name, dialog.SwitchNow);
            if (!IsLoaded)
                return;

            Status.Text = outcome.Message;
            if (outcome.Ok && outcome.ChangedConfig)
                this.Offer(outcome.Message);

            Reload();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось дублировать профиль: " + ex.GetBaseException().Message;
        }
        finally
        {
            _profileBusy = false;
            if (IsLoaded)
                ProfileBar.IsEnabled = true;
        }
    }

    private async Task ExportProfileAsync(NetworkProfileSummary target)
    {
        if (_profileBusy)
            return;

        var dialog = new SaveFileDialog
        {
            Title = $"Экспорт профиля «{target.Name}»",
            FileName = $"netzapret-profile-{target.Id}.nzprofile.json",
            Filter = "Профиль NetZapret (*.nzprofile.json;*.json)|*.nzprofile.json;*.json|Все файлы|*.*",
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        _profileBusy = true;
        ProfileBar.IsEnabled = false;

        try
        {
            var outcome = await NetworkProfilesRuntime.ExportAsync(target.Id, dialog.FileName);
            if (IsLoaded)
                Status.Text = outcome.Message;
        }
        finally
        {
            _profileBusy = false;
            if (IsLoaded)
                ProfileBar.IsEnabled = true;
        }
    }

    private async Task ImportProfileAsync()
    {
        if (_profileBusy)
            return;

        var picker = new OpenFileDialog
        {
            Title = "Импорт профиля NetZapret",
            Filter = "Профиль NetZapret (*.nzprofile.json;*.json)|*.nzprofile.json;*.json|Все файлы|*.*",
        };

        if (picker.ShowDialog(Window.GetWindow(this)) != true)
            return;

        try
        {
            var (preview, index) = await Task.Run(() =>
                (NetworkProfileStore.PreviewImport(picker.FileName), NetworkProfileStore.LoadIndex()));

            if (!IsLoaded)
                return;

            var dialog = ProfileDialog.ForImport(index.Profiles, preview);
            dialog.Owner = Window.GetWindow(this);

            if (dialog.ShowDialog() != true || dialog.ChosenName is not { } name)
                return;

            _profileBusy = true;
            ProfileBar.IsEnabled = false;

            var outcome = await NetworkProfilesRuntime.ImportAsync(preview, name, dialog.SwitchNow);
            if (!IsLoaded)
                return;

            Status.Text = outcome.Message;
            if (outcome.Ok && outcome.ChangedConfig)
                this.Offer(outcome.Message);

            Reload();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось импортировать профиль: " + ex.GetBaseException().Message;
        }
        finally
        {
            _profileBusy = false;
            if (IsLoaded)
                ProfileBar.IsEnabled = true;
        }
    }

    private async Task DeleteProfileAsync(NetworkProfileSummary target)
    {
        if (_profileBusy || _profiles.Count <= 1)
            return;

        var body = target.IsActive
            ? $"Профиль «{target.Name}» ({target.SummaryText}) будет удалён безвозвратно.\n\n"
              + "Программа автоматически переключится на другой оставшийся профиль."
            : $"Профиль «{target.Name}» ({target.SummaryText}) будет удалён безвозвратно.";

        if (!ConfirmDialog.Ask(
                this,
                $"Удалить профиль «{target.Name}»?",
                body,
                "Удалить",
                "Отмена",
                ConfirmTone.Danger))
        {
            return;
        }

        _profileBusy = true;
        ProfileBar.IsEnabled = false;

        try
        {
            var outcome = await NetworkProfilesRuntime.DeleteAsync(target.Id, target.Name);
            if (!IsLoaded)
                return;

            Status.Text = outcome.Message;
            if (outcome.Ok && outcome.ChangedConfig)
                this.Offer(outcome.Message);

            Reload();
        }
        finally
        {
            _profileBusy = false;
            if (IsLoaded)
                ProfileBar.IsEnabled = true;
        }
    }
}
