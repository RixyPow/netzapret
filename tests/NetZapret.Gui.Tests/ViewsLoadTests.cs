using System.Windows.Controls;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Каждый раздел окна создаётся без исключения.
/// </summary>
/// <remarks>
/// <para>
/// Самый дешёвый из тестов на окно и самый доходный. Разметка разбирается
/// не компилятором, а в мгновение создания: опечатка в имени кисти, ссылка
/// на несуществующий стиль, сломанная привязка к ресурсу — всё это проходит
/// сборку молча и роняет вкладку у человека.
/// </para>
/// <para>
/// Перечислены все разделы поимённо, а не собраны обходом сборки. Обход
/// выглядел бы умнее и молчал бы ровно о том, ради чего тест заведён:
/// забытый в списке раздел виден сразу, а необойдённый — никогда.
/// </para>
/// </remarks>
public sealed class ViewsLoadTests
{
    public static TheoryData<string, Func<UserControl>> Views => new()
    {
        { "Состояние", () => new StatusView() },
        { "Состояние подробно", () => new StatusView(advanced: true) },
        { "Маршруты", () => new RoutesView() },
        { "TG Proxy", () => new TgProxyView() },
        { "Проверка", () => new CheckView() },
        { "Десинк", () => new DesyncView() },
        { "Файл hosts", () => new HostsView() },
        { "VPN", () => new VpnView() },
        { "DNS", () => new DnsView() },
        { "Замер скорости", () => new SpeedView() },
        { "Журнал", () => new LogView() },
        { "Диагностика", () => new DoctorView() },
        { "Наблюдение", () => new WatchView() },
        { "Оформление", () => new AppearanceView() },
        { "Моды", () => new ModsView() },
        { "Ещё", () => new MoreView() },
        { "Первый запуск", () => new OnboardingView() },
    };

    /// <param name="name">
    /// Только ради сообщения об ошибке: без него падение называет лямбду,
    /// и до вкладки приходится доходить перебором.
    /// </param>
    [Theory]
    [MemberData(nameof(Views))]
    public void A_view_is_created_without_throwing(string name, Func<UserControl> make)
    {
        _ = name;

        Sta.Run(() => Assert.NotNull(make()));
    }

    /// <summary>И само окно тоже.</summary>
    /// <remarks>
    /// Отдельно от разделов: окно держит трей, единственный экземпляр
    /// и переключение вкладок, и падало оно самостоятельно — на шрифте
    /// с эмодзи-флагами, когда <c>InvariantGlobalization</c> ещё не был
    /// отменён для этого проекта.
    /// </remarks>
    /// <summary>Журнал — с 07.10 отдельным окном из «Диагностики», а не разделом.</summary>
    [Fact]
    public void The_log_window_is_created_without_throwing()
    {
        Sta.Run(() =>
        {
            var window = new LogWindow();
            Assert.NotNull(window.Log);
            Assert.Equal(13, window.Log.Source.Items.Count);
            window.Close();
        });
    }

    [Fact]
    public void LogView_maps_all_sources_and_matches_russian_and_english_error_lines()
    {
        Assert.EndsWith("sing-box.log", LogView.SourcePath(0));
        Assert.EndsWith("winws2.log", LogView.SourcePath(1));
        Assert.EndsWith("supervisor.log", LogView.SourcePath(2));
        Assert.EndsWith("gui.log", LogView.SourcePath(3));
        Assert.EndsWith("site-fix.log", LogView.SourcePath(4));
        Assert.Null(LogView.SourcePath(5)); // виртуальная живая сводка DNS
        Assert.EndsWith("winws2-optimizer.txt", LogView.SourcePath(6));
        Assert.EndsWith("pin-refresh.log", LogView.SourcePath(7));
        Assert.EndsWith("youtube-tune.log", LogView.SourcePath(8));
        Assert.EndsWith("discord-tune.log", LogView.SourcePath(9));
        Assert.EndsWith("tg-ws-proxy.log", LogView.SourcePath(10));
        Assert.EndsWith("dnscrypt-proxy.log", LogView.SourcePath(11));
        Assert.EndsWith("update.log", LogView.SourcePath(12));

        Assert.True(LogView.IsErrorLine("ERROR dial tcp failed"));
        Assert.True(LogView.IsErrorLine("[12:00:00] DNS: ошибка чтения конфига"));
        Assert.True(LogView.IsErrorLine("  [нет] другой DNS: проверено 2 — ни один не открыл"));
        Assert.True(LogView.IsErrorLine("Предупреждение: пресет ссылается на 1 отсутствующий файл"));
        Assert.True(LogView.IsErrorLine("код ошибки: NZ-FW-BLOCKED"));
        Assert.False(LogView.IsErrorLine("[12:00:00] DNS: Split-DNS; singbox.json 42.1 КБ за 12 мс"));
    }

    [Fact]
    public void The_window_itself_is_created_without_throwing()
    {
        Sta.Run(() => Assert.NotNull(new MainWindow()));
    }

    [Fact]
    public void TgProxyView_exposes_all_cf_tls_modes()
    {
        Sta.Run(() =>
        {
            var view = new TgProxyView();
            var combo = Assert.IsType<ComboBox>(view.FindName("CfTlsChoice"));
            var tags = combo.Items.OfType<ComboBoxItem>().Select(i => i.Tag as string).ToList();

            Assert.Equal(["Tls", "HttpFallback", "NoTls"], tags);
        });
    }
}
