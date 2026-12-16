using System.Windows;
using System.Windows.Controls.Primitives;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Zapret;
using NetZapret.Proxy;

namespace NetZapret.Gui.Views;

/// <summary>
/// Настройки маршрутов — отдельным окном, как «Настройки туннеля» у вкладки VPN.
/// </summary>
/// <remarks>
/// Оба выключателя Discord движкам безразличны: первый решает, предлагать ли
/// перезапуск Discord, второй читает сторож голоса (DiscordVoiceWatch)
/// на каждом круге. Перезапуск движков предлагают только пины напрямую:
/// десинк подхватывает список щита сам, а туннелю прибитые адреса имён
/// «через VPN» достаются только при сборке конфига.
/// </remarks>
public partial class RoutesSettingsWindow : Window
{
    /// <summary>
    /// Пины сервиса без своей части в «Маршрутах» (ntc.party, Render, Supercell).
    /// </summary>
    /// <remarks>
    /// С 13.11 пин сервиса — особый путь в окне пути своей части (владелец 12.11);
    /// здесь остаются только решения, у которых части нет (RouteSpecialPaths.Homeless).
    /// </remarks>
    private IReadOnlyList<PinSolution> _solutions = [];

    /// <summary>Есть ли IPv6; <c>null</c> — ещё не проверено.</summary>
    private bool? _ipV6;

    private readonly CancellationTokenSource _life = new();

    public RoutesSettingsWindow()
    {
        InitializeComponent();

        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height - 40);

        try
        {
            Show(AppSettings.Load(AppSettings.DefaultPath));
        }
        catch (Exception ex)
        {
            Status.Text = "Настройки не прочитались: " + ex.GetBaseException().Message;
        }

        Closed += (_, _) => _life.Cancel();

        Loaded += async (_, _) =>
        {
            var token = _life.Token;

            try
            {
                // Разбор списка «бездомных» решений с диска и 3-секундная проба IPv6 — в фоне.
                var solutionsTask = Task.Run(() => NetZapret.Supervisor.RouteSpecialPaths.Homeless(ZapretPaths.Discover()?.Root), token);
                var ipV6Task = HostsEditor.HasIpV6Async(token);

                _solutions = await solutionsTask;
                if (!IsLoaded || token.IsCancellationRequested)
                    return;

                ShowSolutions();

                _ipV6 = await ipV6Task;
                if (!IsLoaded || token.IsCancellationRequested)
                    return;

                ShowSolutions();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (IsLoaded)
                    Status.Text = "Пины напрямую не прочитались: " + ex.GetBaseException().Message;
            }
        };
    }

    private void ShowSolutions()
    {
        try
        {
            Solutions.ItemsSource = PinSolutionRows.Build(_solutions, _ipV6, s => PinSolutions.StateOf(s));
        }
        catch (Exception ex)
        {
            Status.Text = "Пины напрямую не прочитались: " + ex.GetBaseException().Message;
        }
    }

    private bool _togglingSolution;

    private async void OnSolution(object sender, RoutedEventArgs e)
    {
        if (_togglingSolution
            || sender is not ToggleButton { Tag: string id } button
            || _solutions.FirstOrDefault(s => s.Id == id) is not { } solution)
        {
            return;
        }

        _togglingSolution = true;
        button.IsEnabled = false;
        bool hasIpV6 = _ipV6 ?? false;

        try
        {
            var outcome = await Task.Run(() =>
            {
                var was = PinSolutions.StateOf(solution);
                PinResult result;

                if (was.On)
                {
                    result = PinSolutions.Disable(solution);
                }
                else
                {
                    if (PinSolutions.Unavailable(solution, hasIpV6) is { } why)
                        return (Changed: false, Text: $"{solution.Name}: {why}.");

                    result = PinSolutions.Enable(solution, hasIpV6);
                }

                var settings = AppSettings.Load(AppSettings.DefaultPath);

                // Щит перечитывается winws2 сам, при смене файла: пометка пина
                // действует без перезапуска. Движки стоят — файл просто перепишется
                // заново при запуске.
                TunnelConfig.WriteDesyncLists(settings);

                var said = result.Reverted
                    ?? (was.On
                        ? $"{solution.Name}: пины сняты."
                        : $"{solution.Name}: прибито имён — {PinSolutions.StateOf(solution).Pinned}.")
                    + (result.Shadowed.Count == 0
                        ? string.Empty
                        : $" Ниже в hosts есть чужие строки на те же имена: {string.Join(", ", result.Shadowed.Take(2))}.");

                if (!was.On && result.Reverted is null)
                    said += Blockers(solution, settings);

                return (Changed: true, Text: said);
            });

            if (outcome.Changed)
                _ = HostsEditor.FlushDnsAsync();

            if (!IsLoaded)
                return;

            Status.Text = outcome.Text;

            if (outcome.Changed)
                (Owner as MainWindow)?.OfferRestart("Пины в hosts изменены");
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = $"{solution.Name}: не записалось — " + ex.GetBaseException().Message;
        }
        finally
        {
            _togglingSolution = false;
            if (IsLoaded)
            {
                button.IsEnabled = true;
                ShowSolutions();
            }
        }
    }

    /// <summary>Чем маршруты помешают решению — пусто, если ничем.</summary>
    private static string Blockers(PinSolution solution, AppSettings settings)
    {
        try
        {
            var (engine, _) = RuleSetExpander.LoadFor(settings);
            var blockers = PinSolutions.RouteBlockers(solution, engine.RuleSet, settings.NeedsProxy);

            if (blockers.Count == 0)
                return string.Empty;

            var direct = blockers.Any(b => b.Why == DesyncBypass.Direct);

            return $" Но {blockers.Count} из {solution.Names.Count} имён "
                + (direct ? "стоят «напрямую»" : "стоят «через VPN», а туннель выключен")
                + " — десинка им не будет. Поставьте части сервиса «десинк» в «Маршрутах».";
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private void Show(AppSettings settings)
    {
        Restart.IsChecked = settings.OfferDiscordRestart;
        RestartWord.Text = settings.OfferDiscordRestart ? "вкл." : "выкл.";

        Learn.IsChecked = settings.LearnDiscordVoice;
        LearnWord.Text = settings.LearnDiscordVoice ? "вкл." : "выкл.";

        LearnRoblox.IsChecked = settings.LearnRobloxServers;
        LearnRobloxWord.Text = settings.LearnRobloxServers ? "вкл." : "выкл.";

        LearnArc.IsChecked = settings.LearnArcRaidersServers;
        LearnArcWord.Text = settings.LearnArcRaidersServers ? "вкл." : "выкл.";
    }

    private void OnLearnRoblox(object sender, RoutedEventArgs e)
    {
        bool on = LearnRoblox.IsChecked == true;

        Save(s => s with { LearnRobloxServers = on },
            on ? "Адреса серверов Roblox дописываются, пока его серверы «через VPN»."
               : "Список серверов Roblox больше не пополняется сам.");
    }

    private void OnLearnArc(object sender, RoutedEventArgs e)
    {
        bool on = LearnArc.IsChecked == true;

        Save(s => s with { LearnArcRaidersServers = on },
            on ? "Адреса серверов ARC Raiders дописываются, пока её серверы «через VPN» и игра запущена."
               : "Список серверов ARC Raiders больше не пополняется сам.");
    }

    private void OnRestart(object sender, RoutedEventArgs e)
    {
        bool on = Restart.IsChecked == true;

        Save(s => s with { OfferDiscordRestart = on },
            on ? "После смены маршрута Discord программа предложит перезапустить его."
               : "Перезапуск Discord больше не предлагается.");
    }

    private void OnLearn(object sender, RoutedEventArgs e)
    {
        bool on = Learn.IsChecked == true;

        Save(s => s with { LearnDiscordVoice = on },
            on ? "Адреса голоса Discord дописываются, пока голос «через VPN»."
               : "Список голоса Discord больше не пополняется сам.");
    }

    /// <summary>Перечитать, изменить, записать — окно могло пережить чужую правку настроек.</summary>
    private void Save(Func<AppSettings, AppSettings> change, string said)
    {
        try
        {
            var next = change(AppSettings.Load(AppSettings.DefaultPath));

            next.Save(AppSettings.DefaultPath);
            Show(next);
            Status.Text = said;
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
            Show(AppSettings.Load(AppSettings.DefaultPath));
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
