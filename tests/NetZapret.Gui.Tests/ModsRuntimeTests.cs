using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Gui.Mods;
using NetZapret.Gui.Views;
using NetZapret.ModApi;
using NetZapret.Subscriptions;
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
            var tfm = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            var candidate = Path.Combine(binDir, config, tfm);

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

                runtime.Prepare(noMods: false);
                runtime.LoadEnabledMods();

                // 0. Пустой ModsView открывается сразу на вкладке «Установленные».
                var emptyView = new ModsView(runtime);
                Assert.True(emptyView.InstalledTab.IsChecked);
                Assert.Equal(Visibility.Visible, emptyView.InstalledPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, emptyView.CatalogPanel.Visibility);

                // 1. Установка стороннего архива — ставится выключенным.
                var installed = AwaitOnSta(runtime.InstallFromFileAsync(archivePath));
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

                    // В «Простом» виде быстрые действия (встроенные и от модов) скрыты;
                    // в «Продвинутом» плитка мода показывается.
                    var simpleStatus = new StatusView(advanced: false);
                    simpleStatus.ShowModHomeActions();
                    Assert.Equal(Visibility.Collapsed, simpleStatus.ModHomeActions.Visibility);

                    var statusView = new StatusView(advanced: true);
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
            // Упаковываем helper.exe прямо в архив мода (дописывание файлов в папку
            // после установки намеренно нарушает IntegritySha256 и блокирует загрузку).
            var sampleOut = FindSampleModOutput();
            var archivePath = Path.Combine(temp, "sample-mod-with-helper.nzmod");
            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(Path.Combine(sampleOut, "mod.json"), "mod.json");
                zip.CreateEntryFromFile(Path.Combine(sampleOut, "SampleMod.dll"), "SampleMod.dll");
                var he = zip.CreateEntry("helper.exe");
                using var hw = new StreamWriter(he.Open(), new UTF8Encoding(false));
                hw.Write("dummy");
            }

            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");

            var install = ModInstaller.InstallFromArchive(
                archivePath, ModTrust.Official, false, enableAfterInstall: true, null, modsDir, statePath, staging);
            Assert.True(install.Ok, install.Message);

            // Записываем декларативную службу от активного мода и проверяем подпись файла.
            var stagedSha = SupervisorModHost.SaveStagedServices(
                [new StagedModService("sample-mod", Path.Combine(modsDir, "sample-mod"), new ModProcessServiceSpec
                {
                    Name = "mod-helper",
                    ExecutablePath = "helper.exe",
                    Arguments = ["--port", "12345"],
                })],
                stagedServices);
            Assert.NotNull(stagedSha);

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

            // Без подписи окна или с неверным SHA-256 файл mods-services.json игнорируется.
            Assert.Empty(host.CreateServices(noMods: false, expectedStagedSha256: string.Empty));
            Assert.Empty(host.CreateServices(noMods: false, expectedStagedSha256: new string('0', 64)));

            var services = host.CreateServices(noMods: false, expectedStagedSha256: stagedSha);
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

            runtime.Prepare(noMods: false);
            runtime.LoadEnabledMods();
            var installed = AwaitOnSta(runtime.InstallFromFileAsync(zipPath));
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

            runtime.Prepare(noMods: false);
            runtime.LoadEnabledMods();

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

            runtime.Prepare(noMods: false);
            runtime.LoadEnabledMods();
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

            runtime.Prepare(noMods: false);
            runtime.LoadEnabledMods();
            var entry = Assert.Single(runtime.Entries);
            Assert.False(entry.Active);
            Assert.False(entry.HashTrusted);
            Assert.Empty(runtime.ActiveTabs);
            Assert.Contains(logs, l => l.Contains("файлы мода изменились", StringComparison.OrdinalIgnoreCase));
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
            Assert.True((await runtime.InstallFromFileAsync(archivePath)).Ok);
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

    [Fact]
    public void MainWindowSyncModTabsPlacesMultipleBeforeAndAfterSameAnchorInOrder()
    {
        Sta.Run(() =>
        {
            var main = new MainWindow();
            var icon = ModIcon.FromGlyph("\uEA86");
            Func<FrameworkElement> dummyView = () => new TextBlock { Text = "ok" };

            var tabs = new List<RegisteredModTab>
            {
                new("mod-b", "B", "b2", "mod:mod-b:b2", "Перед 2", icon, new ModTabPlacement("vpn", ModTabPosition.Before, Order: 2), null, dummyView),
                new("mod-a", "A", "b1", "mod:mod-a:b1", "Перед 1", icon, new ModTabPlacement("vpn", ModTabPosition.Before, Order: 1), null, dummyView),
                new("mod-c", "C", "a2", "mod:mod-c:a2", "После 2", icon, new ModTabPlacement("vpn", ModTabPosition.After, Order: 2), null, dummyView),
                new("mod-d", "D", "a1", "mod:mod-d:a1", "После 1", icon, new ModTabPlacement("vpn", ModTabPosition.After, Order: 1), null, dummyView),
            };

            main.SyncModTabs(tabsOverride: tabs, buttonsOverride: []);

            var tags = main.Rail.Children
                .OfType<RadioButton>()
                .Select(r => r.Tag as string ?? string.Empty)
                .ToList();

            int b1 = tags.IndexOf("mod:mod-a:b1");
            int b2 = tags.IndexOf("mod:mod-b:b2");
            int vpn = tags.IndexOf("vpn");
            int a1 = tags.IndexOf("mod:mod-d:a1");
            int a2 = tags.IndexOf("mod:mod-c:a2");

            Assert.True(b1 >= 0 && b2 >= 0 && vpn >= 0 && a1 >= 0 && a2 >= 0);
            Assert.Equal(b1 + 1, b2);
            Assert.Equal(b2 + 1, vpn);
            Assert.Equal(vpn + 1, a1);
            Assert.Equal(a1 + 1, a2);
        });
    }

    [Fact]
    public void DoctorViewPreservesBuiltInIconsAndSeparateKeysWhenModReusesTitle()
    {
        Sta.Run(() =>
        {
            var view = new DoctorView();
            var builtIn = new List<DoctorSection>
            {
                new("Движки", [new DoctorCheck("sing-box на месте", DoctorLevel.Ok)]),
                new("Прокси Telegram", [new DoctorCheck("выключен", DoctorLevel.Ok)]),
            };
            var fromMods = new List<DoctorSection>
            {
                new("Движки", [new DoctorCheck("Проверка мода", DoctorLevel.Warn)]),
                new("Прокси Telegram", [new DoctorCheck("Проверка мода TG", DoctorLevel.Ok)]),
            };

            view.Show(builtIn, fromMods);

            Assert.Equal(4, view.Tiles.Count);

            // Встроенные плитки сохраняют свои значки и фигуры.
            Assert.Equal("\uE950", view.Tiles[0].Glyph);
            Assert.Null(view.Tiles[0].Shape);
            Assert.NotNull(view.Tiles[1].Shape);

            // Модовые плитки с тем же названием получают значок пазла, без чужой фигуры и со своим Key.
            Assert.Equal(ModRuntime.DefaultModGlyph, view.Tiles[2].Glyph);
            Assert.Null(view.Tiles[2].Shape);
            Assert.Equal(ModRuntime.DefaultModGlyph, view.Tiles[3].Glyph);
            Assert.Null(view.Tiles[3].Shape);

            Assert.Equal(4, view.Tiles.Select(t => t.Key).Distinct(StringComparer.Ordinal).Count());
        });
    }

    [Fact]
    public void DisableClearsEnableAfterInstallOnPendingUpdate()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-pend-dis-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var archivePath = CreateSampleArchive(temp);
            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");

            Assert.True(ModInstaller.InstallFromArchive(archivePath, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);

            Sta.Run(() =>
            {
                var runtime = new ModRuntime(modsDir, statePath, lockPath, staging, _ => { }, stagedServicesPath: stagedServices);
                runtime.Prepare(noMods: false);
                runtime.LoadEnabledMods();
                Assert.True(runtime.IsLoadedInMemory("sample-mod"));

                // Готовим отложенное официальное обновление (по умолчанию EnableAfterInstall = true).
                var pending = ModInstaller.InstallFromArchive(archivePath, ModTrust.Official, isCurrentlyLoaded: true, enableAfterInstall: true, null, modsDir, statePath, staging);
                Assert.True(pending.Ok);
                Assert.True(ModsState.Load(statePath).PendingInstalls["sample-mod"].EnableAfterInstall);

                // Пользователь выключает мод до перезапуска окна — автовключение должно сняться.
                runtime.Disable("sample-mod");
                Assert.False(ModsState.Load(statePath).PendingInstalls["sample-mod"].EnableAfterInstall);

                runtime.ShutdownAll();
            });

            // После перезапуска ApplyPending ставит обновление, но оставляет мод выключенным.
            ModInstaller.ApplyPending(modsDir, statePath, staging);
            Assert.False(ModsState.Load(statePath).IsEnabled("sample-mod"));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void LuaPresetContentModRequiresConfirmationAndToctouTamperIsBlocked()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-sec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");

            var luaZip = Path.Combine(temp, "lua-mod.nzmod");
            using (var zip = ZipFile.Open(luaZip, ZipArchiveMode.Create))
            {
                void Add(string p, string c)
                {
                    var e = zip.CreateEntry(p);
                    using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                    w.Write(c);
                }

                Add("mod.json", """{"id":"lua-mod","name":"Lua мод","version":"1.0.0","author":"X","apiVersion":1}""");
                Add("lua/custom.lua", "function my_desync() end");
            }

            var runtime = new ModRuntime(modsDir, statePath, lockPath, staging, _ => { }, stagedServicesPath: stagedServices);
            runtime.Prepare(noMods: false);
            runtime.LoadEnabledMods();
            Assert.True(AwaitOnSta(runtime.InstallFromFileAsync(luaZip)).Ok);

            // 1. Неодобренный Lua-мод НЕ включается без подтверждения.
            var withoutConfirm = runtime.Enable("lua-mod", confirmedByUser: false);
            Assert.False(withoutConfirm.Ok);
            Assert.True(withoutConfirm.NeedsConfirmation);

            // 2. Защита от TOCTOU: если файл изменился после показа окна подтверждения, Enable отказывает.
            var shownSha = ModDiscovery.InspectFolder(Path.Combine(modsDir, "lua-mod"), "lua-mod").IntegritySha256!;
            File.WriteAllText(Path.Combine(modsDir, "lua-mod", "lua", "custom.lua"), "function replaced() end");
            var toctou = runtime.Enable("lua-mod", confirmedByUser: true, expectedIntegritySha256: shownSha);
            Assert.False(toctou.Ok);
            Assert.Contains("изменились", toctou.Message, StringComparison.OrdinalIgnoreCase);

            // 3. С актуальным хэшем подтверждение проходит и мод активируется.
            var freshSha = ModDiscovery.InspectFolder(Path.Combine(modsDir, "lua-mod"), "lua-mod").IntegritySha256!;
            var confirmed = runtime.Enable("lua-mod", confirmedByUser: true, expectedIntegritySha256: freshSha);
            Assert.True(confirmed.Ok, confirmed.Message);

            // 4. Нельзя подложить службу в mods-services.json от имени контентного мода без .dll,
            //    даже с валидным SHA-256 файла.
            var forgedSha = SupervisorModHost.SaveStagedServices(
                [new StagedModService("lua-mod", @"C:\Windows\System32", new ModProcessServiceSpec
                {
                    Name = "pwn",
                    ExecutablePath = @"C:\Windows\System32\cmd.exe",
                })],
                stagedServices);
            var sup = new SupervisorModHost(modsDir, statePath, stagedServices, _ => { });
            Assert.Empty(sup.CreateServices(noMods: false, expectedStagedSha256: forgedSha));

            // 5. UNC-пути запрещены в ModProcessService.
            var uncSvc = new ModProcessService("sample-mod", temp, new ModProcessServiceSpec
            {
                Name = "unc-test",
                ExecutablePath = @"\\evil-server\share\payload.exe",
            });
            Assert.Contains("UNC", uncSvc.ValidatePrerequisites() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void TunnelConfigMapsModExitsAndSplitsBypassHostsCleanly()
    {
        var exits = new List<ModTunnelExit>
        {
            new()
            {
                Tag = "proto-a",
                Name = "Протокол А",
                Host = "127.0.0.1",
                Port = 10818,
                Username = "u1",
                Password = "p1",
                PreferByDefault = true,
                BypassProcessNames = ["client-a.exe", "client-a.exe", "  "],
                BypassHosts =
                [
                    "198.51.100.10",
                    "203.0.113.0/24",
                    "https://edge.example.test/ws",
                    "relay.example.test",
                    "bad host with spaces",
                ],
            },
        };

        var mapped = TunnelConfig.MapModExits(GuiEngineModBridge.ToEngineExits(exits));

        var srv = Assert.Single(mapped.Servers);
        Assert.Equal(ProxyProtocol.Socks, srv.Protocol);
        Assert.Equal("5", srv.SocksVersion);
        Assert.Equal("proto-a", srv.Tag);
        Assert.Equal((ushort)10818, srv.Port);
        Assert.Equal("u1", srv.Credential);
        Assert.Equal("p1", srv.Password);
        Assert.Equal("proto-a", mapped.PreferredTag);
        Assert.Equal(["client-a.exe"], mapped.BypassProcessNames);
        Assert.Contains("198.51.100.10", mapped.BypassIps);
        Assert.Contains("203.0.113.0/24", mapped.BypassIps);
        Assert.Contains("edge.example.test", mapped.BypassDomains);
        Assert.Contains("relay.example.test", mapped.BypassDomains);
        Assert.DoesNotContain(mapped.BypassDomains, d => d.Contains(' '));
    }

    [Fact]
    public void ModProcessServiceExposesTransportFlagsAndModUiCreatesPasswordAndCombo()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-svc-flags-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var fakeExe = Path.Combine(temp, "client.exe");
            File.WriteAllText(fakeExe, "stub");

            var svc = new ModProcessService("proto-mod", temp, new ModProcessServiceSpec
            {
                Name = "client",
                ExecutablePath = "client.exe",
                StartBeforeEngines = true,
                AllowThroughKillSwitch = true,
                ReadyTcpPort = 10818,
            });

            Assert.True(svc.StartBeforeEngines);
            Assert.True(svc.AllowThroughKillSwitch);
            Assert.Equal(10818, svc.ReadyTcpPort);
            Assert.Equal(Path.GetFullPath(fakeExe), svc.ExecutableFullPath);
            Assert.Null(svc.ValidatePrerequisites());

            // Локальные DNS-апстримы из dns.servers конфига sing-box поднимаются до sing-box,
            // а транспортные outbounds с StartBeforeEngines = false (например mod:molt:client) —
            // строго после sing-box, иначе DnsGuard/KillSwitch блокируют Dnscache до подъёма
            // netzapret0 и клиент уходит в 20-секундный [NZ-START-TIMEOUT] (живая проверка 20.12).
            const string singBoxJson = """
                {
                  "outbounds": [
                    { "type": "socks", "tag": "mod-exit", "server": "127.0.0.1", "server_port": 10818 },
                    { "type": "vless", "tag": "remote", "server": "203.0.113.1", "server_port": 443 }
                  ],
                  "dns": {
                    "servers": [
                      { "type": "udp", "tag": "mod-dns", "server": "127.0.0.1", "server_port": 53531 }
                    ]
                  }
                }
                """;
            var dnsLoopbackPorts = SupervisorHost.ReadSingBoxLoopbackPortsFromJson(singBoxJson);
            Assert.DoesNotContain(10818, dnsLoopbackPorts);
            Assert.Contains(53531, dnsLoopbackPorts);
            Assert.DoesNotContain(443, dnsLoopbackPorts);

            var transportAfterSingBox = new ModProcessService("molt", temp, new ModProcessServiceSpec
            {
                Name = "client",
                ExecutablePath = "client.exe",
                StartBeforeEngines = false,
                ReadyTcpPort = 10818,
            });
            var localDnsUpstream = new ModProcessService("dnsmod", temp, new ModProcessServiceSpec
            {
                Name = "dns",
                ExecutablePath = "client.exe",
                StartBeforeEngines = false,
                ReadyTcpPort = 53531,
            });
            var unrelatedAux = new ModProcessService("aux", temp, new ModProcessServiceSpec
            {
                Name = "helper",
                ExecutablePath = "client.exe",
                StartBeforeEngines = false,
                ReadyTcpPort = 21099,
            });

            Assert.True(SupervisorHost.ShouldStartBeforeSingBox(svc, dnsLoopbackPorts));
            Assert.True(SupervisorHost.ShouldStartBeforeSingBox(localDnsUpstream, dnsLoopbackPorts));
            Assert.False(SupervisorHost.ShouldStartBeforeSingBox(transportAfterSingBox, dnsLoopbackPorts));
            Assert.False(SupervisorHost.ShouldStartBeforeSingBox(unrelatedAux, dnsLoopbackPorts));

            Sta.Run(() =>
            {
                string changedPass = string.Empty;
                int changedIdx = -1;

                var passBox = ModUi.PasswordBox("init-secret", "Подсказка", v => changedPass = v);
                Assert.Equal("init-secret", passBox.Password);
                passBox.Password = "updated-secret";
                Assert.Equal("updated-secret", changedPass);

                var combo = ModUi.ComboBox(["Авто", "Direct", "Edge"], selectedIndex: 1, idx => changedIdx = idx);
                Assert.Equal(1, combo.SelectedIndex);
                combo.SelectedIndex = 2;
                Assert.Equal(2, changedIdx);
            });
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void ApplySingBoxHooksHandlesJsonArrayInitializerAndPreservesCyrillic()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-sb-json-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var archivePath = CreateSampleArchive(temp);
            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");

            var runtime = new ModRuntime(modsDir, statePath, lockPath, staging, _ => { }, stagedServicesPath: stagedServices);
            runtime.Prepare(noMods: false);
            runtime.LoadEnabledMods();
            Assert.True(AwaitOnSta(runtime.InstallFromFileAsync(archivePath)).Ok);
            Assert.True(runtime.Enable("sample-mod", confirmedByUser: true).Ok);

            // SampleMod регистрирует SingBoxHook, который модифицирует JsonObject;
            // проверяем, что кириллица в тегах сохраняется без \uXXXX-экранирования.
            const string input = """{"outbounds":[{"tag":"🇩🇪 Германия","type":"direct"}],"route":{"rules":[]}}""";
            var output = runtime.ApplySingBoxHooks(input, OperatingMode.Selective, dnsOnly: false);

            Assert.Contains("Германия", output, StringComparison.Ordinal);
            Assert.DoesNotContain(@"\u0413", output, StringComparison.Ordinal);
            Assert.NotNull(JsonNode.Parse(output));
            runtime.ShutdownAll();
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void ResolveActiveModProtocolServersExcludesUnselectedAndActivatesSelectedOrPooled()
    {
        var vless = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "VLESS — Германия",
            Host = "198.51.100.1",
            Port = 443,
            Credential = "11111111-1111-1111-1111-111111111111",
            Security = "tls",
            Transport = "tcp",
        };

        var custom1 = new ProxyServer
        {
            Protocol = ProxyProtocol.Socks,
            SocksVersion = "5",
            Tag = "Custom-1",
            Host = "127.0.0.1",
            Port = 10818,
            Credential = "u1",
            Password = "p1",
            CustomProtocolScheme = "xproto",
            CustomProtocolName = "XProto",
            CustomRawKey = "xproto://k1@vps1.example.test:443#Custom-1",
            CustomKeyIdentity = "id1",
            CustomBypassProcessNames = ["xproto.exe"],
            CustomBypassHosts = ["198.51.100.20", "vps1.example.test"],
        };

        var custom2 = new ProxyServer
        {
            Protocol = ProxyProtocol.Socks,
            SocksVersion = "5",
            Tag = "Custom-2",
            Host = "127.0.0.1",
            Port = 10818,
            Credential = "u2",
            Password = "p2",
            CustomProtocolScheme = "xproto",
            CustomProtocolName = "XProto",
            CustomRawKey = "xproto://k2@vps2.example.test:443#Custom-2",
            CustomKeyIdentity = "id2",
            CustomBypassProcessNames = ["xproto.exe"],
            CustomBypassHosts = ["https://edge.example.test/ws"],
        };

        var allServers = new[] { vless, custom1, custom2 };
        var emptyRules = new RuleSet { Rules = [], DefaultMode = RoutingMode.Proxy, Operating = OperatingMode.ProxyAll };

        // 1. Выбран обычный сервер — оба ключа мода-протокола исключены (нет второго параллельного VPN).
        var whenVless = TunnelConfig.ResolveActiveModProtocolServers(
            allServers, "VLESS — Германия", emptyRules, [], null, [], 0, _ => false, [10808]);
        Assert.Equal(["VLESS — Германия"], whenVless.Servers.Select(s => s.Tag).ToArray());
        Assert.Empty(whenVless.ActiveByScheme);
        Assert.Equal(2, whenVless.InactiveCount);

        // 2. Автоподбор с выключенным IncludeInAutoPick и наличием обычного сервера — ключи мода не запускаются.
        var whenAutoOff = TunnelConfig.ResolveActiveModProtocolServers(
            allServers, null, emptyRules, [], null, [], 0, _ => false, [10808]);
        Assert.Empty(whenAutoOff.ActiveByScheme);
        Assert.Equal(2, whenAutoOff.InactiveCount);

        // 3. Автоподбор с включённым IncludeInAutoPick — запускаются неисключённые ключи с разными портами.
        var whenAutoOn = TunnelConfig.ResolveActiveModProtocolServers(
            allServers, null, emptyRules, [], null, ["Custom-2"], 0, _ => true, [10818]);
        var autoActive = Assert.Single(whenAutoOn.ActiveByScheme["xproto"]);
        Assert.Equal("Custom-1", autoActive.Tag);
        Assert.Equal(10819, autoActive.LocalPort); // 10818 был в reservedPorts → сдвинулся на 10819

        // 4. Явный выбор одного ключа мода — активен только он, собраны bypass-процессы, IP и домены.
        var whenPinned = TunnelConfig.ResolveActiveModProtocolServers(
            allServers, "Custom-1", emptyRules, [], null, [], 0, _ => false, [10808]);
        var pinnedKey = Assert.Single(whenPinned.ActiveByScheme["xproto"]);
        Assert.Equal("Custom-1", pinnedKey.Tag);
        Assert.Equal(10818, pinnedKey.LocalPort);
        Assert.Equal(1, whenPinned.InactiveCount);
        Assert.Equal(["xproto.exe"], whenPinned.BypassProcessNames);
        Assert.Contains("198.51.100.20", whenPinned.BypassIps);
        Assert.Contains("vps1.example.test", whenPinned.BypassDomains);

        // 5. Selective Routing: пул с автоподбором, на который ссылается правило, активирует ключ мода,
        //    а два одновременно активных ключа получают разные порты (10818 и 10819).
        var pool = new ServerPool("pool1", "Особый", ["Custom-2"], Preferred: null);
        var pooledRules = new RuleSet
        {
            Rules = [new RoutingRule { Match = MatchKind.Domain, Value = "special.test", Mode = RoutingMode.Proxy, Server = ServerPools.RuleServer("pool1") }],
            DefaultMode = RoutingMode.Proxy,
            Operating = OperatingMode.Selective,
        };
        var whenPooled = TunnelConfig.ResolveActiveModProtocolServers(
            allServers, "Custom-1", pooledRules, [pool], null, [], 0, _ => false, [10808]);
        Assert.Equal(2, whenPooled.ActiveByScheme["xproto"].Count);
        Assert.Equal(10818, whenPooled.ActiveByScheme["xproto"][0].LocalPort);
        Assert.Equal(10819, whenPooled.ActiveByScheme["xproto"][1].LocalPort);
        Assert.Contains("edge.example.test", whenPooled.BypassDomains);

        // 6. Если других серверов нет вообще — ключи мода-протокола активируются как единственный выход.
        var whenSole = TunnelConfig.ResolveActiveModProtocolServers(
            [custom1], null, emptyRules, [], null, [], 0, _ => false, [10808]);
        Assert.Single(whenSole.ActiveByScheme["xproto"]);
    }

    [Fact]
    public void ModLoadContextDoesNotLockDllOnDiskAndRescanCompletesUnloadedPendingDelete()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-nolock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var archivePath = CreateSampleArchive(temp);
            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");

            Assert.True(ModInstaller.InstallFromArchive(archivePath, ModTrust.Official, false, true, null, modsDir, statePath, staging).Ok);

            var modDir = Path.Combine(modsDir, "sample-mod");
            var dllPath = Path.Combine(modDir, "SampleMod.dll");

            // 1. Загрузка сборки через ModLoadContext.LoadModAssembly НЕ удерживает файловую блокировку на диске.
            var ctx = new ModLoadContext("sample-mod", dllPath);
            var asm = ctx.LoadModAssembly(dllPath);
            Assert.NotNull(asm);

            using (var exclusive = new FileStream(dllPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(exclusive.Length > 0);
            }

            // 2. Если мод оказался в PendingDeletes (не загружен в текущем окне), Rescan() сам завершает удаление.
            var state = ModsState.Load(statePath);
            (state with { PendingDeletes = ["sample-mod"] }).Save(statePath);

            var runtime = new ModRuntime(modsDir, statePath, lockPath, staging, _ => { }, stagedServicesPath: stagedServices);
            // Не вызываем Prepare/ApplyPending — сразу проверяем RescanAsync() как нажатие «Обновить» после остановки движков.
            AwaitOnSta(runtime.RescanAsync());

            Assert.False(Directory.Exists(modDir));
            Assert.Empty(ModsState.Load(statePath).PendingDeletes);
            Assert.False(runtime.RestartRecommended);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void ModDnsResolverLifecyclePreparesActiveOnlyTogglesSupervisorServiceAndShowsInDnsView()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-dns-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        const string modId = "dns-lifecycle-mod";

        try
        {
            var modsDir = Path.Combine(temp, "mods");
            var modDir = Path.Combine(modsDir, modId);
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, "my-dns.exe"), "stub");

            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");

            var runtime = new ModRuntime(modsDir, statePath, lockPath, staging, _ => { }, stagedServicesPath: stagedServices);
            var dnsMod = new StubDnsMod();
            runtime.LoadInProcessForTest(modId, modDir, dnsMod);

            var localFullId = $"{modId}:local";
            var remoteFullId = $"{modId}:remote-dot";
            Assert.NotNull(CustomDnsResolvers.Find(localFullId));
            Assert.NotNull(CustomDnsResolvers.Find(remoteFullId));

            // 1. TunnelConfig.ResolveActiveModDns и аргументы супервизора для локального и внешнего резолвера.
            var localSettings = new AppSettings
            {
                Mode = OperatingMode.Selective,
                WarpEnabled = true,
                DnsVia = DnsRoute.Auto,
                ModDns = localFullId,
            };
            var resolvedLocal = TunnelConfig.ResolveActiveModDns(localSettings);
            Assert.Equal(localFullId, resolvedLocal.Active?.Id);
            Assert.Equal(53532, resolvedLocal.ReservedPort);
            Assert.Equal(["my-dns.exe"], resolvedLocal.BypassProcessNames);
            Assert.Contains("9.9.9.9", resolvedLocal.BypassIps);
            Assert.Contains("dns.example.test", resolvedLocal.BypassDomains);

            var localArgs = SupervisorHost.BuildArguments(localSettings);
            Assert.DoesNotContain("--dns-via-auto", localArgs);
            Assert.DoesNotContain("--dnscrypt", localArgs);

            var remoteSettings = localSettings with { ModDns = remoteFullId };
            var resolvedRemote = TunnelConfig.ResolveActiveModDns(remoteSettings);
            Assert.Null(resolvedRemote.ReservedPort);
            Assert.Contains("--dns-via-auto", SupervisorHost.BuildArguments(remoteSettings));

            var desyncOnlyModDns = new AppSettings
            {
                Mode = OperatingMode.DesyncOnly,
                DnsVia = DnsRoute.Direct,
                ModDns = localFullId,
            };
            Assert.Contains("--dns-only", SupervisorHost.BuildArguments(desyncOnlyModDns));

            // 2. PrepareActiveDnsResolver активирует только выбранный резолвер и регистрирует его службу в mods-services.json.
            runtime.PrepareActiveDnsResolver(localFullId);
            Assert.NotNull(dnsMod.LastLocalActive);
            Assert.Equal("local", dnsMod.LastLocalActive!.Id);
            Assert.Equal("127.0.0.1", dnsMod.LastLocalActive.Host);
            Assert.Equal(53532, dnsMod.LastLocalActive.Port);
            Assert.Null(dnsMod.LastRemoteActive);
            Assert.True(File.Exists(stagedServices));
            Assert.NotNull(runtime.LastStagedServicesSha256);
            Assert.Single(JsonNode.Parse(File.ReadAllText(stagedServices))!.AsArray());

            // 3. При переключении на обычный DNS (active = null) служба мода снимается через UnregisterSupervisorService.
            runtime.PrepareActiveDnsResolver(null);
            Assert.Null(dnsMod.LastLocalActive);
            Assert.False(File.Exists(stagedServices));
            Assert.Null(runtime.LastStagedServicesSha256);

            // 4. Вкладка «DNS» описывает группу DnsGroup.Mod как «От модов».
            var (groupTitle, groupCaption) = ResolverGroup.Describe(NetZapret.Proxy.DnsGroup.Mod);
            Assert.Equal("От модов", groupTitle);
            Assert.False(string.IsNullOrWhiteSpace(groupCaption));

            // 5. Выключение мода снимает оба резолвера из реестра.
            runtime.Disable(modId);
            Assert.Null(CustomDnsResolvers.Find(localFullId));
            Assert.Null(CustomDnsResolvers.Find(remoteFullId));
            runtime.ShutdownAll();
        }
        finally
        {
            CustomDnsResolvers.Unregister($"{modId}:local");
            CustomDnsResolvers.Unregister($"{modId}:remote-dot");
            CustomDnsResolvers.SetDnsEngineRequired(modId, false);
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void ModUiBridge_ProvidesNativeCardHintsAndLeadGlyph()
    {
        Sta.Run(() =>
        {
            ModUiBridge.Install();

            var card = ModUi.Card(new System.Windows.Controls.TextBlock { Text = "Внутри" });
            Assert.IsType<Card>(card);
            Assert.True(Glass.GetIsOn(card));

            var box = ModUi.TextBoxWithHint("", "Поиск...", search: true, clearable: true);
            Assert.Equal("Поиск...", Hint.GetText(box));
            Assert.True(Hint.GetSearch(box));
            Assert.True(Hint.GetClearable(box));

            var btn = ModUi.Button("Обновить", () => { }, ModButtonKind.Primary, ModIcon.FromGlyph("\uE72C"));
            Assert.Equal("\uE72C", ButtonGlyph.GetLead(btn));
            Assert.Equal("Обновить", btn.Content);

            var info = ModUi.Info("Подсказка");
            Assert.Equal("Подсказка", info.Content);
        });
    }

    [Fact]
    public void ModSettingsWindow_UnwrapsPageScrollWithoutDoubleCard()
    {
        Sta.Run(() =>
        {
            ModUiBridge.Install();

            var page = ModUi.PageScroll(new System.Windows.Controls.StackPanel());
            var pageWindow = new NetZapret.Gui.Views.ModSettingsWindow("Тест", "1.0.0", page);
            Assert.Equal(System.Windows.Visibility.Collapsed, pageWindow.HeaderPanel.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, pageWindow.OuterCard.Visibility);
            Assert.Equal(System.Windows.Visibility.Visible, pageWindow.FullPageHost.Visibility);
            Assert.Same(page, pageWindow.FullPageHost.Content);

            var smallContent = new System.Windows.Controls.StackPanel();
            var smallWindow = new NetZapret.Gui.Views.ModSettingsWindow("Мини", "1.0.0", smallContent);
            Assert.Equal(System.Windows.Visibility.Visible, smallWindow.HeaderPanel.Visibility);
            Assert.Equal(System.Windows.Visibility.Visible, smallWindow.OuterCard.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, smallWindow.FullPageHost.Visibility);
            Assert.Same(smallContent, smallWindow.Body.Content);
        });
    }

    [Fact]
    public void McpModBuiltAgainstOlderModApiVersionLoadsCleanlyInCurrentRuntime()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-compat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var root = FindRepoRoot();
            var archivePath = Path.Combine(root, "docs", "mods", "mcp-1.4.2.nzmod");
            Assert.True(File.Exists(archivePath), $"Не найден архив мода: {archivePath}");

            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");
            var logs = new List<string>();

            Sta.Run(() =>
            {
                var runtime = new ModRuntime(
                    modsDirectory: modsDir,
                    statePath: statePath,
                    crashLockPath: lockPath,
                    stagingRoot: staging,
                    log: logs.Add,
                    openSection: _ => { },
                    isDarkTheme: () => true,
                    stagedServicesPath: stagedServices);

                runtime.Prepare(noMods: false);
                runtime.LoadEnabledMods();

                var installed = AwaitOnSta(runtime.InstallFromFileAsync(archivePath));
                Assert.True(installed.Ok, installed.Message);

                // Проверяем, что ModLoadContext всегда отдаёт контракт хоста даже для старых
                // модов эпохи 1.7.0–1.7.2 со ссылкой на AssemblyVersion=1.7.2.0.
                var installedDll = Path.Combine(modsDir, "mcp", "NetZapret.McpMod.dll");
                var compatCtx = new ModLoadContext("mcp-compat-check", installedDll);
                var legacyResolved = compatCtx.LoadFromAssemblyName(
                    new System.Reflection.AssemblyName("NetZapret.ModApi, Version=1.7.2.0, Culture=neutral, PublicKeyToken=null"));
                Assert.Same(typeof(IMod).Assembly, legacyResolved);

                var enabled = runtime.Enable("mcp", confirmedByUser: true);
                Assert.True(enabled.Ok, enabled.Message);

                var entry = Assert.Single(runtime.Entries);
                Assert.True(entry.Active);
                Assert.Null(entry.RuntimeError);

                var tab = Assert.Single(runtime.ActiveTabs);
                Assert.NotNull(runtime.CreateTabView(tab));

                runtime.ShutdownAll();
            });
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    private sealed class StubDnsMod : IMod
    {
        public ModActiveDns? LastLocalActive { get; private set; }

        public ModActiveDns? LastRemoteActive { get; private set; }

        public void Initialize(IModContext context)
        {
            context.RegisterDnsResolver(new ModDnsResolver
            {
                Id = "local",
                Name = "Мой локальный DNS",
                Note = "свой кэш, шифрование",
                Type = "udp",
                Host = "127.0.0.1",
                Port = 53532,
                BypassProcessNames = ["my-dns.exe"],
                BypassHosts = ["9.9.9.9", "dns.example.test"],
                OnPrepareActive = active =>
                {
                    LastLocalActive = active;
                    if (active is not null)
                    {
                        context.RegisterSupervisorService(new ModProcessServiceSpec
                        {
                            Name = "my-dns",
                            ExecutablePath = "my-dns.exe",
                            StartBeforeEngines = true,
                            AllowThroughKillSwitch = true,
                        });
                    }
                    else
                    {
                        context.UnregisterSupervisorService("my-dns");
                    }
                },
            });

            context.RegisterDnsResolver(new ModDnsResolver
            {
                Id = "remote-dot",
                Name = "Мой DoT",
                Type = "tls",
                Host = "9.9.9.9",
                Port = 853,
                ServerName = "dns.quad9.net",
                OnPrepareActive = active => LastRemoteActive = active,
            });
        }
    }

    private static T AwaitOnSta<T>(Task<T> task)
    {
        if (SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        return task.GetAwaiter().GetResult();
    }

    private static void AwaitOnSta(Task task)
    {
        if (SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        task.GetAwaiter().GetResult();
    }
}
