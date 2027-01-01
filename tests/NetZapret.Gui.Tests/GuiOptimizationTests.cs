using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using NetZapret.Core.Themes;
using NetZapret.Gui.Mods;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using Xunit;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Проверки исправлений интерфейса, найденных при аудите 02.12.
/// </summary>
public sealed class GuiOptimizationTests
{
    private sealed class AutomationProbeWindow : Window
    {
        protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void WindowAutomation_ShouldExpose_respects_setting_and_screen_reader(
        bool setting, bool screenReader, bool expected)
    {
        Assert.Equal(expected, WindowAutomation.ShouldExpose(setting, screenReader));
    }

    [Fact]
    public void WindowAutomation_PeerFor_hides_and_exposes_children_live_and_on_screen_reader()
    {
        var originalProbe = WindowAutomation.ScreenReaderProbe;
        var originalEnabled = WindowAutomation.Enabled;

        try
        {
            bool fakeScreenReader = false;
            WindowAutomation.ScreenReaderProbe = () => fakeScreenReader;

            Sta.Run(() =>
            {
                var window = new AutomationProbeWindow
                {
                    Width = 300,
                    Height = 200,
                    Left = -6000,
                    Top = 0,
                    ShowInTaskbar = false,
                    Content = new StackPanel
                    {
                        Children = { new Button { Content = "Кнопка" }, new TextBlock { Text = "Текст" } },
                    },
                };

                window.Show();

                try
                {
                    WindowAutomation.Apply(false);
                    var peer = UIElementAutomationPeer.CreatePeerForElement(window);
                    Assert.Empty(peer.GetChildren());

                    // Ручное включение настройки сразу сбрасывает кэш и отдаёт дочерние элементы без переоткрытия окна.
                    WindowAutomation.Apply(true);
                    Assert.NotEmpty(peer.GetChildren());

                    // Обратное выключение сразу скрывает дерево.
                    WindowAutomation.Apply(false);
                    Assert.Empty(peer.GetChildren());

                    // При активном экранном дикторе Windows дерево отдаётся автоматически даже при setting = false.
                    fakeScreenReader = true;
                    WindowAutomation.InvalidateScreenReaderCache();
                    peer.ResetChildrenCache();
                    Assert.NotEmpty(peer.GetChildren());
                }
                finally
                {
                    window.Hide();
                }
            });
        }
        finally
        {
            WindowAutomation.ScreenReaderProbe = originalProbe;
            WindowAutomation.Apply(originalEnabled);
        }
    }

    [Theory]
    [InlineData("свой рецепт fake + split", "свой рецепт fake + split")]
    [InlineData("секция #3 tcp 443", "#3 tcp 443")]
    [InlineData("секция: ни одна доменная не совпала", "ни одна по имени не совпала")]
    public void CheckView_FormatSectionDetail_does_not_corrupt_custom_recipe_text(string raw, string expected)
    {
        Assert.Equal(expected, CheckView.FormatSectionDetail(raw));
    }

    [Fact]
    public void SiteIcons_treats_zero_byte_disk_marker_as_known_miss()
    {
        var host = $"zero-marker-{Guid.NewGuid():N}.invalid";
        var folder = Path.Combine("runtime", "icons");
        var marker = Path.Combine(folder, host + ".ico");
        Directory.CreateDirectory(folder);

        try
        {
            File.WriteAllBytes(marker, []);

            Assert.Null(SiteIcons.Cached(host));
            Assert.True(SiteIcons.Known(host), "Пустой файл-заглушка (0 Б) обязан кэшироваться в памяти как Known.");
        }
        finally
        {
            try { File.Delete(marker); } catch { }
        }
    }

    [Fact]
    public void ColorRow_Swatch_is_frozen_and_cached()
    {
        var row = new ColorRow("accent", "Акцент", "тест", new ThemeColor(255, 0x3A, 0x86, 0xFF), null);

        var first = row.Swatch;
        var second = row.Swatch;

        Assert.True(first.IsFrozen);
        Assert.Same(first, second);
    }

    [Fact]
    public void HostsLine_Note_caches_cleaned_value()
    {
        var line = new HostsLine(new HostsRow
        {
            Line = 1,
            Name = "example.com",
            Address = "1.2.3.4",
            Enabled = true,
            Ours = true,
            Kind = HostsPinKind.Proxy,
            Note = "проверка nz:desync nz:via=comss",
        });

        Assert.Equal("проверка", line.Note);
        Assert.Same(line.Note, line.Note);
    }

    [Fact]
    public async Task ModRuntime_RescanAsync_replaces_entries_snapshot_without_mutating_previous_reference()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-opt-mods-" + Guid.NewGuid().ToString("N"));
        var modsDir = Path.Combine(temp, "mods");
        var statePath = Path.Combine(temp, "config", "mods.json");
        var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
        var staging = Path.Combine(temp, "runtime", "staging");
        var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");
        Directory.CreateDirectory(modsDir);

        try
        {
            var runtime = new ModRuntime(
                modsDirectory: modsDir,
                statePath: statePath,
                crashLockPath: lockPath,
                stagingRoot: staging,
                log: _ => { },
                stagedServicesPath: stagedServices);

            var before = runtime.Entries;
            Assert.Empty(before);

            var modFolder = Path.Combine(modsDir, "demo-content");
            Directory.CreateDirectory(modFolder);
            File.WriteAllText(Path.Combine(modFolder, "mod.json"), """
                {
                  "id": "demo-content",
                  "name": "Demo Content",
                  "version": "1.0.0",
                  "author": "Test",
                  "apiVersion": 1,
                  "description": "Тестовый контентный мод"
                }
                """);

            int changed = 0;
            runtime.Changed += () => changed++;

            await runtime.RescanAsync();

            // Прежняя ссылка на снимок не изменяется на месте (потокобезопасный снимок).
            Assert.Empty(before);
            Assert.Single(runtime.Entries);
            Assert.Equal("demo-content", runtime.Entries[0].Installed.Id);
            Assert.Equal(1, changed);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ModsView_renders_hidden_catalog_lazily_on_tab_switch()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-opt-modsview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            Sta.Run(() =>
            {
                var runtime = new ModRuntime(
                    modsDirectory: Path.Combine(temp, "mods"),
                    statePath: Path.Combine(temp, "config", "mods.json"),
                    crashLockPath: Path.Combine(temp, "runtime", "mods-loading.lock"),
                    stagingRoot: Path.Combine(temp, "runtime", "staging"),
                    log: _ => { },
                    stagedServicesPath: Path.Combine(temp, "runtime", "mods-services.json"));

                var view = new ModsView(runtime);

                // По умолчанию активны «Установленные»: скрытый каталог ещё не строился.
                Assert.True(view.InstalledTab.IsChecked);
                Assert.NotNull(view.InstalledList.ItemsSource);
                Assert.Null(view.CatalogList.ItemsSource);

                // При переключении на «Каталог» скрытая вкладка достраивается.
                view.CatalogTab.IsChecked = true;
                Assert.Equal(Visibility.Visible, view.CatalogPanel.Visibility);
                Assert.NotNull(view.CatalogList.ItemsSource);
            });
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HomePlacement_Feather_and_Ground_are_frozen_without_VisualBrush()
    {
        Sta.Run(() =>
        {
            var feather = HomePlacement.Feather(new Rect(10, 20, 300, 200));
            Assert.IsType<System.Windows.Media.ImageBrush>(feather);
            Assert.True(feather.IsFrozen);

            var ground = HomePlacement.Ground(null, new ThemeColor(255, 0x10, 0x14, 0x1C));
            Assert.True(ground.IsFrozen);
        });
    }

    [Fact]
    public void Themes_Load_does_not_upscale_smaller_wallpapers()
    {
        var file = Path.Combine(Path.GetTempPath(), $"nz-wall-{Guid.NewGuid():N}.png");
        try
        {
            Sta.Run(() =>
            {
                var wb = new System.Windows.Media.Imaging.WriteableBitmap(
                    320, 180, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(wb));
                using (var fs = File.Create(file))
                    encoder.Save(fs);

                var loaded = Themes.Load(file, decodeWidth: 2560);
                Assert.Equal(320, loaded.PixelWidth);
                Assert.Equal(180, loaded.PixelHeight);
                Assert.True(loaded.IsFrozen);
            });
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    [Fact]
    public void SiteIcons_FromMemory_does_not_read_disk()
    {
        var host = $"mem-only-{Guid.NewGuid():N}.invalid";
        var folder = Path.Combine("runtime", "icons");
        var marker = Path.Combine(folder, host + ".ico");
        Directory.CreateDirectory(folder);

        try
        {
            File.WriteAllBytes(marker, []);
            Assert.Null(SiteIcons.FromMemory(host));
            Assert.False(SiteIcons.Known(host));
        }
        finally
        {
            try { File.Delete(marker); } catch { }
        }
    }

    [Fact]
    public void ModsView_rows_notify_property_changed_in_place_for_download_progress()
    {
        var catalogRow = new CatalogModRow
        {
            Id = "demo",
            Name = "Demo",
            VersionText = "v1.0.0",
            MetaLine = "Test",
            Description = "",
            TrustLabel = "Одобрен",
            TrustBrush = System.Windows.Media.Brushes.Gray,
            ActionLabel = "Установить",
            ActionEnabled = true,
            IsAlreadyCurrent = false,
        };

        var catalogProps = new List<string?>();
        catalogRow.PropertyChanged += (_, e) => catalogProps.Add(e.PropertyName);

        catalogRow.ActionLabel = "Скачивание 42%…";
        catalogRow.ActionLabel = "Скачивание 42%…";
        Assert.Equal([nameof(CatalogModRow.ActionLabel)], catalogProps);

        var installedRow = new InstalledModRow
        {
            Id = "demo",
            Name = "Demo",
            VersionText = "v1.0.0",
            AuthorLine = "Test",
            Description = "",
            TrustLabel = "Одобрен",
            TrustBrush = System.Windows.Media.Brushes.Gray,
            StateLabel = "Включён",
            StateBrush = System.Windows.Media.Brushes.Gray,
            NoteBrush = System.Windows.Media.Brushes.Gray,
            Enabled = true,
            CanToggle = true,
            CanDelete = true,
            HasSettings = false,
            UpdateLabel = "Обновить до 1.1.0",
        };

        var installedProps = new List<string?>();
        installedRow.PropertyChanged += (_, e) => installedProps.Add(e.PropertyName);

        installedRow.UpdateLabel = "Скачивание 75%…";
        Assert.Contains(nameof(InstalledModRow.UpdateLabel), installedProps);
        Assert.Contains(nameof(InstalledModRow.UpdateShown), installedProps);
    }

    [Fact]
    public void Glass_ignores_borders_outside_Root_without_throwing()
    {
        Sta.Run(() =>
        {
            var prevRoot = Glass.Root;
            var prevImage = Glass.Image;
            var prevStretch = Glass.Stretch;

            var mainWindow = new Window
            {
                Width = 200,
                Height = 160,
                Left = -6000,
                Top = 0,
                ShowInTaskbar = false,
            };
            var rootGrid = new Grid();
            mainWindow.Content = rootGrid;

            var secondaryWindow = new Window
            {
                Width = 200,
                Height = 160,
                Left = -6000,
                Top = 200,
                ShowInTaskbar = false,
            };
            var foreignBorder = new Border { Width = 100, Height = 50 };
            Glass.SetIsOn(foreignBorder, true);
            secondaryWindow.Content = foreignBorder;

            try
            {
                var wb = new System.Windows.Media.Imaging.WriteableBitmap(
                    16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
                wb.Freeze();

                Glass.Root = rootGrid;
                Glass.Set(wb, System.Windows.Media.Stretch.UniformToFill);

                mainWindow.Show();
                secondaryWindow.Show();

                // Карточка во вторичном окне не является потомком Glass.Root —
                // кисть фона от главного окна на неё ставиться не должна.
                Assert.Null(foreignBorder.ReadLocalValue(Border.BackgroundProperty) as System.Windows.Media.ImageBrush);
            }
            finally
            {
                Glass.SetIsOn(foreignBorder, false);
                secondaryWindow.Hide();
                mainWindow.Hide();
                Glass.Root = prevRoot;
                Glass.Set(prevImage, prevStretch);
            }
        });
    }

    [Fact]
    public void TunnelConfig_MapModExits_disambiguates_tag_collisions_and_updates_preferred_tag()
    {
        var exit = new NetZapret.ModApi.ModTunnelExit
        {
            Tag = "molt",
            Name = "Molt Relay",
            Port = 10808,
            PreferByDefault = true,
            BypassProcessNames = ["molt.exe"],
            BypassHosts = ["https://relay.example.com/path", "203.0.113.10"],
        };

        var mapped = TunnelConfig.MapModExits([NetZapret.Gui.Mods.GuiEngineModBridge.ToEngineExit(exit)], takenTags: ["molt"]);

        Assert.Single(mapped.Servers);
        Assert.Equal("molt #2", mapped.Servers[0].Tag);
        Assert.Equal("molt #2", mapped.PreferredTag);
        Assert.Contains("relay.example.com", mapped.BypassDomains);
        Assert.Contains("203.0.113.10", mapped.BypassIps);
        Assert.Contains("molt.exe", mapped.BypassProcessNames);
    }

    [Fact]
    public void SupervisorHost_ReadSelectorDefault_returns_custom_default_and_ignores_auto_latency()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-opt-selector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var modPath = Path.Combine(dir, "mod.json");
            File.WriteAllText(modPath, """
                {
                  "outbounds": [
                    { "type": "selector", "tag": "auto", "outbounds": ["molt", "auto-latency"], "default": "molt" }
                  ]
                }
                """);
            Assert.Equal("molt", SupervisorHost.ReadSelectorDefault(modPath, "auto"));

            var autoPath = Path.Combine(dir, "auto.json");
            File.WriteAllText(autoPath, """
                {
                  "outbounds": [
                    { "type": "selector", "tag": "auto", "outbounds": ["auto-latency"], "default": "auto-latency" }
                  ]
                }
                """);
            Assert.Null(SupervisorHost.ReadSelectorDefault(autoPath, "auto"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ModProcessService_honors_ReadyTimeoutSeconds_and_rejects_unc_path()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-opt-modproc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var spec = new NetZapret.ModApi.ModProcessServiceSpec
            {
                Name = "transport",
                ExecutablePath = @"\\server\share\evil.exe",
                Arguments = null!,
                ReadyTimeoutSeconds = 25,
            };

            using var service = new ModProcessService("demo", dir, spec);
            Assert.Equal(TimeSpan.FromSeconds(25), service.ReadinessTimeout);
            Assert.NotNull(service.ValidatePrerequisites());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Emblem_TrayIco_contains_only_small_sizes_and_caches_bytes()
    {
        Sta.Run(() =>
        {
            var (top, band, bottom) = Emblem.Default;
            var trayA = Emblem.TrayIco(top, band, bottom);
            var trayB = Emblem.TrayIco(top, band, bottom);

            Assert.Same(trayA, trayB);

            var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(
                new MemoryStream(trayA),
                System.Windows.Media.Imaging.BitmapCreateOptions.None,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);

            Assert.Equal(Emblem.TrayIconSizes.OrderBy(s => s), decoder.Frames.Select(f => f.PixelWidth).OrderBy(s => s));
            Assert.DoesNotContain(256, decoder.Frames.Select(f => f.PixelWidth));
        });
    }

    [Fact]
    public void Palette_Light_and_Controls_static_resources_are_frozen()
    {
        Sta.Run(() =>
        {
            foreach (var uri in new[]
            {
                "pack://application:,,,/NetZapret;component/Theme/Palette.xaml",
                "pack://application:,,,/NetZapret;component/Theme/Light.xaml",
            })
            {
                var dict = new ResourceDictionary { Source = new Uri(uri, UriKind.Absolute) };
                foreach (var value in dict.Values)
                {
                    if (value is System.Windows.Media.SolidColorBrush brush)
                        Assert.True(brush.IsFrozen);
                    else if (value is System.Windows.Media.ScaleTransform scale)
                        Assert.True(scale.IsFrozen);
                }
            }

            var controls = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/NetZapret;component/Theme/Controls.xaml", UriKind.Absolute),
            };
            Assert.True(Assert.IsType<System.Windows.Media.DrawingImage>(controls["CloudflareLogo"]).IsFrozen);
            Assert.True(Assert.IsType<System.Windows.Media.DrawingImage>(controls["YouTubeLogo"]).IsFrozen);
        });
    }

    [Fact]
    public void IconGhost_uses_lean_template_without_MenuArrow_or_LeadGlyph()
    {
        Sta.Run(() =>
        {
            var button = new System.Windows.Controls.Button { Content = "\uE712" };
            button.SetResourceReference(FrameworkElement.StyleProperty, "IconGhost");
            button.ApplyTemplate();

            Assert.NotNull(button.Template.FindName("Shape", button));
            Assert.Null(button.Template.FindName("MenuArrow", button));
            Assert.Null(button.Template.FindName("LeadGlyph", button));
        });
    }

    [Fact]
    public void RouteCardTemplateSelector_and_targeted_icon_notifications_work()
    {
        Sta.Run(() =>
        {
            var singleTpl = new DataTemplate();
            var folderTpl = new DataTemplate();
            var programTpl = new DataTemplate();
            var selector = new RouteCardTemplateSelector
            {
                SingleRouteTemplate = singleTpl,
                FolderTemplate = folderTpl,
                ProgramFolderTemplate = programTpl,
            };

            var part = new PartRow
            {
                Key = "own|example.com",
                Title = "example.com",
                Detail = "1 домен",
                Mode = "напрямую",
                Color = System.Windows.Media.Brushes.Gray,
                Choice = 0,
                Applied = 0,
                CanRoute = true,
                CanPin = true,
                Letter = "E",
            };

            var single = new ServiceRow("example.com", [part]) { IsFolder = false };
            var folder = new ServiceRow("YouTube", [part]) { IsFolder = true };
            var program = new ServiceRow("Discord", [part]) { IsFolder = true, Program = "discord.exe" };

            Assert.Same(singleTpl, selector.SelectTemplate(single, new DependencyObject()));
            Assert.Same(folderTpl, selector.SelectTemplate(folder, new DependencyObject()));
            Assert.Same(programTpl, selector.SelectTemplate(program, new DependencyObject()));
            Assert.Same(part, single.FirstPart);

            var partProps = new List<string?>();
            part.PropertyChanged += (_, e) => partProps.Add(e.PropertyName);
            var bitmap = new System.Windows.Media.Imaging.WriteableBitmap(
                16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            bitmap.Freeze();
            part.Icon = bitmap;

            Assert.Equal([nameof(PartRow.Icon), nameof(PartRow.IconShown), nameof(PartRow.LetterShown)], partProps);

            var serviceProps = new List<string?>();
            folder.PropertyChanged += (_, e) => serviceProps.Add(e.PropertyName);
            folder.NotifyIconChanged();

            Assert.Equal([nameof(ServiceRow.Icon), nameof(ServiceRow.IconShown), nameof(ServiceRow.LetterShown)], serviceProps);
        });
    }

    [Fact]
    public void DoctorView_keeps_details_empty_until_expanded()
    {
        Sta.Run(() =>
        {
            var view = new DoctorView();
            view.Show([
                new NetZapret.Supervisor.DoctorSection("Сеть", [
                    new NetZapret.Supervisor.DoctorCheck("Всё хорошо", NetZapret.Supervisor.DoctorLevel.Ok),
                ]),
            ]);

            Assert.Null(view.Details.ItemsSource);
        });
    }

    [Fact]
    public void UpdateWindow_closing_immediately_cancels_cleanly()
    {
        Sta.Run(() =>
        {
            var release = new NetZapret.Core.Updates.ReleaseInfo
            {
                Version = "9.9.9",
                Tag = "v9.9.9",
                ArchiveUrl = "https://example.invalid/NetZapret-9.9.9.zip",
                ArchiveSize = 1_000_000,
                Notes = "Тест.",
            };

            var window = new UpdateWindow(release)
            {
                Left = -6000,
                Top = 0,
                ShowInTaskbar = false,
            };
            window.Show();
            window.Close();

            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        });
    }

    [Fact]
    public void Program_ClassifyHeadless_routes_headless_switches_without_touching_wpf_modes()
    {
        Assert.Equal(Program.HeadlessKind.Supervisor, Program.ClassifyHeadless(["--supervisor"]));
        Assert.Equal(Program.HeadlessKind.Supervisor, Program.ClassifyHeadless(["--supervisor", "--preset", "Universal V14"]));
        Assert.Equal(Program.HeadlessKind.Stop, Program.ClassifyHeadless(["--stop"]));
        Assert.Equal(Program.HeadlessKind.Quit, Program.ClassifyHeadless(["--quit"]));
        Assert.Equal(Program.HeadlessKind.None, Program.ClassifyHeadless(["--apply-update", "--stop"]));
        Assert.Equal(Program.HeadlessKind.None, Program.ClassifyHeadless(["--tray"]));
        Assert.Equal(Program.HeadlessKind.None, Program.ClassifyHeadless(["--start"]));
        Assert.Equal(Program.HeadlessKind.None, Program.ClassifyHeadless(["--unknown-flag"]));
        Assert.Equal(Program.HeadlessKind.None, Program.ClassifyHeadless([]));
    }

    [Fact]
    public void Program_Main_does_not_install_wpf_bridge_before_headless_routing()
    {
        var repo = FindRepoRoot();
        Assert.NotNull(repo);

        var programCs = File.ReadAllText(Path.Combine(repo!, "gui", "NetZapret.Gui", "Program.cs"));
        var mainStart = programCs.IndexOf("public static int Main(", StringComparison.Ordinal);
        var mainEnd = programCs.IndexOf("internal static HeadlessKind ClassifyHeadless(", StringComparison.Ordinal);
        Assert.True(mainStart >= 0 && mainEnd > mainStart);

        var mainBody = programCs[mainStart..mainEnd];
        // Безоконные --supervisor / --stop / --quit не должны вызывать полный GuiEngineModBridge.Install()
        // до ClassifyHeadless — иначе фоновый супервизор подтянет WPF-хуки и ~30–50 МБ ОЗУ.
        Assert.DoesNotContain("GuiEngineModBridge.Install(", mainBody, StringComparison.Ordinal);
        Assert.Contains("InstallHeadless()", programCs, StringComparison.Ordinal);
    }

    [Fact]
    public void HeadlessSupervisorModBridge_provides_session_without_wpf_hooks()
    {
        var bridge = NetZapret.Gui.Mods.HeadlessSupervisorModBridge.Instance;
        Assert.False(bridge.SafeMode);
        Assert.Empty(bridge.GetTunnelExits());
        Assert.Equal("{\"ok\":true}", bridge.ApplySingBoxHooks("{\"ok\":true}", NetZapret.Core.Rules.OperatingMode.Selective, dnsOnly: false));
        Assert.NotNull(bridge.CreateSupervisorSession());
    }

    [Fact]
    public void Themes_SuspendBackdropForTray_releases_images_and_restores_asynchronously()
    {
        Sta.Run(() =>
        {
            var prevTheme = Themes.Current;
            try
            {
                // Тема с картинкой и размытием: ищем любую встроенную тему с background.image в каталоге themes.
                var repo = FindRepoRoot();
                if (repo is null)
                    return;

                var oldCwd = Environment.CurrentDirectory;
                Environment.CurrentDirectory = repo;
                try
                {
                    var settings = new NetZapret.Core.AppSettings
                    {
                        Theme = "sloyka1",
                        ThemeBackgroundShown = true,
                        ThemeBlur = true,
                    };
                    var applied = Themes.Apply("sloyka1", settings);
                    if (!applied.Ok)
                        return;

                    var app = Application.Current!;
                    Assert.IsType<System.Windows.Media.ImageBrush>(app.Resources["BackdropImage"]);

                    Assert.True(Themes.SuspendBackdropForTray());
                    Assert.Same(System.Windows.Media.Brushes.Transparent, app.Resources["BackdropImage"]);
                    Assert.Null(app.Resources["GlassImage"]);

                    // Повторный вызов до восстановления ничего не делает.
                    Assert.False(Themes.SuspendBackdropForTray());

                    // Догрузка при следующем открытии окна возвращает фон и стекло.
                    var restoreTask = Themes.EnsurePendingBackdropLoadedAsync(app.Dispatcher);
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    _ = restoreTask.ContinueWith(_ => frame.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    restoreTask.GetAwaiter().GetResult();

                    Assert.IsType<System.Windows.Media.ImageBrush>(app.Resources["BackdropImage"]);
                }
                finally
                {
                    Themes.ApplyBuiltIn();
                    Environment.CurrentDirectory = oldCwd;
                }
            }
            finally
            {
                _ = prevTheme;
            }
        });
    }

    [Fact]
    public void StatusView_file_stamp_cache_reuses_old_files_and_bypasses_fresh_writes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-status-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "netzapret.json");

        try
        {
            StatusView.ClearReadCaches();

            // Выполняем первичное сохранение через Load->Save, чтобы одноразовые миграции
            // не перезаписывали файл на первом чтении в тесте кэша.
            var migrated = NetZapret.Core.AppSettings.Load(path);
            (migrated with { ExitCheckSeconds = 45 }).Save(path);
            // Делаем файл старше 2-секундного окна свежести -> должен закэшироваться и вернуться по ссылке.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-10));

            var read1 = StatusView.LoadSettingsCached(path);
            var read2 = StatusView.LoadSettingsCached(path);
            Assert.Equal(45, read1.ExitCheckSeconds);
            Assert.Same(read1, read2);

            // Свежая перезапись (< 2 с) обязана пробивать кэш немедленно.
            (migrated with { ExitCheckSeconds = 90 }).Save(path);
            var read3 = StatusView.LoadSettingsCached(path);
            Assert.Equal(90, read3.ExitCheckSeconds);
            Assert.NotSame(read2, read3);
        }
        finally
        {
            StatusView.ClearReadCaches();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UiStallWatch_NotifyWindowVisible_is_safe_before_start()
    {
        UiStallWatch.NotifyWindowVisible();
    }

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "themes"))
                && File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
            {
                return dir.FullName;
            }
        }

        return null;
    }
}
