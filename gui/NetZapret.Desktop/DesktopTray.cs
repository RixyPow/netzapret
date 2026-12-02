using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;

namespace NetZapret.Desktop;

internal static class DesktopTray
{
    internal static void Attach(Application app, MainWindow window, IClassicDesktopStyleApplicationLifetime lifetime)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;

        window.EnableTrayBehavior();
        var menu = new NativeMenu();
        var show = new NativeMenuItem("Открыть NetZapret");
        var exit = new NativeMenuItem("Выйти и остановить движки");
        show.Click += (_, _) => window.RestoreFromTray();
        exit.Click += async (_, _) => await window.StopAndExitAsync();
        menu.Items.Add(show);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        using var asset = AssetLoader.Open(new Uri("avares://NetZapret.Desktop/Assets/app.ico"));
        var tray = new TrayIcon { Icon = new WindowIcon(asset), Menu = menu, ToolTipText = "NetZapret" };
        tray.Clicked += (_, _) => window.RestoreFromTray();
        TrayIcon.SetIcons(app, new TrayIcons { tray });
        lifetime.Exit += (_, _) => tray.Dispose();

        if (OperatingSystem.IsWindows())
            window.SetTrayAvailable(true);
        else
            window.Opened += async (_, _) => window.SetTrayAvailable(await LinuxHasHostAsync());
    }

    private static async Task<bool> LinuxHasHostAsync()
    {
        try
        {
            var info = new ProcessStartInfo("/usr/bin/busctl")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { "--user", "--timeout=2", "get-property", "org.kde.StatusNotifierWatcher",
                "/StatusNotifierWatcher", "org.kde.StatusNotifierWatcher", "IsStatusNotifierHostRegistered" })
                info.ArgumentList.Add(argument);

            using var process = Process.Start(info);
            return process is not null && (await process.StandardOutput.ReadToEndAsync()).Trim() == "b true";
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
