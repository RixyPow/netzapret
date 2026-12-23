using NetZapret.Core;

namespace NetZapret.Supervisor;

/// <summary>
/// Прокси Telegram без движков: его держит сам процесс окна (<see cref="AppSettings.TelegramProxyAlways"/>).
/// </summary>
/// <remarks>
/// <para>
/// Владелец 12.10: прокси должен жить и при остановленных движках. Поднимается
/// тем же <see cref="TgWsProxyService"/> под своим <see cref="ProcessSupervisor"/>:
/// тот же перезапуск при падении, тот же журнал <c>runtime\tg-ws-proxy.log</c>,
/// а объект задания уносит прокси вместе с окном. Файл состояния — свой:
/// общий говорил бы «Главной», что движки запущены.
/// </para>
/// <para>
/// Надзор движков такой прокси не поднимает (<see cref="AppSettings.TelegramProxyWithEngines"/>).
/// Но надзор, запущенный до включения настройки, свой ещё держит — пока он
/// жив, этот не поднимается: порт один. Окно зовёт <see cref="Sync"/> снова
/// после каждого запуска и остановки движков.
/// </para>
/// </remarks>
public static class TgWsProxyKeeper
{
    private static readonly object Gate = new();
    private static CancellationTokenSource? _stop;
    private static Task? _running;

    public static string StatePath => Path.Combine("runtime", "tg-ws-proxy-state.json");

    /// <summary>Держит ли окно прокси прямо сейчас.</summary>
    public static bool Running
    {
        get
        {
            var running = Volatile.Read(ref _running);
            return running is { IsCompleted: false };
        }
    }

    /// <summary>Поднимает или гасит прокси по настройкам.</summary>
    /// <param name="enginesHoldIt">Надзор движков сам держит прокси — тогда ждём его ухода.</param>
    public static void Sync(AppSettings settings, bool enginesHoldIt)
    {
        bool wanted = settings.TelegramProxy
            && settings.TelegramProxyAlways
            && TgWsProxy.IsSecret(settings.TelegramProxySecret)
            && !enginesHoldIt;

        if (wanted)
            Start(settings);
        else
            Stop();
    }

    private static void Start(AppSettings settings)
    {
        lock (Gate)
        {
            if (_running is { IsCompleted: false })
                return;

            var service = new TgWsProxyService(
                TgWsProxy.Executable(),
                settings.TelegramProxyPort,
                settings.TelegramProxySecret!,
                Path.GetFullPath("."),
                TgWsProxyRoutes.From(settings))
            {
                OutputLogPath = Path.Combine("runtime", "tg-ws-proxy.log"),
                // Пути — замером перед каждым запуском (автонастройка, 03.11): настройки
                // читаются заново, живые домены меняются за минуты (TgProxyTune).
                Routes = ct => NetZapret.Proxy.TgProxyTune.RoutesAsync(AppSettings.Load(AppSettings.DefaultPath), ct),
            };

            if (service.ValidatePrerequisites() is not null)
            {
                service.Dispose();
                return;
            }

            // LogPath = null: свой журнал службы уже идёт в runtime\tg-ws-proxy.log,
            // а общий RollingLog на supervisor.log пересекался бы с SharedLogWriter (02.12).
            var supervisor = new ProcessSupervisor([service], new SupervisorOptions
            {
                StatePath = StatePath,
                LogPath = null,
            });
            _stop?.Dispose();
            _stop = new CancellationTokenSource();
            var token = _stop.Token;

            Volatile.Write(ref _running, Task.Run(() => supervisor.RunAsync(token)));
        }
    }

    /// <summary>
    /// Поднимает прокси окна заново — с ключами из нынешних настроек.
    /// </summary>
    /// <remarks>
    /// Ключи прокси читает только при запуске: путь к Telegram, сменённый на
    /// вкладке, без перезапуска не действует. Не держит окно прокси — ничего
    /// не делает: у движков свой, он меняется с их перезапуском.
    /// </remarks>
    public static void Restart(AppSettings settings, bool enginesHoldIt)
    {
        if (!Running)
            return;

        Stop();
        Sync(settings, enginesHoldIt);
    }

    /// <summary>Гасит прокси окна и ждёт, пока он уйдёт (не дольше 10 с).</summary>
    public static void Stop()
    {
        lock (Gate)
        {
            var stop = _stop;
            var running = _running;

            try
            {
                stop?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                // Ждём внутри Gate: иначе параллельный Start успеет поднять второй
                // tg-ws-proxy на тот же порт, пока первый ещё гаснет.
                running?.Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException)
            {
                // Упал сам — гасить уже нечего.
            }
            finally
            {
                // Очищаем _running и _stop только когда задача реально завершилась:
                // если она подвисла дольше 10 с, параллельный Start() не должен поднимать дубликат на тот же порт.
                if (running is null || running.IsCompleted)
                {
                    Volatile.Write(ref _running, null);
                    _stop = null;
                    stop?.Dispose();
                }
            }
        }
    }
}
