using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NetZapret.Core.Updates;

namespace NetZapret.Desktop;

public sealed partial class UpdatesView : UserControl
{
    private DesktopUpdate? _package;
    private CancellationTokenSource? _operation;

    internal CancellationToken Lifetime { get; set; }

    public UpdatesView()
    {
        InitializeComponent();
        VersionLabel.Text = $"Установлена версия {UpdateCheck.Current}";
    }

    private async void Check(object? sender, RoutedEventArgs args)
    {
        if (_operation is not null)
            return;

        if (RuntimeInformation.OSArchitecture != Architecture.X64 || !(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()))
        {
            Status.Text = "Для этой платформы в репозитории нет пакета.";
            return;
        }

        _package = null;
        Status.Text = "Проверка релизов GitHub…";
        await RunAsync(async token =>
        {
            _package = await DesktopUpdates.CheckAsync(OperatingSystem.IsWindows() ? DesktopPlatform.Windows : DesktopPlatform.Linux, token);
            Status.Text = _package is { } package
                ? $"Доступна версия {package.Version} · {package.Size / (1024.0 * 1024):0} МБ."
                : "Более свежий проверяемый пакет для этой системы отсутствует.";
        });
    }

    private async void Download(object? sender, RoutedEventArgs args)
    {
        if (_operation is not null || _package is not { } package || TopLevel.GetTopLevel(this) is not { } owner)
            return;

        await RunAsync(async token =>
        {
            string extension = Path.GetExtension(package.Name);
            using var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Сохранить пакет обновления",
                SuggestedFileName = package.Name,
                DefaultExtension = extension[1..],
                ShowOverwritePrompt = true,
                FileTypeChoices = [new FilePickerFileType("Пакет NetZapret") { Patterns = [$"*{extension}"] }],
            });
            if (file is null)
                return;

            var path = file.TryGetLocalPath();
            if (path is null || !Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            {
                Status.Text = $"Выберите локальный файл с расширением {extension}.";
                return;
            }

            Progress.Value = 0;
            Progress.IsVisible = true;
            Status.Text = "Загрузка и проверка SHA-256…";
            await DesktopUpdates.DownloadAsync(package, path, new Progress<int>(value => Progress.Value = value), token);

            var instruction = OperatingSystem.IsWindows()
                ? "Закройте NetZapret и запустите скачанный установщик."
                : "Установите скачанный .deb через APT или системный менеджер пакетов.";
            Status.Text = $"SHA-256 совпадает. {instruction}{Environment.NewLine}{path}";
        });
    }

    private void Cancel(object? sender, RoutedEventArgs args) => _operation?.Cancel();

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _operation = operation;
        CheckButton.IsEnabled = DownloadButton.IsEnabled = false;
        CancelButton.IsVisible = true;

        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            Status.Text = "Операция отменена.";
        }
        catch (InvalidDataException error)
        {
            Status.Text = error.Message;
        }
        catch (Exception)
        {
            Status.Text = "Не удалось получить обновление. Проверьте доступ к GitHub и права на папку загрузки.";
        }
        finally
        {
            _operation = null;
            Progress.IsVisible = CancelButton.IsVisible = false;
            CheckButton.IsEnabled = true;
            DownloadButton.IsEnabled = _package is not null;
        }
    }
}
