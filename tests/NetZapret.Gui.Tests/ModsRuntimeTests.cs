using System.IO;
using System.IO.Compression;
using System.Windows;
using NetZapret.Core.Mods;
using NetZapret.Gui.Mods;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Сквозная проверка системы модов: загрузка настоящей сборки SampleMod.dll
/// в изолированный ModLoadContext, регистрация вкладки, окно настроек и безопасный режим.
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

    [Fact]
    public void SampleModLoadsThroughModRuntimeCreatesTabAndSettingsView()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-mod-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var sampleOut = FindSampleModOutput();
            var archivePath = Path.Combine(temp, "sample-mod.nzmod");

            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(Path.Combine(sampleOut, "mod.json"), "mod.json");
                zip.CreateEntryFromFile(Path.Combine(sampleOut, "SampleMod.dll"), "SampleMod.dll");
            }

            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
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
                    isDarkTheme: () => dark);

                runtime.Startup(noMods: false);

                // 1. Установка стороннего архива — ставится выключенным.
                var installed = runtime.InstallFromFile(archivePath);
                Assert.True(installed.Ok, installed.Message);
                Assert.Single(runtime.Entries);
                Assert.False(runtime.Entries[0].Enabled);

                // 2. Без явного согласия сторонний мод не включается.
                var needConfirm = runtime.Enable("sample-mod", confirmedByUser: false);
                Assert.False(needConfirm.Ok);
                Assert.True(needConfirm.NeedsConfirmation);

                // 3. После подтверждения грузится сразу, регистрирует вкладку и настройки.
                var enabled = runtime.Enable("sample-mod", confirmedByUser: true);
                Assert.True(enabled.Ok, enabled.Message);

                var entry = Assert.Single(runtime.Entries);
                Assert.True(entry.Active);
                Assert.True(entry.HasSettingsView);
                var tab = Assert.Single(runtime.ActiveTabs);
                Assert.Equal("mod:sample-mod:overview", tab.SectionKey);
                Assert.Equal("Пример мода", tab.Title);

                // 4. Содержимое вкладки и окна настроек создаётся без исключений.
                var page = runtime.CreateTabView(tab);
                Assert.NotNull(page);

                var settingsContent = runtime.CreateSettingsView("sample-mod", out var settingsError);
                Assert.Null(settingsError);
                Assert.NotNull(settingsContent);

                // 5. Смена темы доходит до мода.
                dark = false;
                runtime.NotifyThemeChanged();

                // 6. Вспомогательные окна и ModsView создаются без ошибок.
                var trustWindow = new ModTrustWindow(entry.Installed, hashChanged: false);
                Assert.False(trustWindow.Confirmed);
                trustWindow.Close();

                var settingsWindow = new ModSettingsWindow(entry.Installed.DisplayName, "1.0.0", settingsContent!);
                settingsWindow.Close();

                var view = new ModsView(runtime);
                Assert.NotNull(view);

                // 7. Отключение снимает вкладку и зовёт Shutdown.
                runtime.Disable("sample-mod");
                Assert.Empty(runtime.ActiveTabs);
                Assert.True(runtime.RestartRecommended);
                Assert.Contains(logs, l => l.Contains("остановлен", StringComparison.OrdinalIgnoreCase));

                runtime.ShutdownAll();
            });
        }
        finally
        {
            // SampleMod.dll остаётся загруженным в текущем процессе до завершения dotnet test,
            // поэтому временный архив и json чистим мягко.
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
}
