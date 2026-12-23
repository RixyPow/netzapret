using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using NetZapret.Installer.Logic;

namespace NetZapret.Installer
{
    public partial class MainWindow : Window
    {
        private LatestRelease? _release;
        private CancellationTokenSource? _refreshCts;
        private CancellationTokenSource? _workCts;
        private bool _busy;
        private bool _finished;
        private string? _installedExePath;

        public MainWindow()
        {
            InitializeComponent();
            PathBox.Text = CloudFolderGuard.DefaultInstallDirectory();
            UpdatePathNote();
            SourceInitialized += MainWindow_SourceInitialized;
            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;
        }

        private void MainWindow_SourceInitialized(object? sender, EventArgs e)
        {
            ApplyDarkTitleBar();
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await RefreshLatestReleaseAsync();
        }

        private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            CancelRefresh();
            try { _workCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void CancelRefresh()
        {
            var cts = _refreshCts;
            _refreshCts = null;
            if (cts == null)
                return;

            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private async Task RefreshLatestReleaseAsync()
        {
            CancelRefresh();
            var cts = new CancellationTokenSource();
            _refreshCts = cts;
            var ct = cts.Token;

            ReleaseSubtitle.Text = "Проверка последней версии…";
            try
            {
                var resolved = await ReleaseResolver.ResolveAsync(ct);
                if (ct.IsCancellationRequested || _busy || _finished)
                    return;

                _release = resolved;
                var sizePart = _release.ArchiveSize > 0
                    ? " · " + DownloadProgress.FormatMegabytes(_release.ArchiveSize)
                    : string.Empty;
                var shaPart = _release.Sha256 != null ? " · проверка SHA-256" : string.Empty;
                var mirrorPart = string.Equals(_release.Source, "Codeberg", StringComparison.OrdinalIgnoreCase)
                    ? " · зеркало Codeberg"
                    : string.Empty;
                ReleaseSubtitle.Text = $"Актуальный выпуск: v{_release.Version}{sizePart}{shaPart}{mirrorPart}";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Пользователь уже начал установку или закрыл окно — не затираем прогресс и итог.
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || _busy || _finished)
                    return;

                _release = null;
                ReleaseSubtitle.Text = "Не удалось узнать версию — можно повторить или выбрать .zip из Telegram (@netzapret23)";
                ShowError("Не удалось подключиться к GitHub и зеркалу Codeberg", ex.Message);
            }
            finally
            {
                if (ReferenceEquals(_refreshCts, cts))
                    _refreshCts = null;
                cts.Dispose();
            }
        }

        private void PathBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            UpdatePathNote();
        }

        private void UpdatePathNote()
        {
            if (PathNote == null || PathBox == null)
                return;

            var path = PathBox.Text.Trim();
            var cloud = CloudFolderGuard.DetectCloudFolder(path);
            if (cloud != null)
            {
                PathNote.Text = $"Папка находится в {cloud}. Облачный клиент занимает файлы и мешает автообновлению — лучше выбрать локальную папку.";
                PathNote.Foreground = (Brush)FindResource("WarnBrush");
                PathNote.Visibility = Visibility.Visible;
                return;
            }

            if (CloudFolderGuard.HasExistingInstallation(path))
            {
                PathNote.Text = "В папке уже есть NetZapret — личные настройки, подписки, маршруты и данные модов сохранятся.";
                PathNote.Foreground = (Brush)FindResource("MutedBrush");
                PathNote.Visibility = Visibility.Visible;
                return;
            }

            PathNote.Visibility = Visibility.Collapsed;
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Выберите папку для установки NetZapret",
                SelectedPath = Directory.Exists(PathBox.Text.Trim())
                    ? PathBox.Text.Trim()
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ShowNewFolderButton = true,
            };

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
                && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
            {
                var chosen = dialog.SelectedPath.Trim();
                // Если пользователь выбрал существующую общую папку вроде C:\Programs, добавим подпапку NetZapret.
                if (!chosen.EndsWith("NetZapret", StringComparison.OrdinalIgnoreCase)
                    && !CloudFolderGuard.HasExistingInstallation(chosen)
                    && Directory.Exists(chosen)
                    && Directory.GetFileSystemEntries(chosen).Length > 0)
                {
                    chosen = Path.Combine(chosen, "NetZapret");
                }

                PathBox.Text = chosen;
            }
        }

        private void GitHubButton_Click(object sender, RoutedEventArgs e)
        {
            var url = _release?.HtmlUrl ?? $"https://github.com/{ReleaseResolver.Repository}/releases/latest";
            OpenUrl(url);
        }

        private void TelegramButton_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl("https://t.me/netzapret23");
        }

        private static void OpenUrl(string url)
        {
            if (!ReleaseResolver.IsHttpsUrl(url))
                return;

            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
            }
        }

        private async void LocalZipButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
                return;

            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Выберите архив выпуска NetZapret",
                Filter = "Архив NetZapret (*.zip)|*.zip|Все файлы (*.*)|*.*",
                CheckFileExists = true,
            };

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
                await RunInstallAsync(localZipPath: dialog.FileName);
        }

        private async void ActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                ActionButton.IsEnabled = false;
                ActionButton.Content = "Отмена…";
                try { _workCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                return;
            }

            if (_finished)
            {
                if (!string.IsNullOrEmpty(_installedExePath) && File.Exists(_installedExePath))
                    TryLaunchInstalled(_installedExePath!);
                Close();
                return;
            }

            await RunInstallAsync(localZipPath: null);
        }

        private async Task RunInstallAsync(string? localZipPath)
        {
            var targetDir = PathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                ShowError("Не указана папка установки", "Укажите локальную папку, например %LOCALAPPDATA%\\NetZapret.");
                return;
            }

            // Проверяем синтаксис пути ДО скачивания ~124 МБ архива.
            try
            {
                _ = Path.GetFullPath(targetDir);
            }
            catch (Exception ex)
            {
                ShowError("Некорректный путь папки установки", ex.Message);
                return;
            }

            // Отменяем фоновую проверку релиза на старте окна, чтобы её запоздавший таймаут
            // не затёр карточку прогресса или экран успешной установки (особенно при выборе .zip).
            CancelRefresh();
            SetBusy(true);
            _finished = false;
            _workCts = new CancellationTokenSource();
            var ct = _workCts.Token;

            string? tempZip = null;
            try
            {
                string zipToExtract;

                if (localZipPath != null)
                {
                    zipToExtract = localZipPath;
                    ShowProgress("Подготовка локального архива…", string.Empty, 0, Path.GetFileName(localZipPath));
                }
                else
                {
                    if (_release == null)
                    {
                        ShowProgress("Поиск последней версии…", string.Empty, 0, "Подключение к GitHub (резерв — Codeberg)");
                        Progress.IsIndeterminate = true;
                        _release = await ReleaseResolver.ResolveAsync(ct);
                        Progress.IsIndeterminate = false;

                        var sizePart = _release.ArchiveSize > 0
                            ? " · " + DownloadProgress.FormatMegabytes(_release.ArchiveSize)
                            : string.Empty;
                        var mirrorPart = string.Equals(_release.Source, "Codeberg", StringComparison.OrdinalIgnoreCase)
                            ? " · зеркало Codeberg"
                            : string.Empty;
                        ReleaseSubtitle.Text = $"Актуальный выпуск: v{_release.Version}{sizePart}{mirrorPart}";
                    }

                    tempZip = Path.Combine(
                        Path.GetTempPath(),
                        $"NetZapret-Setup-{Guid.NewGuid():N}.zip");

                    var sourceNote = string.Equals(_release.Source, "Codeberg", StringComparison.OrdinalIgnoreCase)
                        ? " с зеркала Codeberg"
                        : string.Empty;
                    var startDetail = ChunkedDownloader.ShouldUseSingleStream(_release.ArchiveUrl)
                        ? "Загрузка в один поток"
                        : "Запуск многопоточной загрузки (4 потока)";
                    ShowProgress($"Скачивание NetZapret v{_release.Version}{sourceNote}…", string.Empty, 0, startDetail);

                    bool downloadActive = true;
                    var dlProgress = new Progress<DownloadProgress>(p =>
                    {
                        if (!downloadActive || ct.IsCancellationRequested)
                            return;

                        if (p.Phase == DownloadPhase.Verifying)
                        {
                            Progress.IsIndeterminate = true;
                            StatusTitle.Text = "Проверка целостности SHA-256…";
                            StatusRight.Text = string.Empty;
                            StatusDetail.Text = "Сверка скачанного архива с контрольной суммой выпуска";
                            return;
                        }

                        Progress.IsIndeterminate = p.TotalBytes <= 0;
                        Progress.Value = p.Fraction * 100.0;
                        StatusTitle.Text = $"Скачивание NetZapret v{_release.Version}{sourceNote}…";

                        var speed = DownloadProgress.FormatSpeed(p.BytesPerSecond);
                        StatusRight.Text = p.TotalBytes > 0
                            ? $"{Math.Round(p.Fraction * 100):0} %"
                            : string.Empty;

                        var vol = p.TotalBytes > 0
                            ? $"{DownloadProgress.FormatMegabytes(p.DownloadedBytes)} из {DownloadProgress.FormatMegabytes(p.TotalBytes)}"
                            : DownloadProgress.FormatMegabytes(p.DownloadedBytes);
                        StatusDetail.Text = string.IsNullOrEmpty(speed) ? vol : $"{vol} · {speed}";
                    });

                    var urlsToTry = new System.Collections.Generic.List<string> { _release.ArchiveUrl };
                    if (_release.FallbackArchiveUrls != null)
                    {
                        foreach (var fb in _release.FallbackArchiveUrls)
                        {
                            if (ReleaseResolver.IsHttpsUrl(fb)
                                && !urlsToTry.Exists(u => string.Equals(u, fb, StringComparison.OrdinalIgnoreCase)))
                            {
                                urlsToTry.Add(fb);
                            }
                        }
                    }

                    Exception? lastDownloadError = null;
                    bool downloaded = false;
                    try
                    {
                        for (int i = 0; i < urlsToTry.Count; i++)
                        {
                            var candidateUrl = urlsToTry[i];
                            if (i > 0)
                            {
                                sourceNote = candidateUrl.IndexOf(ReleaseResolver.MirrorHost, StringComparison.OrdinalIgnoreCase) >= 0
                                    ? " с зеркала Codeberg"
                                    : " с запасного адреса";
                                ShowProgress(
                                    $"Скачивание NetZapret v{_release.Version}{sourceNote}…",
                                    string.Empty,
                                    0,
                                    "Основной адрес не ответил — переход на зеркало");
                            }

                            try
                            {
                                await ChunkedDownloader.DownloadAndVerifyAsync(
                                    candidateUrl,
                                    tempZip,
                                    _release.ArchiveSize,
                                    _release.Sha256,
                                    dlProgress,
                                    ct);
                                downloaded = true;
                                break;
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex) when (i < urlsToTry.Count - 1)
                            {
                                lastDownloadError = ex;
                            }
                        }
                    }
                    finally
                    {
                        downloadActive = false;
                    }

                    if (!downloaded && lastDownloadError != null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastDownloadError).Throw();

                    zipToExtract = tempZip;
                }

                Progress.IsIndeterminate = false;
                ShowProgress("Распаковка файлов…", "0 %", 0, targetDir);

                bool extractActive = true;
                var extProgress = new Progress<ExtractProgress>(p =>
                {
                    if (!extractActive || ct.IsCancellationRequested)
                        return;

                    double pct = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
                    Progress.Value = pct;
                    StatusRight.Text = $"{Math.Round(pct):0} %";
                    StatusDetail.Text = $"{p.Done} / {p.Total}: {p.CurrentFile}";
                });

                ExtractResult result;
                try
                {
                    result = await ArchiveExtractor.ExtractAsync(zipToExtract, targetDir, extProgress, ct);
                }
                finally
                {
                    extractActive = false;
                }
                _installedExePath = result.ExecutablePath;

                string? shortcutWarn = null;
                try
                {
                    if (DesktopShortcutCheck.IsChecked == true)
                        ShortcutCreator.CreateDesktopShortcut(result.ExecutablePath);
                    if (StartMenuShortcutCheck.IsChecked == true)
                        ShortcutCreator.CreateStartMenuShortcut(result.ExecutablePath);
                }
                catch (Exception ex)
                {
                    // Программа уже полностью распакована: сбой создания ярлыка (например, защита папок Defender)
                    // не должен превращать завершённую установку в ошибку.
                    shortcutWarn = $" (ярлык не создан: {ex.Message})";
                }

                _finished = true;
                Progress.IsIndeterminate = false;
                Progress.Value = 100;
                StatusCard.BorderBrush = (Brush)FindResource("AccentBrush");
                StatusTitle.Text = "NetZapret установлен";
                StatusTitle.Foreground = (Brush)FindResource("AccentBrush");
                StatusRight.Text = "100 %";
                StatusDetail.Text = (result.PreservedFiles > 0
                    ? $"Обновлено файлов: {result.ExtractedFiles}, сохранено личных: {result.PreservedFiles}. Папка: {targetDir}"
                    : $"Распаковано файлов: {result.ExtractedFiles}. Папка: {targetDir}") + (shortcutWarn ?? string.Empty);

                if (LaunchAfterCheck.IsChecked == true)
                {
                    if (TryLaunchInstalled(result.ExecutablePath))
                    {
                        Close();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                ShowInfo("Установка отменена", "Временные файлы удалены. Можно запустить установку снова в любой момент.");
            }
            catch (Exception ex)
            {
                ShowError("Не удалось завершить установку", ex.Message);
            }
            finally
            {
                if (tempZip != null)
                {
                    try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                }

                _workCts?.Dispose();
                _workCts = null;
                SetBusy(false);
            }
        }

        private bool TryLaunchInstalled(string exePath)
        {
            try
            {
                Process.Start(new ProcessStartInfo(exePath)
                {
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                    UseShellExecute = true,
                });
                return true;
            }
            catch (Exception ex)
            {
                ShowError("Установка завершена, но запуск не удался", ex.Message);
                return false;
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            PathBox.IsEnabled = !busy;
            BrowseButton.IsEnabled = !busy;
            DesktopShortcutCheck.IsEnabled = !busy;
            StartMenuShortcutCheck.IsEnabled = !busy;
            LaunchAfterCheck.IsEnabled = !busy;
            LocalZipButton.IsEnabled = !busy;
            ActionButton.IsEnabled = true;
            ActionButton.Content = busy ? "Отмена" : (_finished ? "Запустить" : "Установить");
        }

        private void ShowProgress(string title, string right, double value, string detail)
        {
            StatusCard.Visibility = Visibility.Visible;
            StatusCard.BorderBrush = (Brush)FindResource("BorderBrush");
            StatusTitle.Foreground = (Brush)FindResource("TextBrush");
            StatusTitle.Text = title;
            StatusRight.Text = right;
            Progress.Visibility = Visibility.Visible;
            Progress.Value = value;
            StatusDetail.Text = detail;
        }

        private void ShowInfo(string title, string detail)
        {
            StatusCard.Visibility = Visibility.Visible;
            StatusCard.BorderBrush = (Brush)FindResource("BorderBrush");
            StatusTitle.Foreground = (Brush)FindResource("TextBrush");
            StatusTitle.Text = title;
            StatusRight.Text = string.Empty;
            Progress.Visibility = Visibility.Collapsed;
            Progress.IsIndeterminate = false;
            StatusDetail.Text = detail;
        }

        private void ShowError(string title, string detail)
        {
            StatusCard.Visibility = Visibility.Visible;
            StatusCard.BorderBrush = (Brush)FindResource("DangerBrush");
            StatusTitle.Foreground = (Brush)FindResource("DangerBrush");
            StatusTitle.Text = title;
            StatusRight.Text = string.Empty;
            Progress.Visibility = Visibility.Collapsed;
            Progress.IsIndeterminate = false;
            StatusDetail.Text = detail;
        }

        // Тёмная рамка заголовка окна в цвет #0D1117 на Windows 10/11.
        private void ApplyDarkTitleBar()
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero)
                    return;

                int dark = 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
                DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));

                // COLORREF в порядке 0x00BBGGRR для #0D1117.
                int captionColor = 0x0017110D;
                DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));
            }
            catch
            {
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    }
}
