using System.Windows;
using NetZapret.Core;
using NetZapret.Proxy;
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
        var pins = settings.Discord?.AppliedServicePins;
        bool hasPins = pins is { Count: > 0 };
        DiscordOff.Visibility = settings.Discord is { Active: true } || hasPins ? Visibility.Visible : Visibility.Collapsed;

        var voiceProgress = settings.Discord is { Active: true } activeTune
            ? DiscordTuner.DescribeVoiceLadder(activeTune.VoiceFakeBlob)
            : null;
        string voiceNextHint = voiceProgress?.NextName is { } nextVoice
            ? $" Голос не завёлся — нажмите «Настроить» без «Снять» (следующая: {nextVoice})."
            : string.Empty;

        DiscordOff.ToolTip = voiceProgress is not null
            ? "Снимает всю автонастройку Discord и сбрасывает перебор подделок голоса на начало. Чтобы перейти к следующей подделке, нажмите «Настроить» без «Снять»."
            : "Снять автонастройку Discord и вернуть пресет как есть.";

        DiscordState.Text = settings.Discord switch
        {
            { Active: true } tune when hasPins => $"Настроено{WhenDiscord(tune)}: {DiscordAddon.Describe(tune)} + пин ({string.Join(", ", pins!)}).{voiceNextHint}",
            { Active: true } tune => $"Настроено{WhenDiscord(tune)}: {DiscordAddon.Describe(tune)}.{voiceNextHint}",
            { } tune when hasPins => $"Настроено{WhenDiscord(tune)}: пин ({string.Join(", ", pins!)}).",
            { } tune => $"Настроено{WhenDiscord(tune)}: десинку для Discord ничего не нужно.",
            _ => "Не настроено",
        };
    }

    private static string WhenDiscord(DiscordTune tune) =>
        tune.Measured is { } at ? $" {at:dd.MM HH:mm}" : string.Empty;

    private readonly List<(DiscordTuneWindow Window, Action Handler, EventHandler ClosedHandler)> _discordWindows = [];

    private void DetachDiscordWindows()
    {
        foreach (var (window, handler, closedHandler) in _discordWindows)
        {
            window.Changed -= handler;
            window.Closed -= closedHandler;
        }

        _discordWindows.Clear();
    }

    private void OnDiscordTune(object sender, RoutedEventArgs e)
    {
        // Не открываем второе параллельное окно автонастройки даже после переключения вкладок,
        // чтобы два прогона не спорили за движки.
        var existing = Application.Current?.Windows.OfType<DiscordTuneWindow>().FirstOrDefault(w => w.IsLoaded);
        if (existing is not null)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        if (!ConfirmPendingChangesBeforeAutoTune("Автонастройка Discord"))
            return;

        var window = new DiscordTuneWindow { Owner = Window.GetWindow(this) };

        void OnChanged() => Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded)
                return;

            try
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                ShowDiscord(settings);
                ShowChosen(settings);
                ShowCapture(settings);
                ShowFakes(settings);
            }
            catch (Exception)
            {
            }
        });

        EventHandler? onClosed = null;
        onClosed = (_, _) =>
        {
            window.Changed -= OnChanged;
            window.Closed -= onClosed;
            _discordWindows.RemoveAll(pair => ReferenceEquals(pair.Window, window));
        };

        window.Changed += OnChanged;
        window.Closed += onClosed;
        _discordWindows.Add((window, OnChanged, onClosed));

        window.Show();
    }

    private async void OnDiscordOff(object sender, RoutedEventArgs e)
    {
        if (!ConfirmPendingChangesBeforeAutoTune("Снятие автонастройки Discord"))
            return;

        DiscordOff.IsEnabled = false;

        try
        {
            var before = AppSettings.Load(AppSettings.DefaultPath);
            var (hasQuic, hasVoiceIp, _, _) = DiscordTuneRun.InspectPreset(before);
            var storedPins = before.Discord?.AppliedServicePins;
            string? pinErr = null;
            if (storedPins is { Count: > 0 })
            {
                pinErr = await Task.Run(() => DiscordTuneRun.RollbackStoredServicePins(storedPins));
                DiscordTuneLog.RolledBack(null, "«Десинк», кнопка «Снять»", storedPins);
            }

            var saved = DiscordTuneRun.Save(null, who: "«Десинк», кнопка «Снять»");
            if (!IsLoaded)
                return;

            ShowDiscord(saved);
            ShowFakes(saved);

            if (storedPins is not { Count: > 0 } && DiscordAddon.SameLine(before.Discord, null, hasQuic, hasVoiceIp))
                return;

            DiscordState.Text = pinErr is null
                ? "Автонастройка снята — пресет как есть. Перезапуск движков…"
                : $"Автонастройка снята (пины сервиса не снялись: {pinErr}). Перезапуск движков…";

            var restarted = await EngineControl.RestartAsync("автонастройка Discord снята на «Десинке»", CancellationToken.None);

            if (!IsLoaded)
                return;

            DiscordState.Text = restarted.Ok
                ? "Не настроено"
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
