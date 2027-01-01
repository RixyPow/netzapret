using System.Diagnostics;
using System.IO;
using System.Windows;
using NetZapret.Core;
using NetZapret.Core.Updates;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Установка обновления: закачка, остановка движков, подмена и закрытие.
/// </summary>
/// <remarks>
/// <para>
/// Одна на кнопку «Обновить» (<see cref="Views.UpdatePanel"/>) и установку
/// при запуске (<see cref="StartupUpdate"/>, 12.11): прежде жила в карточке
/// «Главной», а при запуске в трей «Главной» нет вовсе.
/// </para>
/// <para>
/// Движки останавливаются до подмены, а не после. С 0.5.0 супервизор — это та же
/// программа с ключом, и пока он работает, Windows держит её файл: подмена
/// сорвалась бы на самом главном файле. Но после закачки, а не до неё (04.10):
/// закачка идёт с обходом, а без обхода человек остаётся на секунды подмены.
/// Подменяет внешний процесс, потому что заменить нужно и себя.
/// </para>
/// </remarks>
internal static class UpdateRun
{
    /// <summary>Установка идёт — вторую не начинать и окно обновления не предлагать.</summary>
    public static bool Busy { get; private set; }

    /// <summary>Идёт стадия скачивания, которую человек может безопасно отменить.</summary>
    public static bool CanCancel { get; private set; }

    private static CancellationTokenSource? _activeCancel;

    /// <summary>Выпуск, который сейчас скачивается; <c>null</c> — установка не идёт.</summary>
    public static ReleaseInfo? ActiveRelease { get; private set; }

    /// <summary>Последний шаг словами: чтобы пересозданная карточка показала ход закачки (issue #78).</summary>
    public static string? StatusText { get; private set; }

    /// <summary>Доля скачанного (0..1), пока идёт загрузка.</summary>
    public static double? Fraction { get; private set; }

    /// <summary>Ошибка последней неудавшейся установки; сбрасывается при следующем запуске.</summary>
    public static string? LastError { get; private set; }

    /// <summary>Выпуск, на котором завершилась последняя ошибка установки — для повтора на карточке.</summary>
    public static ReleaseInfo? LastFailedRelease { get; private set; }

    /// <summary>
    /// Изменилось состояние или прогресс установки.
    /// </summary>
    /// <remarks>
    /// Разделы главного окна пересоздаются при каждом переключении вкладки
    /// (<see cref="MainWindow"/>): до этой подписки уход с «Главной» во время
    /// закачки стирал проценты и снова делал кнопку «Обновить» доступной (issue #78).
    /// </remarks>
    public static event Action? StateChanged;

    /// <summary>Отменяет идущую загрузку обновления, пока не началась остановка движков и подмена.</summary>
    public static void Cancel()
    {
        var cts = Volatile.Read(ref _activeCancel);
        if (cts is null || !CanCancel)
            return;

        CanCancel = false;
        StatusText = "Отменяю загрузку…";
        StateChanged?.Invoke();

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Выставляет состояние вручную — только для проверок окна.</summary>
    internal static void SetStateForTest(ReleaseInfo? release, string? status, double? fraction, string? error = null, bool? busy = null, bool? canCancel = null)
    {
        Busy = busy ?? (release is not null && error is null);
        CanCancel = canCancel ?? Busy;
        ActiveRelease = Busy ? release : null;
        StatusText = status;
        Fraction = fraction;
        LastError = error;
        LastFailedRelease = error is not null ? release : null;
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Ставит <paramref name="release"/>; удалось — программа закрывается.
    /// </summary>
    /// <param name="say">Ход словами: «Скачиваю…», «Останавливаю движки…».</param>
    /// <param name="fraction">Доля скачанного — для кнопки с процентами.</param>
    /// <param name="toTray">После подмены поднять программу в трей с движками.</param>
    /// <param name="stillWanted">
    /// Спрашивается после закачки, перед остановкой движков: <c>false</c> —
    /// не ставить (скачанное остаётся до следующей чистки при запуске).
    /// </param>
    /// <returns><c>false</c> — не начато или отменено по <paramref name="stillWanted"/>.</returns>
    /// <exception cref="Exception">Закачка или подготовка подмены не удались — текст для человека.</exception>
    public static async Task<bool> InstallAsync(
        ReleaseInfo release,
        IProgress<string> say,
        IProgress<double>? fraction = null,
        bool toTray = false,
        Func<bool>? stillWanted = null)
    {
        if (Busy)
            return false;

        using var cancelSource = new CancellationTokenSource();
        Volatile.Write(ref _activeCancel, cancelSource);

        Busy = true;
        CanCancel = true;
        ActiveRelease = release;
        StatusText = $"Скачиваю {release.Version}…";
        Fraction = 0;
        LastError = null;
        LastFailedRelease = null;
        StateChanged?.Invoke();

        void Report(string text)
        {
            StatusText = text;
            say.Report(text);
            StateChanged?.Invoke();
        }

        try
        {
            string via = string.Equals(release.Source, "Codeberg", StringComparison.OrdinalIgnoreCase)
                ? " с зеркала"
                : string.Empty;

            var detailed = new Progress<UpdateDownloadProgress>(p =>
            {
                if (cancelSource.IsCancellationRequested)
                    return;

                if (p.ViaTunnel)
                    via = " через туннель";

                Fraction = p.Fraction;
                var speed = UpdateDownloadProgress.FormatSpeed(p.BytesPerSecond);
                var speedSuffix = speed.Length > 0 ? $" · {speed}" : string.Empty;
                var line = $"Скачиваю {release.Version}{via}… {p.Fraction * 100:0} %{speedSuffix}";
                StatusText = line;
                say.Report(line);
                fraction?.Report(p.Fraction);
                StateChanged?.Invoke();
            });

            var note = new Progress<string>(message =>
            {
                if (cancelSource.IsCancellationRequested)
                    return;

                via = message.Contains("зеркал", StringComparison.OrdinalIgnoreCase)
                    ? " с зеркала"
                    : " через туннель";
                var share = Fraction ?? 0;
                var line = share > 0
                    ? $"Скачиваю {release.Version}{via}… {share * 100:0} %"
                    : $"Скачиваю {release.Version}{via}…";
                StatusText = line;
                say.Report(line);
                StateChanged?.Invoke();
            });

            bool rollback = UpdateRollback.IsDowngrade(UpdateCheck.Current, release.Version);

            // Подготовка архива включает чистку отстойника, SHA-256 ~120 МБ
            // и распаковку — всё это целиком в фоне, чтобы окно не замирало.
            var plan = await Task.Run(() =>
                UpdateInstaller.StageAsync(
                    release,
                    progress: null,
                    cancelSource.Token,
                    tunnel: null,
                    note,
                    carryListEdits: !rollback,
                    detailedProgress: detailed,
                    tunnelProvider: TunnelForDownload));

            // Дальше начинается остановка движков и подмена — отменять уже нельзя.
            CanCancel = false;
            Volatile.Write(ref _activeCancel, null);
            StateChanged?.Invoke();

            if (stillWanted is not null && !stillWanted())
            {
                StatusText = null;
                return false;
            }

            await ApplyStagedAsync(plan, release, rollback, via, toTray, Report);
            return true;
        }
        catch (OperationCanceledException) when (cancelSource.IsCancellationRequested)
        {
            StatusText = null;
            Journal.Write("обновление", $"загрузка {release.Version} отменена пользователем");
            _ = Task.Run(UpdateInstaller.CleanUp);
            return false;
        }
        catch (Exception ex)
        {
            LastError = ex.GetBaseException().Message;
            LastFailedRelease = release;
            throw;
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            Busy = false;
            CanCancel = false;
            ActiveRelease = null;
            Fraction = null;
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Устанавливает NetZapret из локально скачанного архива <c>.zip</c> без обращения к GitHub.
    /// </summary>
    public static async Task<bool> InstallLocalArchiveAsync(
        string archivePath,
        IProgress<string> say)
    {
        if (Busy)
            return false;

        Busy = true;
        CanCancel = false;
        ActiveRelease = null;
        StatusText = "Проверяю и распаковываю архив…";
        Fraction = null;
        LastError = null;
        LastFailedRelease = null;
        StateChanged?.Invoke();

        void Report(string text)
        {
            StatusText = text;
            say.Report(text);
            StateChanged?.Invoke();
        }

        try
        {
            Report("Проверяю и распаковываю архив…");

            var staged = await Task.Run(() =>
                UpdateInstaller.StageLocalArchiveAsync(archivePath, CancellationToken.None));

            var release = new ReleaseInfo
            {
                Version = staged.TargetVersion,
                Tag = "v" + staged.TargetVersion,
                ArchiveUrl = string.Empty,
                ArchiveSize = staged.ArchiveSize,
            };

            ActiveRelease = release;
            StateChanged?.Invoke();

            await ApplyStagedAsync(staged.Plan, release, staged.IsRollback, via: " из файла", toTray: false, Report);
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.GetBaseException().Message;
            throw;
        }
        finally
        {
            Busy = false;
            CanCancel = false;
            ActiveRelease = null;
            Fraction = null;
            StateChanged?.Invoke();
        }
    }

    private static async Task ApplyStagedAsync(
        UpdatePlan plan,
        ReleaseInfo release,
        bool rollback,
        string via,
        bool toTray,
        Action<string> report)
    {
        string? rollbackBackup = null;
        bool rollbackPrepared = false;

        if (rollback)
        {
            try
            {
                rollbackBackup = UpdateRollback.BackupSettingsFile(AppSettings.DefaultPath);
                var prepared = UpdateRollback.PrepareSettings(
                    AppSettings.Load(AppSettings.DefaultPath), UpdateCheck.Current, release.Version);
                prepared.Save(AppSettings.DefaultPath);
                rollbackPrepared = true;

                Journal.Write("обновление",
                    $"откат {UpdateCheck.Current} → {release.Version}: автообновление выключено, "
                    + (rollbackBackup is not null ? "копия настроек сохранена в netzapret.json.bak" : "файла настроек не было"));
            }
            catch (Exception ex)
            {
                Journal.Write("обновление", "не удалось подготовить настройки к откату: " + ex.GetBaseException().Message);
            }
        }

        try
        {
            var installedAt = Path.GetFullPath(".");
            bool unloadDriver = await Task.Run(() => UpdateApplier.NeedsDriverUnload(plan.StagedAt, installedAt));

            report("Останавливаю движки…");
            await EngineControl.StopAsync(rollback ? "откат программы" : "обновление программы", CancellationToken.None, unloadDriver);

            var script = await Task.Run(() => UpdateInstaller.WriteApplyScript(plan, installedAt));

            // Что дописано руками в наши списки, переносится в новые — сказать
            // об этом сейчас: после подмены окна, которое могло бы сказать, нет.
            var carried = plan.CarriedLists.Count == 0
                ? string.Empty
                : " Ваши дописки в списки перенесены: "
                    + string.Join(", ", plan.CarriedLists.Select(c => $"{c.Key} — {c.Value}")) + ".";

            report($"Подготовлено {plan.Files} файлов.{carried} Закрываюсь для подмены…");

            if (carried.Length > 0)
                Journal.Write("обновление", $"{release.Version}:{carried}");

            // Окно подмены — копией самой программы (UpdateApplier, 12.10);
            // копирование ~70 МБ делаем в фоне, чтобы окно не замирало перед выходом.
            // Не вышло (рабочая сборка, нет места) — прежний сценарий cmd.
            // Сценарий ключей не передаёт: в трей после него не вернуться,
            // программа откроется окном.
            if (!await Task.Run(() => StartApplier(release, plan, installedAt, via, toTray)))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = script,
                    // Пути — аргументами, а не текстом сценария: он в ASCII,
                    // и кириллица в пути становилась вопросами (12.10).
                    Arguments = UpdateInstaller.ApplyArguments(Environment.ProcessId, plan, installedAt),
                    UseShellExecute = true,
                })?.Dispose();
            }
        }
        catch
        {
            // Если остановка движков или запуск подменщика сорвались после
            // записи настроек отката — возвращаем прежний netzapret.json,
            // чтобы не оставлять у человека выключенное автообновление.
            if (rollbackPrepared && rollbackBackup is not null && File.Exists(rollbackBackup))
            {
                try
                {
                    File.Copy(rollbackBackup, AppSettings.DefaultPath, overwrite: true);
                    Journal.Write("обновление", "откат прервался до подмены — прежние настройки восстановлены из netzapret.json.bak");
                }
                catch (Exception)
                {
                    // Не маскируем исходную ошибку отката.
                }
            }

            throw;
        }

        App.Exiting = true;
        Application.Current.Shutdown();
    }

    /// <summary>
    /// Вход в туннель для закачки — если туннель поднят и ему есть куда вести.
    /// </summary>
    /// <remarks>
    /// Вход проверки движка (health-in) ведёт в селектор выхода первым
    /// правилом. В «Десинке» движок туннеля поднят только ради DNS, и такой
    /// вход вёл бы напрямую — поэтому смотрим, нужен ли туннель настройкам.
    /// Пароль входа — из конфига работающего движка; нет его — без туннеля.
    /// </remarks>
    internal static System.Net.IWebProxy? TunnelForDownload()
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);

            if (!settings.NeedsProxy || !settings.HasTunnelExit || !EngineControl.IsRunning)
                return null;

            return Proxy.EngineKeys.Current()?.Proxy(Proxy.EnginePorts.CurrentHealthPort());
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Запускает окно подмены — копию программы с ключом подмены.
    /// </summary>
    /// <returns><c>false</c> — копией не обойтись, нужен сценарий cmd.</returns>
    /// <remarks>
    /// Без оболочки: копия наследует права администратора этого окна — ей
    /// гасить драйвер и писать в Program Files. Пути — списком аргументов,
    /// кириллица доходит как есть.
    /// </remarks>
    private static bool StartApplier(ReleaseInfo release, UpdatePlan plan, string installedAt, string via, bool toTray)
    {
        try
        {
            var copy = UpdateInstaller.PrepareApplier(Environment.ProcessPath, installedAt);

            if (copy is null)
                return false;

            string? notes = null;

            if (!string.IsNullOrWhiteSpace(release.Notes))
            {
                notes = Path.Combine(installedAt, UpdateInstaller.StagingDirectory, "notes.md");
                File.WriteAllText(notes, release.Notes);
            }

            var size = release.ArchiveSize > 0 ? $"{release.ArchiveSize / 1048576.0:0} МБ" : "Архив";
            var downloaded = size + (via.Length > 0 ? via : " напрямую");

            var start = new ProcessStartInfo(copy)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(copy)!,
            };

            foreach (var argument in UpdateInstaller.ApplierArguments(
                Environment.ProcessId, plan, installedAt, UpdateCheck.Current, release.Version, downloaded, notes, toTray))
            {
                start.ArgumentList.Add(argument);
            }

            using var started = Process.Start(start);
            return started is not null;
        }
        catch (Exception ex)
        {
            Journal.Write("обновление", "окно подмены не запустилось, иду сценарием: " + ex.GetBaseException().Message);
            return false;
        }
    }
}
