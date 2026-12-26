using System.Windows;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// «Главная» в двух видах (11.11): переключение перестраивает раздел сразу.
/// </summary>
/// <remarks>
/// Раздел один на оба вида — части прячутся и показываются (ApplyView). Тест
/// сторожит, что переключение туда и обратно ставит каждую часть на место,
/// а не оставляет её от прежнего вида.
/// </remarks>
public sealed class HomeViewTests
{
    /// <summary>Части подробного вида; в простом их нет.</summary>
    private static readonly string[] AdvancedOnly = ["Actions", "AutostartCard", "ParamsCard", "FooterStatePanel", "ModeSegments", "PresetCaption"];

    /// <summary>Части простого вида (макет владельца, 11.11); в подробном их нет.</summary>
    private static readonly string[] SimpleOnly = ["SiteCard", "ModeTiles", "ReportButton"];

    [Fact]
    public void Switching_the_view_shows_and_hides_the_advanced_parts()
    {
        Sta.Run(() =>
        {
            var view = new StatusView(advanced: false) { Width = 1300, Height = 794 };
            var window = new Window
            {
                SizeToContent = SizeToContent.WidthAndHeight,
                Left = -4000, Top = 0, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize, Content = view,
            };

            window.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

            var settings = new AppSettings();

            Check(view, advanced: false);

            // Внутри операции диспетчера, как щелчок в окне: ApplyView спрашивает
            // планировщик через await, и без контекста продолжение ушло бы в пул.
            Dispatcher.CurrentDispatcher.Invoke(() => view.ApplyView(true, settings));
            Check(view, advanced: true);

            Dispatcher.CurrentDispatcher.Invoke(() => view.ApplyView(false, settings));
            Check(view, advanced: false);

            // Закрыть нельзя: закрытие последнего окна гасит общее приложение тестов.
            window.Hide();
        });
    }

    private static void Check(StatusView view, bool advanced)
    {
        foreach (var name in AdvancedOnly)
        {
            var part = (FrameworkElement)view.FindName(name);
            Assert.True(part.Visibility == (advanced ? Visibility.Visible : Visibility.Collapsed),
                $"{name} в {(advanced ? "подробном" : "простом")} виде: {part.Visibility}");
        }

        foreach (var name in SimpleOnly)
        {
            var part = (FrameworkElement)view.FindName(name);
            Assert.True(part.Visibility == (advanced ? Visibility.Collapsed : Visibility.Visible),
                $"{name} в {(advanced ? "подробном" : "простом")} виде: {part.Visibility}");
        }

        // Карточка состояния — по высоте окна, не по содержимому (12.11: растянутая скакала); здесь 794 — развёрнутое.
        Assert.Equal(advanced ? 128 : StatusView.StateTall, ((FrameworkElement)view.FindName("StateGrid")).Height);

        // Ссылки в шапке — в обоих видах (вернули в простой 11.11).
        Assert.Equal(Visibility.Visible, ((FrameworkElement)view.FindName("HeaderLinks")).Visibility);

        // «Сервер» простого вида — по режиму (без выхода туннеля его нет);
        // в подробном его место у параметров подключения, и его нет всегда.
        if (advanced)
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)view.FindName("ServerCard")).Visibility);

        Assert.Equal(advanced, ((System.Windows.Controls.RadioButton)view.FindName("ViewAdvanced")).IsChecked);
    }

    [Fact]
    public void Hero_controls_have_three_buttons_and_mode_aware_service_menu()
    {
        Sta.Run(() =>
        {
            var view = new StatusView(advanced: false) { Width = 1000, Height = 700 };

            var restart = (System.Windows.Controls.Button)view.FindName("RestartButton");
            var menuBtn = (System.Windows.Controls.Button)view.FindName("EngineMenuButton");

            Assert.Equal(46, restart.Width);
            Assert.Equal(46, restart.Height);
            Assert.Equal(46, menuBtn.Width);
            Assert.Equal(46, menuBtn.Height);
            Assert.Equal("Перезапустить движки", restart.ToolTip);

            // Кнопка перезапуска доступна только при работающих движках и не в процессе перезапуска.
            view.UpdateRestartButton(running: false, busy: false);
            Assert.False(restart.IsEnabled);

            view.UpdateRestartButton(running: true, busy: false);
            Assert.True(restart.IsEnabled);

            view.UpdateRestartButton(running: true, busy: true);
            Assert.False(restart.IsEnabled);

            // Простой режим: журнал, папка настроек, разделитель и два выхода.
            var simpleMenu = view.BuildEngineMenu();
            Assert.Equal(System.Windows.Controls.Primitives.PlacementMode.Bottom, simpleMenu.Placement);
            Assert.Equal(4, simpleMenu.VerticalOffset);

            Assert.Equal(5, simpleMenu.Items.Count);
            Assert.Equal("Открыть журнал", ((System.Windows.Controls.MenuItem)simpleMenu.Items[0]).Header);
            Assert.Equal("Открыть папку настроек", ((System.Windows.Controls.MenuItem)simpleMenu.Items[1]).Header);
            Assert.IsType<System.Windows.Controls.Separator>(simpleMenu.Items[2]);
            Assert.Equal("Выйти, движки остаются работать", ((System.Windows.Controls.MenuItem)simpleMenu.Items[3]).Header);
            Assert.Equal("Выйти и остановить движки", ((System.Windows.Controls.MenuItem)simpleMenu.Items[4]).Header);

            // Продвинутый режим: без дублей журнала/папки настроек и без верхнего разделителя.
            var advView = new StatusView(advanced: true) { Width = 1000, Height = 700 };
            var advMenu = advView.BuildEngineMenu();
            Assert.Equal(2, advMenu.Items.Count);
            Assert.Equal("Выйти, движки остаются работать", ((System.Windows.Controls.MenuItem)advMenu.Items[0]).Header);
            Assert.Equal("Выйти и остановить движки", ((System.Windows.Controls.MenuItem)advMenu.Items[1]).Header);
        });
    }
}
