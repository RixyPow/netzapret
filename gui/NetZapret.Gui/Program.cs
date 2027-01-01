using System.IO;
using System.Runtime.CompilerServices;
using NetZapret.Core;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Точка входа приложения: безоконные роли (<c>--supervisor</c>, <c>--stop</c>, <c>--quit</c>)
/// выполняются напрямую до загрузки WPF, WinForms и разбора <c>App.xaml</c> / <c>Controls.xaml</c>.
/// </summary>
/// <remarks>
/// Супервизор живёт в фоне всё время работы движков, и загрузка <c>PresentationFramework</c>,
/// <c>PresentationCore</c>, <c>wpfgfx</c> и словаря стилей держала в нём лишние ~30–50 МБ ОЗУ.
/// С этой точкой входа JIT вообще не заходит в <see cref="RunWpf"/> для фоновых ролей.
/// </remarks>
internal static class Program
{
    internal enum HeadlessKind
    {
        None,
        Supervisor,
        Stop,
        Quit,
    }

    private const string ApplyUpdateSwitch = "--apply-update";

    [STAThread]
    public static int Main(string[] args)
    {
        var headless = ClassifyHeadless(args);
        if (headless != HeadlessKind.None)
            return RunHeadless(headless, args);

        return RunWpf();
    }

    internal static HeadlessKind ClassifyHeadless(IReadOnlyList<string> args)
    {
        // Окно подмены файлов (--apply-update) всегда требует WPF, как и в App.OnStartup.
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], ApplyUpdateSwitch, StringComparison.Ordinal))
                return HeadlessKind.None;
        }

        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, SupervisorHost.Switch, StringComparison.Ordinal))
                return HeadlessKind.Supervisor;
            if (string.Equals(arg, SupervisorHost.StopSwitch, StringComparison.Ordinal))
                return HeadlessKind.Stop;
            if (string.Equals(arg, SingleInstance.QuitSwitch, StringComparison.Ordinal))
                return HeadlessKind.Quit;
        }

        return HeadlessKind.None;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWpf()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static int RunHeadless(HeadlessKind kind, string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogHeadlessException(e.ExceptionObject as Exception);

        InstallRoot.MoveTo();
        SupervisorJournal.Attach();

        try
        {
            switch (kind)
            {
                case HeadlessKind.Supervisor:
                    // Подключаем только загрузчик служб модов супервизора без оконных WPF-хуков.
                    Mods.GuiEngineModBridge.InstallHeadless();
                    // Окно просит остановиться событием (SupervisorStop), чтобы службы гасились штатно.
                    return SupervisorHost.RunAsync(args, SupervisorStop.Listen()).GetAwaiter().GetResult();

                case HeadlessKind.Stop:
                    SupervisorJournal.Write("движки", "остановка — ключ --stop");
                    SupervisorHost.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
                    return 0;

                case HeadlessKind.Quit:
                    SupervisorJournal.Write("движки", "остановка и выход окна — ключ --quit (build.cmd)");
                    SupervisorHost.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
                    return SingleInstance.RequestQuit(TimeSpan.FromSeconds(10)) ? 0 : 1;

                default:
                    return 1;
            }
        }
        catch (Exception ex)
        {
            LogHeadlessException(ex);
            return 1;
        }
    }

    private static void LogHeadlessException(Exception? error)
    {
        if (error is null)
            return;

        try
        {
            var secrets = SupportReport.CollectKnownSecrets();
            var log = AppPaths.LogPath("gui.log");
            if (Path.GetDirectoryName(log) is { Length: > 0 } dir)
                Directory.CreateDirectory(dir);
            File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {SupportReport.Redact(error.ToString(), secrets)}\n\n");
        }
        catch (Exception)
        {
            // Ошибка записи журнала не должна ломать выход безоконного процесса.
        }
    }
}
