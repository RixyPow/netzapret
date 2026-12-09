using System.Diagnostics;
using System.IO;
using System.Windows;

namespace NetZapret.Gui;

/// <summary>
/// Безопасное фоновое открытие ссылок, файлов, папок и утилит через оболочку Windows
/// (<c>UseShellExecute = true</c>) без блокировки UI-потока.
/// </summary>
/// <remarks>
/// НЕ использовать для запусков обновления (<c>UpdateRun</c>, <c>UpdateApplyWindow</c>),
/// где исключение обязано синхронно запускать откат или сообщение об ошибке до закрытия окна.
/// </remarks>
internal static class ShellOpen
{
    /// <summary>Открывает ссылку, файл, папку или системную консоль в фоне; ошибки игнорируются.</summary>
    public static void Open(string target) => _ = Task.Run(() =>
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true })?.Dispose();
        }
        catch (Exception)
        {
        }
    });

    /// <summary>Открывает ссылку или файл в фоне; при ошибке зовёт <paramref name="onError"/> на потоке окна (если оно ещё загружено).</summary>
    public static void Open(string target, FrameworkElement owner, Action<Exception> onError) => _ = Task.Run(() =>
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            ReportError(owner, ex, onError);
        }
    });

    /// <summary>Создаёт при необходимости папку и открывает её в проводнике в фоне.</summary>
    public static void OpenFolder(string directory, FrameworkElement owner, Action<Exception> onError) => _ = Task.Run(() =>
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            ReportError(owner, ex, onError);
        }
    });

    /// <summary>Открывает текстовый файл в Блокноте в фоне.</summary>
    public static void OpenInNotepad(string path, FrameworkElement? owner = null, Action<Exception>? onError = null) => _ = Task.Run(() =>
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            if (owner is not null && onError is not null)
                ReportError(owner, ex, onError);
        }
    });

    /// <summary>Показывает файл в проводнике (<c>explorer.exe /select,...</c>) в фоне.</summary>
    public static void RevealInExplorer(string path, FrameworkElement? owner = null, Action<Exception>? onError = null) => _ = Task.Run(() =>
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            if (owner is not null && onError is not null)
                ReportError(owner, ex, onError);
        }
    });

    private static void ReportError(FrameworkElement owner, Exception ex, Action<Exception> onError) =>
        owner.Dispatcher.BeginInvoke(() =>
        {
            if (owner.IsLoaded)
                onError(ex);
        });
}
