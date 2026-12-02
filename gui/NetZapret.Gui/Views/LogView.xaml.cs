using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace NetZapret.Gui.Views;

/// <summary>
/// Журналы движков.
/// </summary>
/// <remarks>
/// <para>
/// Не свалка, а источник. Именно журнал sing-box ответил на вопрос, который
/// мы разбирали неделю: имя он разобрал верно — значит рукопожатие дошло
/// целым и десинк его не портил, — а выход, через который шло, оказался
/// не тем, что назван в шапке отчёта.
/// </para>
/// <para>
/// Читается хвост: журнал вырастает до мегабайтов за сутки, а занимает нас
/// то, что было сейчас.
/// </para>
/// </remarks>
public partial class LogView : UserControl
{
    /// <summary>Сколько последних строк показывать.</summary>
    private const int Tail = 600;

    private static readonly Regex AnsiEscape = new(@"\x1B\[[0-9;]*m", RegexOptions.Compiled);

    private bool _errorsOnly;
    private int _reloadGen;

    public LogView()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            LogsSwitch.IsChecked = Core.AppSettings.Load(Core.AppSettings.DefaultPath).LogsEnabled;
            Reload();
        };

        Unloaded += (_, _) => _reloadGen++;
    }

    /// <summary>«Вести журнал» — записать и предложить перезапуск: движки читают её при запуске.</summary>
    private void OnLogsSwitch(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = Core.AppSettings.Load(Core.AppSettings.DefaultPath);
            var next = settings with { LogsEnabled = LogsSwitch.IsChecked == true };

            next.Save(Core.AppSettings.DefaultPath);
            this.Offer(next.LogsEnabled ? "Журнал включён" : "Журнал выключен");
        }
        catch (Exception ex)
        {
            LogsSwitch.IsChecked = !LogsSwitch.IsChecked;
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    private static string Path(int source) => source switch
    {
        0 => System.IO.Path.Combine("runtime", "sing-box.log"),
        1 => System.IO.Path.Combine("runtime", "winws2.log"),
        2 => System.IO.Path.Combine("runtime", "supervisor.log"),
        _ => System.IO.Path.Combine("logs", "gui.log"),
    };

    private async void Reload()
    {
        int gen = ++_reloadGen;
        var path = Path(Source.SelectedIndex);
        bool errorsOnly = _errorsOnly;

        try
        {
            var result = await Task.Run<(bool Exists, string Content, int Lines, double SizeKb)>(() =>
            {
                if (!File.Exists(path))
                    return (false, string.Empty, 0, 0);

                var raw = ReadTail(path, Tail);
                var lines = raw.Select(Strip);

                if (errorsOnly)
                {
                    lines = lines.Where(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("WARN", StringComparison.OrdinalIgnoreCase));
                }

                var shown = lines.ToList();
                var size = new FileInfo(path).Length / 1024.0;
                return (true, string.Join('\n', shown), shown.Count, size);
            });

            if (gen != _reloadGen || !IsLoaded)
                return;

            if (!result.Exists)
            {
                Text.Text = string.Empty;
                Status.Text = $"Журнала нет: {path}. Он появится, когда движок запустится.";
                return;
            }

            Text.Text = result.Content;
            Status.Text = $"{path} — {result.SizeKb:N0} КБ, показаны последние {result.Lines} строк"
                + (errorsOnly ? " с ошибками." : ".");

            // Вниз, к свежему: журнал читают ради последнего, а не первого.
            Scroller.ScrollToBottom();
        }
        catch (Exception ex)
        {
            if (gen == _reloadGen && IsLoaded)
                Status.Text = "Журнал не читается: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Последние строки файла, который движок держит открытым.
    /// </summary>
    /// <remarks>
    /// Общий доступ обязателен: без него чтение отказывало бы всегда — то есть
    /// ровно тогда, когда журнал и нужен, при работающем движке. Для больших
    /// файлов читаем с конца, расширяя окно при необходимости, чтобы не
    /// сканировать десятки мегабайт от начала.
    /// </remarks>
    private static string[] ReadTail(string path, int count)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long length = stream.Length;

        if (length == 0 || count <= 0)
            return [];

        long window = Math.Min(length, 256 * 1024);

        while (true)
        {
            long start = Math.Max(0, length - window);
            stream.Seek(start, SeekOrigin.Begin);

            using var reader = new StreamReader(stream, leaveOpen: true);

            // Если встали не с начала файла, первая строка может быть оборвана посередине.
            if (start > 0)
                _ = reader.ReadLine();

            var ring = new string[count];
            int written = 0;

            while (reader.ReadLine() is { } line)
                ring[written++ % count] = line;

            if (written >= count || start == 0)
            {
                if (written <= count)
                    return ring[..written];

                var ordered = new string[count];
                for (int i = 0; i < count; i++)
                    ordered[i] = ring[(written + i) % count];
                return ordered;
            }

            window = Math.Min(length, window * 2);
        }
    }

    /// <summary>
    /// Снимает управляющие последовательности цвета.
    /// </summary>
    /// <remarks>
    /// Движок красит вывод даже при записи в файл, и без очистки строка
    /// приходит с ESC[31m посреди слова.
    /// </remarks>
    private static string Strip(string line) =>
        AnsiEscape.Replace(line, string.Empty);

    private void OnReload(object sender, RoutedEventArgs e) => Reload();

    private void OnSource(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            Reload();
    }

    private void OnErrors(object sender, RoutedEventArgs e)
    {
        _errorsOnly = !_errorsOnly;
        ErrorsButton.Content = _errorsOnly ? "Все строки" : "Только ошибки";

        Reload();
    }
}
