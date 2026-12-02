using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using NetZapret.Core;

namespace NetZapret.Desktop;

public sealed partial class TelegramProxyView : UserControl
{
    private LocalTelegramProxy? _proxy;
    private CancellationToken _lifetime;
    private bool _starting;
    private string? _link;

    public TelegramProxyView() => InitializeComponent();

    internal void Configure(string? windowsInstallation, CancellationToken lifetime)
    {
        var root = windowsInstallation ?? AppContext.BaseDirectory;
        var executable = OperatingSystem.IsWindows() ? TgWsProxy.Executable(root)
            : Path.Combine(root, "engines", "tg-ws-proxy", "tg-ws-proxy");
        _proxy = new LocalTelegramProxy(executable);
        _lifetime = lifetime;
    }

    private async void Start(object? sender, RoutedEventArgs args)
    {
        if (_proxy is null || _starting || _proxy.IsRunning || Port.Value is not { } value)
            return;

        int port = decimal.ToInt32(value);
        _starting = true;
        SetControls();
        Status.Text = "Запуск прокси…";
        try
        {
            var secret = await ReadSecretAsync(_lifetime);
            await _proxy.StartAsync(port, secret, _lifetime);
            _link = TgWsProxy.Link(port, secret);
            Status.Text = $"Прокси работает на 127.0.0.1:{port}.";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (FileNotFoundException error) { Status.Text = error.Message; }
        catch (TimeoutException) { Status.Text = "Движок не подтвердил запуск прокси за 20 секунд."; }
        catch (UnauthorizedAccessException) { Status.Text = "Недостаточно прав для запуска прокси или сохранения секрета."; }
        catch (Win32Exception) { Status.Text = "Не удалось запустить или остановить движок TG Proxy."; }
        catch (InvalidDataException error) { Status.Text = error.Message; }
        catch (IOException) { Status.Text = "Не удалось запустить прокси. Проверьте порт и доступ к настройкам."; }
        finally
        {
            _starting = false;
            SetControls();
        }
    }

    internal void RefreshStatus()
    {
        if (_link is null || _proxy is { IsRunning: true })
            return;

        _link = null;
        Status.Text = "Движок прокси завершил работу.";
        SetControls();
    }

    internal void Close() => _proxy?.Dispose();

    private void Stop(object? sender, RoutedEventArgs args)
    {
        try
        {
            Close();
            _link = null;
            Status.Text = "Прокси остановлен.";
            SetControls();
        }
        catch (Win32Exception) { Status.Text = "Не удалось остановить движок TG Proxy."; }
    }

    private async void Copy(object? sender, RoutedEventArgs args)
    {
        if (_link is null || _proxy is not { IsRunning: true } || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        try
        {
            await clipboard.SetTextAsync(_link);
            Status.Text = "Ссылка скопирована. Откройте её в Telegram, чтобы добавить прокси.";
        }
        catch (Exception) when (!_lifetime.IsCancellationRequested)
        {
            Status.Text = "Не удалось скопировать ссылку.";
        }
        catch (Exception) when (_lifetime.IsCancellationRequested) { }
    }

    private void SetControls()
    {
        bool running = _proxy is { IsRunning: true };
        StartButton.IsEnabled = Port.IsEnabled = !_starting && !running;
        StopButton.IsEnabled = !_starting && running;
        CopyButton.IsEnabled = StopButton.IsEnabled && _link is not null;
    }

    private static async Task<string> ReadSecretAsync(CancellationToken token)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetZapret.Desktop");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "telegram-proxy.secret");
        if (!File.Exists(path))
        {
            try { await ProfileFiles.WriteTextAsync(path, TgWsProxy.NewSecret(), token, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
        }

        var saved = await ProfileFiles.ReadTextAsync(path, token);
        return TgWsProxy.IsSecret(saved) ? saved : throw new InvalidDataException("Повреждён секрет прокси.");
    }
}
