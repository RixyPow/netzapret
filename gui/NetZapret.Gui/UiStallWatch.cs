using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace NetZapret.Gui;

/// <summary>
/// Сторож подвисаний: пишет в журнал, когда поток окна занят дольше порога.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 24.09: «интерфейс даже у меня на RTX 4060 подвисать может».
/// Профилировщиком к окну не подключиться — оно работает с правами
/// администратора, — а замер в тестах ловит только то, что догадались
/// открыть. Сторож меряет там, где подвисает на самом деле: у человека,
/// в его разделе, на его данных. Журнал попадает в отчёт для разбора.
/// </para>
/// <para>
/// Устроен просто: фоновый поток раз в четверть секунды ставит в очередь
/// окна пустую задачу и смотрит, когда она выполнится. Опоздание и есть
/// время, на которое окно было занято. Сам сторож ничего в потоке окна
/// не делает, кроме этой пустой задачи.
/// </para>
/// </remarks>
internal static class UiStallWatch
{
    /// <summary>С какого опоздания писать: меньше человек не замечает.</summary>
    private static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(250);

    /// <summary>Когда все окна скрыты в трей, опрашиваем редко — а при открытии окна будимся сразу по событию.</summary>
    private static readonly TimeSpan IdlePeriod = TimeSpan.FromSeconds(15);

    /// <summary>Порог опоздания самого сторожа, за которым машина явно уходила в сон.</summary>
    private static readonly TimeSpan SleepJump = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Какой раздел открыт — чтобы подвисание было к чему привязать.
    /// </summary>
    public static string Section { get; set; } = "Главная";

    private static Thread? _thread;
    private static volatile bool _anyVisible = true;
    private static readonly ManualResetEventSlim Wake = new(false);

    /// <summary>
    /// Будит сторож сразу при показе окна или меню трея, не дожидаясь окончания <see cref="IdlePeriod"/>.
    /// </summary>
    public static void NotifyWindowVisible()
    {
        _anyVisible = true;
        Wake.Set();
    }

    public static void Start(Dispatcher dispatcher)
    {
        if (_thread is not null)
            return;

        _thread = new Thread(() => Watch(dispatcher))
        {
            IsBackground = true,
            Name = "Сторож подвисаний",
        };

        _thread.Start();
    }

    private static bool AnyWindowVisible()
    {
        var app = System.Windows.Application.Current;
        if (app is null)
            return false;

        foreach (System.Windows.Window window in app.Windows)
        {
            if (window.IsVisible)
                return true;
        }

        return false;
    }

    private static void Watch(Dispatcher dispatcher)
    {
        using var answered = new ManualResetEventSlim();
        var signal = new Action(() =>
        {
            _anyVisible = AnyWindowVisible();
            try
            {
                answered.Set();
            }
            catch (ObjectDisposedException)
            {
                // Сторож уже вышел при остановке Dispatcher — игнорируем запоздавший тик.
            }
        });
        var currentProcess = GetCurrentProcess();
        var clock = new Stopwatch();
        var tick = new Stopwatch();

        while (!dispatcher.HasShutdownStarted)
        {
            if (_anyVisible)
            {
                Thread.Sleep(Period);
            }
            else
            {
                // Сбрасываем событие до повторной проверки _anyVisible: конкурентный
                // NotifyWindowVisible() либо пройдёт до Reset (тогда _anyVisible == true),
                // либо поставит Wake после Reset и мгновенно разбудит Wait.
                Wake.Reset();
                if (!_anyVisible)
                    Wake.Wait(IdlePeriod);
            }

            answered.Reset();
            clock.Restart();
            tick.Restart();

            var cpuBefore = ProcessCpuTime(currentProcess);
            var sectionBefore = Section;
            var ownLate = TimeSpan.Zero;

            try
            {
                // Приоритет Input: ниже него идут фоновые задачи, которые
                // и так могут ждать; выше — отрисовка. Опоздание на этом уровне —
                // ровно то, что человек видит как «не отзывается на щелчок».
                dispatcher.BeginInvoke(DispatcherPriority.Input, signal);
            }
            catch (Exception)
            {
                return;
            }

            // Ждём сколько угодно: подвисание на десять секунд тоже надо
            // записать, а не бросить на пороге.
            //
            // Каждое ожидание — секунда; если оно длилось дольше, опоздал уже
            // сам сторож. Его поток окном не занят, и опоздать он может, только
            // если стояла вся машина.
            string? stack = null;

            while (!answered.Wait(TimeSpan.FromSeconds(1)))
            {
                ownLate = CombineOwnLate(ownLate, tick.Elapsed);

                // Секунда прошла, а окно всё стоит — снять, где оно стоит, пока
                // стоит (UiStallStack). После сна/гибернации снимок стека не нужен:
                // он лишний раз тормозит поток окна.
                if (ownLate < SleepJump)
                    stack ??= UiStallStack.Capture(dispatcher.Thread.ManagedThreadId);

                tick.Restart();

                if (dispatcher.HasShutdownStarted)
                    return;
            }

            // Если компьютер уснул внутри последнего answered.Wait(1 с) и после пробуждения
            // поток окна ответил до истечения секунды, цикл завершился без захода в тело —
            // учитываем длительность последнего ожидания, иначе часы сна уйдут в журнал как
            // подвисание окна (отчёт NZ-DD8569, 12.12: 5 и 10 часов сна при 0–203 мс CPU).
            ownLate = CombineOwnLate(ownLate, tick.Elapsed);

            var late = clock.Elapsed;

            // Раздел — на момент, когда окно освободилось: подвисает чаще всего
            // само открытие раздела, и записать надо тот, что открывали.
            var section = Section;

            if (late < Threshold)
                continue;

            // Сколько процессора окно съело за время подвисания. 26.09 «Десинк»
            // простоял 8765 мс, и владелец видел замерший курсор — а по одной
            // длительности не понять, считало окно, ждало или стояла вся
            // машина. Замер того же открытия вне окна дал 50 мс.
            var cpu = ProcessCpuTime(currentProcess) - cpuBefore;

            // Сон или гибернация: секундомер перескакивает сразу на минуты/часы,
            // сам сторож опаздывает на столько же, а процесс за это время почти не
            // тратил процессора — писать миллионы миллисекунд в отчёт не нужно.
            if (IsSleepJump(ownLate, cpu))
                continue;

            var where = sectionBefore == section ? $"раздел «{section}»" : $"раздел «{sectionBefore}» → «{section}»";

            var why = late.TotalMilliseconds >= 1000
                ? ownLate.TotalMilliseconds >= 300
                    ? $"; стояла вся машина — сторож сам опоздал на {ownLate.TotalMilliseconds:0} мс"
                    : cpu.TotalMilliseconds >= late.TotalMilliseconds * 0.5
                        ? "; окно считало"
                        : "; окно ждало — не процессор"
                : string.Empty;

            Journal.Write("окно", $"поток окна был занят {late.TotalMilliseconds:0} мс, {where}; "
                + $"процессора окна за это время {cpu.TotalMilliseconds:0} мс{why}"
                + (stack is null ? string.Empty : "; " + stack));
        }
    }

    /// <summary>
    /// Обновляет максимальное опоздание самого сторожа по длительности одного шага ожидания <c>Wait(1 с)</c>.
    /// </summary>
    internal static TimeSpan CombineOwnLate(TimeSpan currentOwnLate, TimeSpan waitElapsed)
    {
        var over = waitElapsed - TimeSpan.FromSeconds(1);
        return over > currentOwnLate ? over : currentOwnLate;
    }

    /// <summary>Похоже ли ожидание на сон/гибернацию всей машины, а не подвисание окна.</summary>
    internal static bool IsSleepJump(TimeSpan ownLate, TimeSpan cpu) =>
        ownLate >= SleepJump && cpu < TimeSpan.FromSeconds(5);

    private static TimeSpan ProcessCpuTime(IntPtr process) =>
        GetProcessTimes(process, out _, out _, out long kernel, out long user)
            ? TimeSpan.FromTicks(kernel + user)
            : TimeSpan.Zero;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr process, out long created, out long exited, out long kernel, out long user);
}
