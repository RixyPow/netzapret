using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace NetZapret.Supervisor;

/// <summary>Запись о падении процесса из системного журнала Windows «Приложение».</summary>
public sealed record WindowsCrashEntry(
    DateTimeOffset Time,
    int EventId,
    string AppName,
    string? ModuleName,
    string? ExceptionCode,
    string? FaultOffset,
    string? Detail);

/// <summary>
/// Читает из журнала Windows «Приложение» (Application) недавние падения процессов
/// NetZapret (<c>EventID 1000</c> — Application Error и <c>EventID 1026</c> — .NET Runtime).
/// </summary>
/// <remarks>
/// <para>
/// При нативном сбое <c>winws2.exe</c> (например, «Unknown Hard Error» в отчёте NZ-669FE0)
/// сам движок в свой лог ничего не успевает написать. Журнал Windows хранит точный код
/// исключения (<c>0xC0000005</c>, <c>0xC0000374</c>), имя сбойного модуля и смещение.
/// </para>
/// <para>
/// Используется встроенный <c>wevtutil.exe</c> в режиме только чтения (прав администратора
/// для журнала Application не требует). Чужие программы отбрасываются — в отчёт попадают
/// только наши исполняемые файлы, без имени пользователя и компьютера.
/// </para>
/// </remarks>
public static class WindowsCrashLog
{
    private const int LookbackDays = 7;
    private const int MaxRawEvents = 80;
    private const int MaxEntries = 25;

    private static readonly HashSet<string> WatchedApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "winws2.exe",
        "sing-box.exe",
        "tg-ws-proxy.exe",
        "dnscrypt-proxy.exe",
        "NetZapret.exe",
        "nz.exe",
    };

    /// <summary>Снимает свежие падения процессов NetZapret за последние 7 дней и форматирует отчёт.</summary>
    public static string Collect()
    {
        if (!OperatingSystem.IsWindows())
            return "Журнал событий доступен только на Windows.";

        try
        {
            long lookbackMs = (long)TimeSpan.FromDays(LookbackDays).TotalMilliseconds;
            var query = $"*[System[(EventID=1000 or EventID=1026) and TimeCreated[timediff(@SystemTime) <= {lookbackMs}]]]";

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "wevtutil.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("qe");
            psi.ArgumentList.Add("Application");
            psi.ArgumentList.Add($"/q:{query}");
            psi.ArgumentList.Add("/f:xml");
            psi.ArgumentList.Add($"/c:{MaxRawEvents}");
            psi.ArgumentList.Add("/rd:true");

            using var proc = Process.Start(psi);
            if (proc is null)
                return "Не удалось запустить wevtutil.exe для чтения журнала событий.";

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(4000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                // Дожидаемся/наблюдаем потоки stdout/stderr, чтобы после Kill не остался UnobservedTaskException.
                try { Task.WhenAll(outTask, errTask).Wait(500); } catch { }
                _ = outTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _ = errTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return "Чтение журнала Windows «Приложение» превысило таймаут (4 с).";
            }

            var xml = outTask.GetAwaiter().GetResult();
            _ = errTask.GetAwaiter().GetResult();

            var entries = ParseXml(xml);
            return Format(entries);
        }
        catch (Exception ex)
        {
            return "Не удалось прочитать журнал Windows «Приложение»: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Разбирает XML-вывод <c>wevtutil qe ... /f:xml</c>, оставляя только процессы NetZapret.</summary>
    public static IReadOnlyList<WindowsCrashEntry> ParseXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return [];

        XDocument doc;
        try
        {
            // wevtutil /f:xml выдаёт последовательность <Event>…</Event> без корневого узла.
            doc = XDocument.Parse($"<Events>{xml}</Events>");
        }
        catch (Exception)
        {
            return [];
        }

        var result = new List<WindowsCrashEntry>();

        foreach (var ev in doc.Root?.Elements() ?? [])
        {
            if (!string.Equals(ev.Name.LocalName, "Event", StringComparison.OrdinalIgnoreCase))
                continue;

            var sys = ev.Elements().FirstOrDefault(e => e.Name.LocalName == "System");
            var dataNode = ev.Elements().FirstOrDefault(e => e.Name.LocalName == "EventData");
            if (sys is null || dataNode is null)
                continue;

            var eventIdStr = sys.Elements().FirstOrDefault(e => e.Name.LocalName == "EventID")?.Value;
            if (!int.TryParse(eventIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int eventId))
                continue;

            var timeStr = sys.Elements().FirstOrDefault(e => e.Name.LocalName == "TimeCreated")?.Attribute("SystemTime")?.Value;
            DateTimeOffset.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time);

            var dataItems = dataNode.Elements()
                .Where(e => e.Name.LocalName == "Data")
                .ToList();

            if (eventId == 1000)
            {
                var entry = ParseAppError1000(time, dataItems);
                if (entry is not null)
                    result.Add(entry);
            }
            else if (eventId == 1026)
            {
                var entry = ParseDotNet1026(time, dataItems);
                if (entry is not null)
                    result.Add(entry);
            }

            if (result.Count >= MaxEntries)
                break;
        }

        return result;
    }

    private static WindowsCrashEntry? ParseAppError1000(DateTimeOffset time, List<XElement> data)
    {
        string? Field(string name, int positionalIndex)
        {
            var named = data.FirstOrDefault(d => string.Equals(d.Attribute("Name")?.Value, name, StringComparison.OrdinalIgnoreCase))?.Value;
            if (!string.IsNullOrWhiteSpace(named))
                return named.Trim();

            return positionalIndex < data.Count && !string.IsNullOrWhiteSpace(data[positionalIndex].Value)
                ? data[positionalIndex].Value.Trim()
                : null;
        }

        var app = Field("AppName", 0);
        if (app is null || !WatchedApps.Contains(app))
            return null;

        var module = Field("ModuleName", 3);
        var code = Field("ExceptionCode", 6);
        var offset = Field("FaultingOffset", 7);

        if (code is not null && !code.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            code = "0x" + code;

        return new WindowsCrashEntry(time, 1000, app, module, code, offset, Detail: null);
    }

    private static WindowsCrashEntry? ParseDotNet1026(DateTimeOffset time, List<XElement> data)
    {
        var raw = string.Join('\n', data.Select(d => d.Value)).Trim();
        if (string.IsNullOrEmpty(raw))
            return null;

        string? matchedApp = null;
        foreach (var app in WatchedApps)
        {
            if (raw.Contains(app, StringComparison.OrdinalIgnoreCase))
            {
                matchedApp = app;
                break;
            }
        }

        if (matchedApp is null)
            return null;

        var firstLines = raw
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Take(3)
            .ToList();

        // Вычищаем секреты и %USERPROFILE% ДО обрезки на 260 символах, чтобы не разрезать URL/токен/имя пользователя пополам.
        var summary = SupportReport.Redact(string.Join(" | ", firstLines), []);
        if (summary.Length > 260)
            summary = summary[..260] + "…";

        return new WindowsCrashEntry(time, 1026, matchedApp, ModuleName: null, ExceptionCode: null, FaultOffset: null, Detail: summary);
    }

    /// <summary>Форматирует список сбоев для файла <c>crashes.txt</c>.</summary>
    public static string Format(IReadOnlyList<WindowsCrashEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Сбои процессов NetZapret в журнале Windows «Приложение» (последние {LookbackDays} дн.)");
        sb.AppendLine();

        if (entries.Count == 0)
        {
            sb.AppendLine("Записей о падениях процессов NetZapret не найдено.");
            return sb.ToString();
        }

        sb.AppendLine($"Найдено записей: {entries.Count}");
        sb.AppendLine();

        foreach (var e in entries)
        {
            var stamp = e.Time == default ? "время неизвестно" : e.Time.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss");
            if (e.EventId == 1000)
            {
                sb.Append($"- [{stamp}] {e.AppName} (EventID 1000)");
                if (!string.IsNullOrWhiteSpace(e.ExceptionCode))
                    sb.Append($" · код {e.ExceptionCode}");
                if (!string.IsNullOrWhiteSpace(e.ModuleName))
                    sb.Append($" · модуль {e.ModuleName}");
                if (!string.IsNullOrWhiteSpace(e.FaultOffset))
                    sb.Append($" · смещение {e.FaultOffset}");
                sb.AppendLine();
            }
            else
            {
                sb.Append($"- [{stamp}] {e.AppName} (.NET Runtime, EventID {e.EventId})");
                if (!string.IsNullOrWhiteSpace(e.Detail))
                    sb.Append($": {e.Detail}");
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }
}
