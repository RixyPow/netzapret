using NetZapret.Core;
using NetZapret.Core.Notifications;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Фоновая проверка общих объявлений разработчика (<c>docs/notices.json</c>)
/// и ответов по отправленным с этого ПК отчётам.
/// </summary>
/// <remarks>
/// Запускается один раз на процесс (включая <c>--tray</c>). Само ядро
/// <see cref="NotificationHub"/> держит интервал 4 часа и не делает ни одного
/// запроса к воркеру ответов, пока нет открытых обращений.
/// </remarks>
internal static class NotificationsWatch
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(15);

    private static bool _started;

    public static void Start()
    {
        if (_started)
            return;

        _started = true;
        _ = Task.Run(RunAsync);
    }

    /// <summary>Принудительная или обычная проверка (для кнопки «Обновить» и включения тумблера).</summary>
    public static Task<bool> RefreshAsync(bool force, CancellationToken cancellationToken = default)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        return NotificationHub.Default.RefreshAsync(
            settings,
            tunnelProvider: UpdateRun.TunnelForDownload,
            force: force,
            cancellationToken: cancellationToken);
    }

    private static async Task RunAsync()
    {
        try
        {
            await Task.Delay(InitialDelay).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        bool firstRun = true;

        while (!App.Exiting)
        {
            try
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                bool ok = await NotificationHub.Default.RefreshAsync(
                    settings,
                    tunnelProvider: UpdateRun.TunnelForDownload,
                    force: false,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);

                // Если первая проверка при старте не пробилась напрямую, пока движки
                // ещё поднимались — дожидаемся подъёма и повторяем уже через туннель.
                if (firstRun && !ok && !App.Exiting && EngineControl.Coming && !EngineControl.IsRunning)
                {
                    var waitUntil = DateTime.UtcNow.AddSeconds(20);
                    while (!App.Exiting && EngineControl.Coming && !EngineControl.IsRunning && DateTime.UtcNow < waitUntil)
                        await Task.Delay(350).ConfigureAwait(false);

                    if (!App.Exiting && EngineControl.IsRunning)
                    {
                        await NotificationHub.Default.RefreshAsync(
                            AppSettings.Load(AppSettings.DefaultPath),
                            tunnelProvider: UpdateRun.TunnelForDownload,
                            force: true,
                            cancellationToken: CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                Journal.Write("уведомления", "фоновая проверка не удалась: " + ex.GetBaseException().Message);
            }

            firstRun = false;

            try
            {
                await Task.Delay(Tick).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
        }
    }
}
