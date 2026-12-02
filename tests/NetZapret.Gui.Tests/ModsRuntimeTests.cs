using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Gui.Mods;
using NetZapret.Gui.Views;
using NetZapret.ModApi;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Сквозная проверка системы модов: загрузка настоящей сборки SampleMod.dll
/// в изолированный ModLoadContext, размещение вкладки между существующими разделами,
/// SVG-иконки, кнопки в меню, «Главная», трей, Ctrl+K, «Диагностика», хуки движков,
/// супервизор и контентные моды.
/// </summary>
public sealed class ModsRuntimeTests
{
    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
                return dir.FullName;
        }

        throw new InvalidOperationException("Не найден корень репозитория NetZapret.");
    }

    private static string FindSampleModOutput()
    {
        var root = FindRepoRoot();
        var binDir = Path.Combine(root, "examples", "sample-mod", "bin");

        // Выбираем конфигурацию, совпадающую с тестом (Release или Debug).
        var preferred = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";

        foreach (var config in new[] { preferred, "Release", "Debug" })
        {
            var candidate = Path.Combine(binDir, config, "net8.0-windows");

            if (File.Exists(Path.Combine(candidate, "SampleMod.dll"))
                && File.Exists(Path.Combine(candidate, "mod.json")))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException($"Не найдена собранная SampleMod.dll в {binDir}.");
    }

    private static string CreateSampleArchive(string tempDir)
    {
        var sampleOut = FindSampleModOutput();
        var archivePath = Path.Combine(tempDir, "sample-mod.nzmod");

        using var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        zip.CreateEntryFromFile(Path.Combine(sampleOut, "mod.json"), "mod.json");
        zip.CreateEntryFromFile(Path.Combine(sampleOut, "SampleMod.dll"), "SampleMod.dll");
        return archivePath;
    }

    [Fact]
    public void SampleModLoadsRegistersAllExtensionsAndPlacesTabBetweenBuiltInSections()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var archivePath = CreateSampleArchive(temp);
            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");
            var logs = new List<string>();
            bool dark = true;

            Sta.Run(() =>
            {
                var runtime = new ModRuntime(
                    modsDirectory: modsDir,
                    statePath: statePath,
                    crashLockPath: lockPath,
                    stagingRoot: staging,
                    log: logs.Add,
                    openSection: _ => { },
                    isDarkTheme: () => dark,
                    stagedServicesPath: stagedServices);

                runtime.Startup(noMods: false);

                // 0. Пустой ModsView открывается сразу на вкладке «Установленные».
                var emptyView = new ModsView(runtime);
                Assert.True(emptyView.InstalledTab.IsChecked);
                Assert.Equal(Visibility.Visible, emptyView.InstalledPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, emptyView.CatalogPanel.Visibility);

                // 1. Установка стороннего архива — ставится выключенным.
                var installed = runtime.InstallFromFile(archivePath);
                Assert.True(installed.Ok, installed.Message);
                Assert.Single(runtime.Entries);
                Assert.False(runtime.Entries[0].Enabled);

                // 2. Без явного согласия сторонний мод с .dll не включается.
                var needConfirm = runtime.Enable("sample-mod", confirmedByUser: false);
                Assert.False(needConfirm.Ok);
                Assert.True(needConfirm.NeedsConfirmation);

                // 3. После подтверждения грузится сразу и регистрирует все точки расширения.
                var enabled = runtime.Enable("sample-mod", confirmedByUser: true);
                Assert.True(enabled.Ok, enabled.Message);

                var entry = Assert.Single(runtime.Entries);
                Assert.True(entry.Active);
                Assert.True(entry.HasSettingsView);

                var tab = Assert.Single(runtime.ActiveTabs);
                Assert.Equal("mod:sample-mod:overview", tab.SectionKey);
                Assert.Equal("Пример мода", tab.Title);
                Assert.Equal(ModIconKind.Geometry, tab.Icon.Kind);
                Assert.NotNull(tab.Icon.Geometry);
                Assert.NotNull(tab.Placement);
                Assert.Equal("routes", tab.Placement!.AnchorSection);
                Assert.Equal(ModTabPosition.After, tab.Placement.Position);

                var railBtn = Assert.Single(runtime.ActiveRailButtons);
                Assert.Equal("quick-ping", railBtn.Button.Id);
                Assert.Equal("mods", railBtn.Button.Placement?.AnchorSection);

                var homeAction = Assert.Single(runtime.ActiveHomeActions);
                Assert.Equal("open-sample", homeAction.Action.Id);

                var trayItem = Assert.Single(runtime.ActiveTrayItems);
                Assert.Equal("tray-open", trayItem.Item.Id);

                var searchTask = Assert.Single(runtime.ActiveSearchTasks);
                Assert.Equal("reset-counter", searchTask.Task.Id);

                // Проверка в «Диагностике».
                var doctorSections = runtime.RunDoctorChecks();
                var doctorSec = Assert.Single(doctorSections);
                Assert.Equal("Пример мода", doctorSec.Title);
                Assert.Equal(2, doctorSec.Lines.Count);
                Assert.All(doctorSec.Lines, l => Assert.Equal(DoctorLevel.Ok, l.Level));

                // Хук sing-box отрабатывает и оставляет валидный JSON.
                var hookedJson = runtime.ApplySingBoxHooks("""{"outbounds":[{"type":"direct","tag":"direct"}]}""", OperatingMode.Selective, dnsOnly: false);
                Assert.Contains("direct", hookedJson);
                Assert.Contains(logs, l => l.Contains("sing-box хук", StringComparison.OrdinalIgnoreCase));

                // 4. Содержимое вкладки и окна настроек создаётся без исключений.
                var page = runtime.CreateTabView(tab);
                Assert.NotNull(page);

                var settingsContent = runtime.CreateSettingsView("sample-mod", out var settingsError);
                Assert.Null(settingsError);
                Assert.NotNull(settingsContent);

                // 5. Подключаем runtime в MainWindow, TrayMenu и StatusView и проверяем раскладку.
                var previous = ModRuntime.ReplaceCurrent(runtime);
                try
                {
                    var main = new MainWindow();
                    var railChildren = main.Rail.Children.Cast<UIElement>().ToList();

                    int routesIdx = railChildren.FindIndex(e => e is RadioButton rb && Equals(rb.Tag, "routes"));
                    int modTabIdx = railChildren.FindIndex(e => e is RadioButton rb && Equals(rb.Tag, "mod:sample-mod:overview"));
                    int tgIdx = railChildren.FindIndex(e => e is RadioButton rb && Equals(rb.Tag, "tgproxy"));

                    Assert.True(routesIdx >= 0, "В меню должен быть раздел routes");
                    Assert.Equal(routesIdx + 1, modTabIdx);
                    Assert.Equal(modTabIdx + 1, tgIdx);

                    var modRadio = (RadioButton)railChildren[modTabIdx];
                    Assert.NotNull(MenuIcon.GetShape(modRadio));

                    int modsIdx = railChildren.FindIndex(e => e is RadioButton rb && Equals(rb.Tag, "mods"));
                    int railBtnIdx = railChildren.FindIndex(e => e is Button b && Equals(b.Content, "Счётчик +1"));
                    Assert.True(modsIdx >= 0);
                    Assert.Equal(modsIdx + 1, railBtnIdx);

                    var tray = new TrayMenu(() => { }, _ => { }, () => { }, _ => { });
                    tray.RenderModItems();
                    Assert.Equal(Visibility.Visible, tray.ModSection.Visibility);
                    Assert.Single(tray.ModItems.Children);

                    var statusView = new StatusView(advanced: false);
                    statusView.ShowModHomeActions();
                    Assert.Equal(Visibility.Visible, statusView.ModHomeActions.Visibility);
                    Assert.Single(statusView.ModHomeActions.Children);

                    // Поиск Ctrl+K находит задачу и вкладку мода.
                    main.PaletteLayer.Visibility = Visibility.Visible;
                    main.PaletteInput.Text = "sample";
                    var paletteRows = main.PaletteList.ItemsSource.Cast<PaletteRow>().ToList();
                    Assert.Contains(paletteRows, r => r.Text == "Сбросить счётчик примера мода");

                    // 5б. Жизненный цикл открытой вкладки мода:
                    //     1) SyncModTabs (напр. при SetTabBadge) НЕ пересоздаёт текущую страницу мода;
                    main.Open("mod:sample-mod:overview");
                    var openedPage = main.Section.Content;
                    Assert.NotNull(openedPage);
                    main.SyncModTabs();
                    Assert.Same(openedPage, main.Section.Content);

                    //     2) Сворачивание и разворачивание меню сохраняет Tooltip у вкладки и кнопки мода;
                    main.ShowRailParts(compact: true);
                    main.ShowRailParts(compact: false);
                    var restoredTab = main.Rail.Children.OfType<RadioButton>().Single(r => Equals(r.Tag, "mod:sample-mod:overview"));
                    var restoredBtn = main.Rail.Children.OfType<Button>().Single(b => Equals(b.Content, "Счётчик +1"));
                    Assert.NotNull(restoredTab.ToolTip);
                    Assert.NotNull(restoredBtn.ToolTip);

                    //     3) Уход со вкладки мода в «Маршруты» сбрасывает _activeModSection,
                    //        и последующий SyncModTabs не перетягивает выбор обратно на мод;
                    main.Open("routes");
                    Assert.Equal(Visibility.Visible, main.RoutesHost.Visibility);
                    main.SyncModTabs();
                    Assert.Equal(Visibility.Visible, main.RoutesHost.Visibility);
                    Assert.False(main.Rail.Children.OfType<RadioButton>().Single(r => Equals(r.Tag, "mod:sample-mod:overview")).IsChecked);

                    //     4) Второе окно (после закрытия в трей и повторного открытия) сразу получает вкладку мода;
                    var secondWindow = new MainWindow();
                    Assert.Contains(secondWindow.Rail.Children.OfType<RadioButton>(), r => Equals(r.Tag, "mod:sample-mod:overview"));

                    //     5) Если отключить мод, пока открыта его вкладка, SyncModTabs уводит на «Моды».
                    main.Open("mod:sample-mod:overview");
                    runtime.Disable("sample-mod");
                    main.SyncModTabs();
                    Assert.IsType<ModsView>(main.Section.Content);
                    Assert.Empty(runtime.ActiveTabs);

                    // Возвращаем мод в работу для следующих проверок этого же теста.
                    Assert.True(runtime.Enable("sample-mod", confirmedByUser: true).Ok);
                }
                finally
                {
                    ModRuntime.ReplaceCurrent(previous);
                }

                // 6. Смена темы доходит до мода.
                dark = false;
                runtime.NotifyThemeChanged();

                // 7. Вспомогательные окна и ModsView (с установленным модом тоже «Установленные» первыми).
                var trustWindow = new ModTrustWindow(entry.Installed, hashChanged: false);
                Assert.False(trustWindow.Confirmed);
                trustWindow.Close();

                var settingsWindow = new ModSettingsWindow(entry.Installed.DisplayName, "1.0.0", settingsContent!);
                settingsWindow.Close();

                var view = new ModsView(runtime);
                Assert.True(view.InstalledTab.IsChecked);
                Assert.Equal(Visibility.Visible, view.InstalledPanel.Visibility);

                // 8. Отключение снимает вкладку, кнопки, пункты трея, действия и зовёт Shutdown.
                runtime.Disable("sample-mod");
                Assert.Empty(runtime.ActiveTabs);
                Assert.Empty(runtime.ActiveRailButtons);
                Assert.Empty(runtime.ActiveHomeActions);
                Assert.Empty(runtime.ActiveTrayItems);
                Assert.Empty(runtime.ActiveSearchTasks);
                Assert.True(runtime.RestartRecommended);
                Assert.Contains(logs, l => l.Contains("остановлен", StringComparison.OrdinalIgnoreCase));

                runtime.ShutdownAll();
            });
        }
        finally
        {
            // SampleMod.dll остаётся загруженным в текущем процессе до завершения dotnet test.
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task SupervisorModHostLoadsSampleModConfiguresWinwsAndReadsStagedServices()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-sup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var archivePath = CreateSampleArchive(temp);
            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");

            var install = ModInstaller.InstallFromArchive(
                archivePath, ModTrust.Official, false, enableAfterInstall: true, null, modsDir, statePath, staging);
            Assert.True(install.Ok, install.Message);

            // Записываем декларативную службу от активного мода.
            var dummyExe = Path.Combine(modsDir, "sample-mod", "helper.exe");
            File.WriteAllText(dummyExe, "dummy");
            SupervisorModHost.SaveStagedServices(
                [new StagedModService("sample-mod", Path.Combine(modsDir, "sample-mod"), new ModProcessServiceSpec
                {
                    Name = "mod-helper",
                    ExecutablePath = "helper.exe",
                    Arguments = ["--port", "12345"],
                })],
                stagedServices);

            var logs = new List<string>();
            var host = new SupervisorModHost(
                modsDirectory: modsDir,
                statePath: statePath,
                stagedServicesPath: stagedServices,
                log: logs.Add);
            host.Load(noMods: false);

            Assert.Equal(1, host.LoadedCount);

            var args = new List<string> { "--filter-tcp=443" };
            host.ConfigureWinws(args, "test-preset", temp);
            Assert.Contains(logs, l => l.Contains("winws2 хук", StringComparison.OrdinalIgnoreCase));

            var services = host.CreateServices(noMods: false);
            var svc = Assert.Single(services);
            Assert.Equal("mod:sample-mod:mod-helper", svc.Name);
            Assert.Empty(svc.EngineProcessNames);

            // В безопасном режиме (--no-mods) супервизор не грузит моды и их службы.
            var safeHost = new SupervisorModHost(modsDir, statePath, stagedServices, _ => { });
            safeHost.Load(noMods: true);
            Assert.Equal(0, safeHost.LoadedCount);
            Assert.Empty(safeHost.CreateServices(noMods: true));

            using var cts = new CancellationTokenSource();
            host.StartBackground(cts.Token);
            cts.Cancel();
            await host.StopBackgroundAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void ContentOnlyModEnablesWithoutConfirmationInModRuntime()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-content-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var zipPath = Path.Combine(temp, "theme-only.nzmod");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                void Add(string name, string content)
                {
                    var e = zip.CreateEntry(name);
                    using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                    w.Write(content);
                }

                Add("mod.json", """
                {
                  "id": "theme-only",
                  "name": "Только тема",
                  "version": "1.0.0",
                  "author": "Tester",
                  "description": "Контентный мод без кода.",
                  "apiVersion": 1
                }
                """);
                Add("themes/my-theme/theme.json", """{ "name": "Мод", "dark": true }""");
            }

            var runtime = new ModRuntime(
                modsDirectory: Path.Combine(temp, "mods"),
                statePath: Path.Combine(temp, "config", "mods.json"),
                crashLockPath: Path.Combine(temp, "runtime", "mods-loading.lock"),
                stagingRoot: Path.Combine(temp, "runtime", "staging"),
                log: _ => { },
                stagedServicesPath: Path.Combine(temp, "runtime", "mods-services.json"));

            runtime.Startup(noMods: false);
            var installed = runtime.InstallFromFile(zipPath);
            Assert.True(installed.Ok, installed.Message);

            // Контентный мод без .dll включается сразу без предупреждения о коде.
            var enabled = runtime.Enable("theme-only", confirmedByUser: false);
            Assert.True(enabled.Ok, enabled.Message);
            Assert.False(enabled.NeedsConfirmation);

            var entry = Assert.Single(runtime.Entries);
            Assert.True(entry.Active);
            Assert.True(entry.Enabled);
            Assert.True(entry.HashTrusted);
            Assert.False(entry.Installed.HasCode);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void CrashLockForcesSafeModeOnStartup()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-safe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            ModCrashGuard.BeginMod("crashy-mod", lockPath);

            var runtime = new ModRuntime(
                modsDirectory: Path.Combine(temp, "mods"),
                statePath: Path.Combine(temp, "config", "mods.json"),
                crashLockPath: lockPath,
                stagingRoot: Path.Combine(temp, "runtime", "staging"),
                log: _ => { });

            runtime.Startup(noMods: false);

            Assert.True(runtime.SafeMode);
            Assert.Equal("crashy-mod", runtime.CrashCulprit);
            Assert.False(File.Exists(lockPath));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void CorruptedDllReportsRuntimeErrorWithoutCrashingHost()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-bad-dll-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var modDir = Path.Combine(temp, "mods", "corrupted-dll");
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, "mod.json"), """
            {
              "id": "corrupted-dll",
              "name": "Битая DLL",
              "version": "1.0.0",
              "author": "Tester",
              "apiVersion": 1,
              "entry": "Broken.dll"
            }
            """);
            File.WriteAllText(Path.Combine(modDir, "Broken.dll"), "not a valid PE image");

            var runtime = new ModRuntime(
                modsDirectory: Path.Combine(temp, "mods"),
                statePath: Path.Combine(temp, "config", "mods.json"),
                crashLockPath: Path.Combine(temp, "runtime", "mods-loading.lock"),
                stagingRoot: Path.Combine(temp, "runtime", "staging"),
                log: _ => { },
                stagedServicesPath: Path.Combine(temp, "runtime", "mods-services.json"));

            runtime.Startup(noMods: false);
            var attempt = runtime.Enable("corrupted-dll", confirmedByUser: true);
            Assert.False(attempt.Ok);

            var entry = Assert.Single(runtime.Entries);
            Assert.False(entry.Active);
            Assert.NotNull(entry.RuntimeError);
            Assert.Empty(runtime.ActiveTabs);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void TamperedDllIsRefusedByBothModRuntimeAndSupervisorModHost()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-tamper-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var archivePath = CreateSampleArchive(temp);
            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var staging = Path.Combine(temp, "runtime", "staging");

            Assert.True(ModInstaller.InstallFromArchive(archivePath, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);

            // Подменяем SampleMod.dll на диске после установки и подтверждения.
            var dllPath = Path.Combine(modsDir, "sample-mod", "SampleMod.dll");
            using (var fs = File.Open(dllPath, FileMode.Append))
                fs.WriteByte(0x00);

            // 1. Супервизор обязан отказать в загрузке подменённой сборки.
            var supHost = new SupervisorModHost(modsDir, statePath, Path.Combine(temp, "runtime", "mods-services.json"), _ => { });
            supHost.Load(noMods: false);
            Assert.Equal(0, supHost.LoadedCount);

            // 2. ModRuntime обязан пропустить сборку и пометить HashTrusted == false.
            var logs = new List<string>();
            var runtime = new ModRuntime(
                modsDirectory: modsDir,
                statePath: statePath,
                crashLockPath: Path.Combine(temp, "runtime", "mods-loading.lock"),
                stagingRoot: staging,
                log: logs.Add,
                stagedServicesPath: Path.Combine(temp, "runtime", "mods-services.json"));

            runtime.Startup(noMods: false);
            var entry = Assert.Single(runtime.Entries);
            Assert.False(entry.Active);
            Assert.False(entry.HashTrusted);
            Assert.Empty(runtime.ActiveTabs);
            Assert.Contains(logs, l => l.Contains("изменился файл сборки", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task PrepareSetsSafeModeBeforeLoadAndConcurrentReadsStayThreadSafe()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-conc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var prevDisabled = ModContent.Disabled;

        try
        {
            var archivePath = CreateSampleArchive(temp);
            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");

            // 1. Двухфазный старт: Prepare(noMods: true) сразу ставит SafeMode и ModContent.Disabled.
            var safeRuntime = new ModRuntime(modsDir, statePath, lockPath, staging, _ => { }, stagedServicesPath: stagedServices);
            safeRuntime.Prepare(noMods: true);
            Assert.True(safeRuntime.SafeMode);
            Assert.True(ModContent.Disabled);
            safeRuntime.LoadEnabledMods();
            Assert.Empty(safeRuntime.ActiveTabs);

            // 2. Потокобезопасность: параллельные чтения RunDoctorChecks / ApplySingBoxHooks / ActiveTabs
            //    одновременно с Enable / Disable не должны бросать InvalidOperationException.
            var runtime = new ModRuntime(modsDir, statePath, lockPath, staging, _ => { }, stagedServicesPath: stagedServices);
            runtime.Prepare(noMods: false);
            runtime.LoadEnabledMods();
            Assert.True(runtime.InstallFromFile(archivePath).Ok);
            Assert.True(runtime.Enable("sample-mod", confirmedByUser: true).Ok);

            using var cts = new CancellationTokenSource();
            var readerTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    _ = runtime.RunDoctorChecks();
                    _ = runtime.ApplySingBoxHooks("""{"outbounds":[]}""", OperatingMode.Selective, dnsOnly: false);
                    _ = runtime.ActiveTabs;
                    _ = runtime.ActiveHomeActions;
                }
            });

            for (int i = 0; i < 15; i++)
            {
                runtime.Disable("sample-mod");
                Assert.True(runtime.Enable("sample-mod", confirmedByUser: true).Ok);
            }

            cts.Cancel();
            await readerTask;
            runtime.ShutdownAll();
        }
        finally
        {
            ModContent.Disabled = prevDisabled;
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }
}
