using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;

namespace NetZapret.Gui;

/// <summary>
/// Наблюдение ради автопополнения — пока программа запущена (владелец 19.10).
/// </summary>
/// <remarks>
/// <para>
/// Прежде окно начинало наблюдение при каждом запуске, если у какой-то программы
/// в «Маршрутах» включено автопополнение, и оно шло весь день: у владельца
/// ради REPO.exe — 11,7 тыс. соединений за утро без единого запуска игры, и он
/// спросил, кто его включает. Теперь раз в три секунды смотрим, запущена ли
/// программа (<see cref="ProgramPresence"/>): запустилась — наблюдение
/// начинается, закрылась — останавливается, если его начали мы.
/// </para>
/// <para>
/// Три секунды — первые соединения игры при запуске важнее всего, их и
/// пополняют; перебор процессов стоит миллисекунды и идёт в фоне.
/// </para>
/// </remarks>
internal static class AutoFillWatch
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(3);

    private static readonly ProgramPresence Presence = new();

    private static bool _started;

    public static void Start(Dispatcher ui)
    {
        if (_started)
            return;

        _started = true;
        _ = Task.Run(() => RunAsync(ui));
    }

    private static async Task RunAsync(Dispatcher ui)
    {
        DateTime settingsStamp = DateTime.MinValue;
        DateTime rulesStamp = DateTime.MinValue;
        List<string> wanted = [];

        while (true)
        {
            try
            {
                var nextSettings = Stamp(AppSettings.DefaultPath);
                var nextRules = Stamp(UserRulesFile.DefaultPath);

                if (nextSettings != settingsStamp || nextRules != rulesStamp)
                {
                    var settings = AppSettings.Load(AppSettings.DefaultPath);

                    // И игры каталога, чьи серверы дописываются сейчас (21.10, ARC Raiders).
                    // Программы, выведенные из VPN целиком («Настройки туннеля» → «Программы мимо VPN»),
                    // при работающем туннеле не требуют автопополнения ETW: их трафик идёт мимо VPN
                    // без списков адресов, и держать ради них сессию ETW ядра незачем.
                    bool bypassActive = settings.Engines.Tunnel && !settings.Engines.IgnoreExclusions;

                    wanted = settings.ProgramRoutes
                        .Where(p => p.AutoFill && !(bypassActive && TunnelBypassPrograms.Contains(settings.TunnelBypassPrograms, p.Program)))
                        .Select(p => p.Program)
                        .Concat(LearnedGames(settings).Select(g => g.Program))
                        .ToList();

                    settingsStamp = nextSettings;
                    rulesStamp = nextRules;
                }

                // Некого ждать и никого не ведём — снимок всех процессов Windows не нужен.
                if (wanted.Count > 0 || Presence.Seen is not null)
                {
                    var running = wanted.Count > 0 ? Running() : [];
                    var change = Presence.Update(running, wanted, DateTimeOffset.Now);

                    if (change == PresenceChange.Appeared && Presence.Seen is { } program)
                        await ui.InvokeAsync(() => Views.WatchView.StartForProgramAsync(program)).Task.Unwrap().ConfigureAwait(false);
                    else if (change == PresenceChange.Gone)
                        await ui.InvokeAsync(Views.WatchView.StopForProgram).Task.ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Не прочитались настройки или процессы — посмотрим через три секунды.
            }

            await Task.Delay(Every).ConfigureAwait(false);
        }
    }

    private static DateTime Stamp(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    /// <summary>
    /// Игры каталога, чьи серверы дописываются сейчас (<see cref="GameServerLearn.Active"/>).
    /// </summary>
    /// <remarks>
    /// <see cref="RulesShare.Read"/>: испорченный файл правил фоновому трогать нельзя.
    /// Правила читаются, только если выключатель хоть одной игры включён.
    /// </remarks>
    internal static IReadOnlyList<LearnedGame> LearnedGames(AppSettings settings) =>
        settings.Mode == OperatingMode.Selective
        && settings.TunnelCarriesRoutes
        && GameServerLearn.All.Any(g => g.On(settings))
        && File.Exists(UserRulesFile.DefaultPath)
            ? GameServerLearn.Active(settings, RulesShare.Read(UserRulesFile.DefaultPath))
            : [];

    private const uint Th32csSnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Снимок имён процессов через <c>CreateToolhelp32Snapshot</c> вместо <see cref="Process.GetProcesses"/>:
    /// не выделяет сотни обёрток Process и массивы потоков каждые 3 секунды.
    /// </summary>
    internal static List<string> Running()
    {
        var names = new List<string>(128);
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);

        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                    names.Add(process.ProcessName);
            }

            return names;
        }

        try
        {
            var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };

            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    if (!string.IsNullOrEmpty(entry.szExeFile))
                        names.Add(Path.GetFileNameWithoutExtension(entry.szExeFile));
                }
                while (Process32NextW(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return names;
    }
}
