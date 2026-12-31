using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetZapret.Core;
using NetZapret.Core.Profiles;

namespace NetZapret.Gui.Views;

/// <summary>
/// Компактный переключатель сетевых профилей на продвинутой «Главной».
/// </summary>
public partial class StatusView
{
    private IReadOnlyList<NetworkProfileSummary> _homeProfiles = [];
    private bool _homeProfileBusy;

    private void OnProfilesChanged()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded)
                return;

            ClearReadCaches();
            Update();
        });
    }

    internal void ShowHomeProfile(IReadOnlyList<NetworkProfileSummary> profiles)
    {
        _homeProfiles = profiles;

        var active = profiles.FirstOrDefault(p => p.IsActive) ?? profiles.FirstOrDefault();
        HomeProfileLabel.Text = active?.Name ?? NetworkProfileStore.DefaultName;
        HomeProfileButton.ToolTip = active is not null && !string.IsNullOrEmpty(active.SummaryText)
            ? $"Профиль «{active.Name}»\n{active.SummaryText}\n\nНажмите, чтобы переключить профиль сети."
            : "Активный сетевой профиль — нажмите, чтобы переключить";
    }

    private async void OnHomeProfileMenu(object sender, RoutedEventArgs e)
    {
        if (_homeProfileBusy)
            return;

        try
        {
            var profiles = _homeProfiles.Count > 0
                ? _homeProfiles
                : await Task.Run(() => NetworkProfileStore.ListSummaries());

            if (!IsLoaded)
                return;

            ShowHomeProfile(profiles);

            var menu = new ContextMenu
            {
                PlacementTarget = HomeProfileButton,
                Placement = PlacementMode.Bottom,
                VerticalOffset = 4,
            };

            foreach (var profile in profiles)
            {
                var captured = profile;
                var item = new MenuItem
                {
                    Header = captured.Name,
                    IsCheckable = true,
                    IsChecked = captured.IsActive,
                    ToolTip = captured.SummaryText,
                };
                item.Click += async (_, _) =>
                {
                    if (!captured.IsActive)
                        await SwitchHomeProfileAsync(captured.Id);
                };
                menu.Items.Add(item);
            }

            menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

            var create = new MenuItem { Header = "Новый профиль…" };
            create.Click += async (_, _) => await CreateHomeProfileAsync();
            menu.Items.Add(create);

            var manage = new MenuItem { Header = "Управление профилями в «Маршрутах»" };
            manage.Click += (_, _) => Open("routes");
            menu.Items.Add(manage);

            menu.IsOpen = true;
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowProblem("Не удалось прочитать профили: " + ex.GetBaseException().Message);
        }
    }

    private async Task SwitchHomeProfileAsync(string targetId)
    {
        if (_homeProfileBusy)
            return;

        _homeProfileBusy = true;
        HomeProfileButton.IsEnabled = false;

        try
        {
            var outcome = await NetworkProfilesRuntime.SwitchAsync(
                targetId,
                restartEnginesIfRunning: false,
                sourceLabel: "«Главная»");

            if (!IsLoaded)
                return;

            if (!outcome.Ok)
            {
                ShowProblem(outcome.Message);
                return;
            }

            var next = AppSettings.Load(AppSettings.DefaultPath);
            ShowModes(next);
            Update();

            if (outcome.ChangedConfig)
            {
                ShowParamsNotice($"Профиль: {NetworkProfileStore.LoadIndex().Active.Name}");
                this.Offer(outcome.Message);
            }
        }
        finally
        {
            _homeProfileBusy = false;
            if (IsLoaded)
                HomeProfileButton.IsEnabled = true;
        }
    }

    private async Task CreateHomeProfileAsync()
    {
        if (_homeProfileBusy)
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

            _homeProfileBusy = true;
            HomeProfileButton.IsEnabled = false;

            var outcome = await NetworkProfilesRuntime.CreateAsync(name, dialog.CopyCurrent, dialog.SwitchNow);
            if (!IsLoaded)
                return;

            if (!outcome.Ok)
            {
                ShowProblem(outcome.Message);
                return;
            }

            var next = AppSettings.Load(AppSettings.DefaultPath);
            ShowModes(next);
            Update();
            ShowParamsNotice(dialog.SwitchNow ? $"Профиль: {name}" : $"Создан: {name}");

            if (outcome.ChangedConfig)
                this.Offer(outcome.Message);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowProblem("Не удалось создать профиль: " + ex.GetBaseException().Message);
        }
        finally
        {
            _homeProfileBusy = false;
            if (IsLoaded)
                HomeProfileButton.IsEnabled = true;
        }
    }
}
