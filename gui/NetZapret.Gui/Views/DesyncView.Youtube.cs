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
        YoutubeOff.Visibility = settings.Youtube is { Active: true } ? Visibility.Visible : Visibility.Collapsed;

        YoutubeState.Text = settings.Youtube switch
        {
            { Active: true } tune => $"Настроено{When(tune)}: {YoutubeAddon.Describe(tune)}.",
            { } tune => $"Настроено{When(tune)}: десинку для узлов видео ничего не нужно.",
            _ => "Не настроено: работает как в пресете.",
        };
    }

    private static string When(YoutubeTune tune) =>
        tune.Measured is { } at ? $" {at:dd.MM HH:mm}" : string.Empty;

    private readonly List<(YoutubeTuneWindow Window, Action Handler)> _youtubeWindows = [];

    private void DetachYoutubeWindows()
    {
        foreach (var (window, handler) in _youtubeWindows)
            window.Changed -= handler;

        _youtubeWindows.Clear();
    }

    private void OnYoutubeTune(object sender, RoutedEventArgs e)
    {
        // Если окно автонастройки уже открыто — поднимаем его вместо запуска
        // второго параллельного прогона, который конфликтовал бы за движки.
        if (_youtubeWindows.Count > 0)
        {
            var existing = _youtubeWindows[0].Window;
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new YoutubeTuneWindow { Owner = Window.GetWindow(this) };

        void OnChanged() => Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded)
                return;

            var settings = AppSettings.Load(AppSettings.DefaultPath);
            ShowYoutube(settings);
            ShowChosen(settings);
        });

        window.Changed += OnChanged;
        _youtubeWindows.Add((window, OnChanged));

        window.Closed += (_, _) =>
        {
            window.Changed -= OnChanged;
            _youtubeWindows.RemoveAll(pair => ReferenceEquals(pair.Window, window));
        };

        window.Show();
    }

    private async void OnYoutubeOff(object sender, RoutedEventArgs e)
    {
        YoutubeOff.IsEnabled = false;

        try
        {
            var before = AppSettings.Load(AppSettings.DefaultPath);
            var saved = VideoNodesRun.Save(null, who: "«Десинк», кнопка «Снять»");
            ShowYoutube(saved);

            // Строка winws2 та же (у пресета свой рецепт) — движки не трогаем.
            if (YoutubeAddon.SameLine(before.Youtube, null, VideoNodesRun.PresetHasRecipe(before), VideoNodesRun.PresetHasQuicUpgrade(before)))
                return;

            YoutubeState.Text = "Автонастройка снята — пресет как есть. Перезапуск движков…";

            var restarted = await EngineControl.RestartAsync("автонастройка YouTube снята на «Десинке»", CancellationToken.None);

            if (!IsLoaded)
                return;

            YoutubeState.Text = restarted.Ok ? "Не настроено: работает как в пресете." : "Снята, но движки не перезапустились: " + restarted.Message;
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
