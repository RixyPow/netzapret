using System.Windows;
using NetZapret.Core;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>
/// Карточка «Discord» на «Десинке» (12.12): состояние автонастройки;
/// «Настроить» открывает окно (<see cref="DiscordTuneWindow"/>), «Снять» возвращает пресет как есть.
/// </summary>
public partial class DesyncView
{
    private void ShowDiscord(AppSettings settings)
    {
        DiscordOff.Visibility = settings.Discord is { Active: true } ? Visibility.Visible : Visibility.Collapsed;

        DiscordState.Text = settings.Discord switch
        {
            { Active: true } tune => $"Настроено{WhenDiscord(tune)}: {DiscordAddon.Describe(tune)}.",
            { } tune => $"Настроено{WhenDiscord(tune)}: десинку для Discord ничего не нужно.",
            _ => "Не настроено: работает как в пресете.",
        };
    }

    private static string WhenDiscord(DiscordTune tune) =>
        tune.Measured is { } at ? $" {at:dd.MM HH:mm}" : string.Empty;

    private readonly List<(DiscordTuneWindow Window, Action Handler)> _discordWindows = [];

    private void DetachDiscordWindows()
    {
        foreach (var (window, handler) in _discordWindows)
            window.Changed -= handler;

        _discordWindows.Clear();
    }

    private void OnDiscordTune(object sender, RoutedEventArgs e)
    {
        // Не открываем второе параллельное окно автонастройки, чтобы два прогона не спорили за движки.
        if (_discordWindows.Count > 0)
        {
            var existing = _discordWindows[0].Window;
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new DiscordTuneWindow { Owner = Window.GetWindow(this) };

        void OnChanged() => Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded)
                return;

            var settings = AppSettings.Load(AppSettings.DefaultPath);
            ShowDiscord(settings);
            ShowChosen(settings);
            ShowCapture(settings);
        });

        window.Changed += OnChanged;
        _discordWindows.Add((window, OnChanged));

        window.Closed += (_, _) =>
        {
            window.Changed -= OnChanged;
            _discordWindows.RemoveAll(pair => ReferenceEquals(pair.Window, window));
        };

        window.Show();
    }

    private async void OnDiscordOff(object sender, RoutedEventArgs e)
    {
        DiscordOff.IsEnabled = false;

        try
        {
            var before = AppSettings.Load(AppSettings.DefaultPath);
            var (hasQuic, hasVoiceIp, _, _) = DiscordTuneRun.InspectPreset(before);
            var saved = DiscordTuneRun.Save(null, who: "«Десинк», кнопка «Снять»");
            ShowDiscord(saved);

            if (DiscordAddon.SameLine(before.Discord, null, hasQuic, hasVoiceIp))
                return;

            DiscordState.Text = "Автонастройка снята — пресет как есть. Перезапуск движков…";

            var restarted = await EngineControl.RestartAsync("автонастройка Discord снята на «Десинке»", CancellationToken.None);

            if (!IsLoaded)
                return;

            DiscordState.Text = restarted.Ok
                ? "Не настроено: работает как в пресете."
                : "Снята, но движки не перезапустились: " + restarted.Message;
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                DiscordState.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (IsLoaded)
                DiscordOff.IsEnabled = true;
        }
    }
}
