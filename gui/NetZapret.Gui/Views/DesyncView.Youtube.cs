using System.Windows;
using NetZapret.Core;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>
/// Карточка «YouTube» на «Десинке» (14.11): что настроено; «Настроить» открывает окно
/// автонастройки (<see cref="YoutubeTuneWindow"/>) — шаги и таблицы там.
/// </summary>
public partial class DesyncView
{
    private void ShowYoutube(AppSettings settings)
    {
        bool hasPin = !string.IsNullOrWhiteSpace(settings.Youtube?.AppliedServicePin);
        YoutubeOff.Visibility = settings.Youtube is { Active: true } || hasPin ? Visibility.Visible : Visibility.Collapsed;

        YoutubeState.Text = settings.Youtube switch
        {
            { Active: true } tune when hasPin => $"Настроено{When(tune)}: {YoutubeAddon.Describe(tune)}; пин «{tune.AppliedServicePin}».",
            { Active: true } tune => $"Настроено{When(tune)}: {YoutubeAddon.Describe(tune)}.",
            { } tune when hasPin => $"Настроено{When(tune)}: пин «{tune.AppliedServicePin}».",
            { } tune => $"Настроено{When(tune)}: десинку для YouTube ничего не нужно.",
            _ => "Не настроено",
        };
    }

    private static string When(YoutubeTune tune) =>
        tune.Measured is { } at ? $" {at:dd.MM HH:mm}" : string.Empty;

    private readonly List<(YoutubeTuneWindow Window, Action Handler, EventHandler ClosedHandler)> _youtubeWindows = [];

    private void DetachYoutubeWindows()
    {
        foreach (var (window, handler, closedHandler) in _youtubeWindows)
        {
            window.Changed -= handler;
            window.Closed -= closedHandler;
        }

        _youtubeWindows.Clear();
    }

    /// <summary>
    /// Предупреждает перед запуском мастера или снятием автонастройки YouTube/Discord,
    /// если в виджете уже висят другие неприменённые изменения: оба действия сами
    /// перезапускают движки и применят их заодно. Спрашивает строго ДО любых правок.
    /// </summary>
    private bool ConfirmPendingChangesBeforeAutoTune(string actionLabel)
    {
        int pending = PendingChangesService.Current.Count;
        if (pending <= 0 || !EngineControl.IsRunning)
            return true;

        var owner = Window.GetWindow(this);
        var text = $"Есть неприменённые изменения ({pending}).\n\n"
            + $"{actionLabel} автоматически перезапустит движки и применит все ожидающие изменения заодно.\n\n"
            + "Продолжить?";

        var answer = owner is not null
            ? MessageBox.Show(owner, text, "NetZapret", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(text, "NetZapret", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);

        return answer == MessageBoxResult.Yes;
    }

    private void OnYoutubeTune(object sender, RoutedEventArgs e)
    {
        // Если окно автонастройки уже открыто (в том числе из прежнего экземпляра вкладки) —
        // поднимаем его вместо запуска второго параллельного прогона.
        var existing = Application.Current?.Windows.OfType<YoutubeTuneWindow>().FirstOrDefault(w => w.IsLoaded);
        if (existing is not null)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        if (!ConfirmPendingChangesBeforeAutoTune("Автонастройка YouTube"))
            return;

        var window = new YoutubeTuneWindow { Owner = Window.GetWindow(this) };

        void OnChanged() => Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded)
                return;

            try
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                ShowYoutube(settings);
                ShowChosen(settings);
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
            _youtubeWindows.RemoveAll(pair => ReferenceEquals(pair.Window, window));
        };

        window.Changed += OnChanged;
        window.Closed += onClosed;
        _youtubeWindows.Add((window, OnChanged, onClosed));

        window.Show();
    }

    private async void OnYoutubeOff(object sender, RoutedEventArgs e)
    {
        if (!ConfirmPendingChangesBeforeAutoTune("Снятие автонастройки YouTube"))
            return;

        YoutubeOff.IsEnabled = false;

        try
        {
            var before = AppSettings.Load(AppSettings.DefaultPath);
            var info = VideoNodesRun.InspectPreset(before);
            string? removedPin = before.Youtube?.AppliedServicePin;
            string? pinErr = null;
            if (!string.IsNullOrWhiteSpace(removedPin))
                pinErr = await Task.Run(() => VideoNodesRun.RollbackStoredServicePin(removedPin));

            var saved = VideoNodesRun.Save(null, who: "«Десинк», кнопка «Снять»");
            if (!string.IsNullOrWhiteSpace(removedPin))
                YoutubeTuneLog.RolledBack(null, "«Десинк», кнопка «Снять»", removedPin);
            if (!IsLoaded)
                return;

            ShowYoutube(saved);

            // Строка winws2 та же и пин не снимался — движки не трогаем.
            if (string.IsNullOrWhiteSpace(removedPin) && YoutubeAddon.SameLine(before.Youtube, null, info.HasRecipe, info.HasQuicUpgrade))
                return;

            YoutubeState.Text = pinErr is null
                ? "Автонастройка снята — пресет как есть. Перезапуск движков…"
                : $"Автонастройка снята (пин не снялся: {pinErr}). Перезапуск движков…";

            var restarted = await EngineControl.RestartAsync("автонастройка YouTube снята на «Десинке»", CancellationToken.None);

            if (!IsLoaded)
                return;

            YoutubeState.Text = restarted.Ok ? "Не настроено" : "Снята, но движки не перезапустились: " + restarted.Message;
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                YoutubeState.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (IsLoaded)
                YoutubeOff.IsEnabled = true;
        }
    }
}
