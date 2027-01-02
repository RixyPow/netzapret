using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using NetZapret.App.Services;
using NetZapret.App.Theme;
using NetZapret.App.ViewModels;
using NetZapret.App.Views;
using NetZapret.Supervisor;
using SkiaSharp;

namespace NetZapret.App;

/// <summary>
/// Корневой класс приложения Avalonia: подключает палитру, главное окно и значок трея.
/// </summary>
public partial class App : Application
{
    private TrayIcon? _trayIcon;
    private DesktopEngineAppService? _service;
    private bool _exiting;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Базовая палитра выставляется сразу, чтобы и в headless-режиме все токены были заполнены.
        AppTheme.Apply(AppTheme.DarkId, this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var service = new DesktopEngineAppService();
            _service = service;
            string? savedTheme = null;

            try
            {
                savedTheme = service.LoadSettings().Theme;
            }
            catch (Exception)
            {
                // Нечитаемый файл настроек не должен мешать запуску окна.
            }

            AppTheme.Apply(savedTheme, this);

            SetupTrayIcon(desktop);

            var launchArgs = desktop.Args ?? Array.Empty<string>();
            bool startInTray = launchArgs.Contains(Program.TraySwitch, StringComparer.Ordinal)
                && _trayIcon is not null;
            bool shouldAutoStart = ShouldAutoStartEngines(launchArgs);

            desktop.ShutdownMode = _trayIcon is not null
                ? ShutdownMode.OnExplicitShutdown
                : ShutdownMode.OnMainWindowClose;
            desktop.ShutdownRequested += (_, _) =>
            {
                _exiting = true;
                DisposeTrayIcon();
            };

            SingleInstance.OnShowRequested(() =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_exiting)
                        ShowMainWindow(desktop);
                }));

            SingleInstance.OnQuitRequested(() =>
                Dispatcher.UIThread.Post(() =>
                {
                    _exiting = true;
                    desktop.Shutdown();
                }));

            if (!startInTray)
                desktop.MainWindow = CreateMainWindow(service);

            if (shouldAutoStart)
                _ = StartEnginesOnLaunchAsync(service);
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal static bool ShouldAutoStartEngines(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], Program.TraySwitch, StringComparison.Ordinal) ||
                string.Equals(args[i], Program.StartSwitch, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private async Task StartEnginesOnLaunchAsync(IEngineAppService service)
    {
        try
        {
            if (_exiting)
                return;

            // Если движки уже подняты (например, повторный запуск окна или системный демон на Linux),
            // повторно не перезапускаем их.
            if (service.GetStatus().IsRunning)
                return;

            var outcome = await service.StartAsync().ConfigureAwait(false);
            SupervisorJournal.Write(
                "автозапуск",
                outcome.Ok
                    ? $"окно Avalonia: {outcome.Message}"
                    : $"окно Avalonia: не удалось запустить движки — {outcome.Message}");
        }
        catch (Exception ex)
        {
            SupervisorJournal.Write("автозапуск", $"окно Avalonia: сбой запуска — {ex.GetBaseException().Message}");
        }
    }

    private MainWindow CreateMainWindow(IEngineAppService service)
    {
        var viewModel = new MainWindowViewModel(service);
        var window = new MainWindow
        {
            DataContext = viewModel,
        };

        window.Closing += (_, e) =>
        {
            // При доступном трее закрытие крестиком прячет окно в трей вместо выхода из программы.
            if (!_exiting && _trayIcon is not null)
            {
                e.Cancel = true;
                window.Hide();
            }
        };

        return window;
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // На безголовых Linux-сессиях или при отсутствии системного трея ошибка создания
        // TrayIcon не должна ронять основное окно.
        try
        {
            var openItem = new NativeMenuItem { Header = "Открыть" };
            openItem.Click += (_, _) => ShowMainWindow(desktop);

            var exitWithStopItem = new NativeMenuItem { Header = "Выход с остановкой" };
            exitWithStopItem.Click += async (_, _) =>
            {
                _exiting = true;
                try
                {
                    if (_service is not null)
                        await _service.StopAsync().ConfigureAwait(true);
                }
                catch (Exception)
                {
                }
                desktop.Shutdown();
            };

            var exitItem = new NativeMenuItem { Header = "Выход" };
            exitItem.Click += (_, _) =>
            {
                _exiting = true;
                desktop.Shutdown();
            };

            var menu = new NativeMenu();
            menu.Items.Add(openItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exitWithStopItem);
            menu.Items.Add(exitItem);

            var trayIcon = new TrayIcon
            {
                ToolTipText = "NetZapret",
                Menu = menu,
                IsVisible = true,
                Icon = TryCreateEmblemIcon(),
            };

            trayIcon.Clicked += (_, _) => ShowMainWindow(desktop);

            _trayIcon = trayIcon;
            TrayIcon.SetIcons(this, new TrayIcons { trayIcon });
        }
        catch (Exception)
        {
            // Системный трей недоступен в текущем окружении.
        }
    }

    private void ShowMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (desktop.MainWindow is not { } window)
        {
            var service = _service ?? new DesktopEngineAppService();
            window = CreateMainWindow(service);
            desktop.MainWindow = window;
        }

        if (!window.IsVisible)
            window.Show();

        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;

        window.Activate();
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon is null)
            return;

        try
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
        }
        catch (Exception)
        {
        }
        finally
        {
            _trayIcon = null;
        }
    }

    /// <summary>
    /// Рисует кроссплатформенную иконку трея 32×32 без зависимости от .ico и Windows GDI.
    /// </summary>
    private static WindowIcon? TryCreateEmblemIcon()
    {
        try
        {
            using var bitmap = new SKBitmap(32, 32, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);

            using var bgPaint = new SKPaint { IsAntialias = true, Color = new SKColor(0x0D, 0x11, 0x17) };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(1, 1, 31, 31), 6, 6), bgPaint);

            using var topPaint = new SKPaint { IsAntialias = true, Color = new SKColor(0x2E, 0xA0, 0x43) };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(4, 4, 28, 16), 3, 3), topPaint);

            using var bottomPaint = new SKPaint { IsAntialias = true, Color = new SKColor(0xE6, 0xED, 0xF3) };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(4, 19, 28, 28), 3, 3), bottomPaint);

            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = new MemoryStream(data.ToArray());
            return new WindowIcon(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
