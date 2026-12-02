using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using NetZapret.Core.Rules;

namespace NetZapret.Desktop;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _profileTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly SemaphoreSlim _profileWrite = new(1, 1);
    private readonly string? _profilePath;
    private bool _saveEnabled;
    private bool _allowClose;
    private bool _closing;
    private bool _setupComplete;
    private bool _applying;
    private int _profileRevision;
    private int _savedRevision;
    private int _wizardStep;

    private void ShowWizardStep()
    {
        (WizardStepTitle.Text, WizardStepDetail.Text) = _wizardStep switch
        {
            0 => ("1 из 3 · Режим работы", "Выберите туннель, десинк или гибрид."),
            1 => ("2 из 3 · Источники и интерфейс", "Настройте VPN или выберите интерфейс и укажите домены для десинка."),
            _ => ("3 из 3 · Маршруты и DNS", ProfileEditor.Model.SelectedMode == ProfileCompiler.HybridMode
                ? "Добавьте хотя бы один маршрут VPN. Для доменных маршрутов включите системный DNS."
                : "Проверьте параметры. При применении профиля система запросит права администратора."),
        };
        ProfileEditor.ShowSetupStep(_wizardStep);
        WizardBack.IsEnabled = _wizardStep > 0;
        WizardNext.IsVisible = _wizardStep < 2;
        WizardApplyButton.IsVisible = _wizardStep == 2;
    }

    private void BackInWizard(object? sender, RoutedEventArgs args)
    {
        _wizardStep = Math.Max(0, _wizardStep - 1);
        ShowWizardStep();
    }

    private void NextInWizard(object? sender, RoutedEventArgs args)
    {
        _wizardStep = Math.Min(2, _wizardStep + 1);
        ShowWizardStep();
    }

    private void LeaveWizard(object? sender, RoutedEventArgs args) => Sidebar.SelectedIndex = 0;

    private async void ApplyFromWizard(object? sender, RoutedEventArgs args) => await ApplyCurrentAsync(start: true);

    private async void ApplyCurrent(object? sender, RoutedEventArgs args) => await ApplyCurrentAsync(start: false);

    private async Task ApplyCurrentAsync(bool start)
    {
        if (_applying || DataContext is not DashboardViewModel model)
            return;

        var token = _closed.Token;
        _applying = true;
        _refreshTimer.Stop();
        Sidebar.IsEnabled = HomePage.IsEnabled = WizardActions.IsEnabled = ProfileEditor.IsEnabled = false;
        if (start)
            ProfileEditor.Model.ShowProgress("Проверка и применение профиля…");
        try
        {
            await model.RefreshAsync();
            if (!model.CanUpdateProfile)
            {
                ShowApplyError(model.State.Phase == EnginePhase.SetupRequired || !model.HasProfileUpdater
                    ? "Установите Linux-пакет NetZapret с системной службой."
                    : "Остановите службу перед применением профиля.");
                return;
            }

            var staging = Directory.CreateTempSubdirectory("netzapret-setup-");
            try
            {
                var path = Path.Combine(staging.FullName, "profile.json");
                await ProfileEditor.Model.WriteManagedLinuxAsync(path, token);
                await model.UpdateProfileAsync(path);
            }
            finally
            {
                staging.Delete(recursive: true);
            }

            token.ThrowIfCancellationRequested();
            if (model.HasActionError)
            {
                ShowApplyError(model.ActionError);
                return;
            }

            if (start)
                ProfileEditor.Model.ShowProgress("");
            _setupComplete = true;
            QueueProfileSave(this, EventArgs.Empty);
            Sidebar.SelectedIndex = 0;
            if (start)
                await model.StartAsync();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or RuleConfigurationException)
        {
            ShowApplyError(error.Message);
        }
        catch (Exception)
        {
            ShowApplyError("Не удалось подготовить профиль Linux.");
        }
        finally
        {
            _applying = false;
            if (!_closed.IsCancellationRequested)
            {
                Sidebar.IsEnabled = HomePage.IsEnabled = WizardActions.IsEnabled = ProfileEditor.IsEnabled = true;
                _refreshTimer.Start();
            }
        }

        void ShowApplyError(string message)
        {
            if (_closed.IsCancellationRequested)
                return;
            if (start)
                ProfileEditor.Model.ShowError(message);
            else
                model.ReportActionError(message);
        }
    }

    internal static string LocalProfilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "NetZapret.Desktop", "profile.json");

    private async Task LoadLocalProfileAsync()
    {
        if (_profilePath is null)
            return;

        try
        {
            if (File.Exists(_profilePath))
            {
                var saved = await ProfileFiles.OpenAsync(_profilePath, _closed.Token);
                ProfileEditor.Model.Restore(saved);
                _setupComplete = saved.SetupComplete;
                UseLightTheme.IsChecked = saved.LightTheme;
                UseDarkTheme.IsChecked = !saved.LightTheme;
                RequestedThemeVariant = saved.LightTheme ? ThemeVariant.Light : ThemeVariant.Dark;
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { return; }
        catch (Exception)
        {
            (DataContext as DashboardViewModel)?.ReportActionError("Не удалось прочитать локальные настройки.");
        }

        if (_closed.IsCancellationRequested)
            return;

        _saveEnabled = true;
        if (WizardNavigation.IsVisible && !_setupComplete)
            Sidebar.SelectedItem = WizardNavigation;
    }

    private void QueueProfileSave(object? sender, EventArgs args)
    {
        if (!_saveEnabled)
            return;

        _profileRevision++;
        _profileTimer.Stop();
        _profileTimer.Start();
    }

    private async void SaveOnTimer(object? sender, EventArgs args)
    {
        _profileTimer.Stop();
        await FlushLocalProfileAsync();
    }

    private async Task FlushLocalProfileAsync()
    {
        if (_profilePath is null || _savedRevision == _profileRevision)
            return;

        await _profileWrite.WaitAsync();
        try
        {
            if (_savedRevision == _profileRevision)
                return;

            var revision = _profileRevision;
            var snapshot = ProfileEditor.Model.Snapshot() with
            {
                SetupComplete = _setupComplete,
                LightTheme = UseLightTheme.IsChecked == true,
            };

            var directory = Path.GetDirectoryName(_profilePath)!;
            if (OperatingSystem.IsLinux())
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else
                Directory.CreateDirectory(directory);

            await ProfileFiles.SaveAsync(_profilePath, snapshot, CancellationToken.None);
            _savedRevision = revision;
        }
        catch (Exception)
        {
            (DataContext as DashboardViewModel)?.ReportActionError("Не удалось сохранить локальные настройки.");
        }
        finally
        {
            _profileWrite.Release();
        }
    }

    private async void SaveBeforeClose(object? sender, WindowClosingEventArgs args)
    {
        if (MinimizeOnClose(args) || _allowClose || _savedRevision == _profileRevision)
            return;

        args.Cancel = true;
        if (_closing)
            return;

        _closing = true;
        _profileTimer.Stop();
        IsEnabled = false;
        await FlushLocalProfileAsync();
        _allowClose = true;
        Close();
    }
}
