using System.Diagnostics;
using System.IO;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>
/// Автозапуск при входе в Windows — одно на «Ещё» и подробную «Главную».
/// </summary>
/// <remarks>
/// С 11.11 выключатель стоит в двух местах (в «Ещё» всегда, на «Главной» —
/// в подробном виде), и логика у них одна: что ответил планировщик, не
/// устарела ли задача, завести или убрать. Прежде она жила в разделе
/// «Главная» целиком.
/// </remarks>
internal static class Autostart
{
    private static readonly object KnownLock = new();
    private static (bool Installed, bool Stale)? _known;

    /// <summary>Что планировщик ответил в прошлый раз — на время работы окна.</summary>
    public static (bool Installed, bool Stale)? Known
    {
        get { lock (KnownLock) return _known; }
        private set { lock (KnownLock) _known = value; }
    }

    /// <summary>Пока ответа нет — показывается это.</summary>
    public const string Asking = "Задача планировщика: проверяю…";

    /// <summary>Задача осталась от версии до 0.5.0 и запускает консольную программу, которой больше нет.</summary>
    public const string StaleText = "Задача устарела — выключите и включите снова.";

    /// <summary>
    /// Спрашивает планировщик в фоне.
    /// </summary>
    /// <remarks>
    /// Замер 28.09: два запуска schtasks — «заведена ли» и «не устарела ли» —
    /// 73–91 мс на главном потоке при каждом открытии раздела.
    /// </remarks>
    public static async Task<(bool Installed, bool Stale)> QueryAsync()
    {
        var fresh = await Task.Run(() =>
        {
            bool installed = AutostartTask.IsInstalled(AutostartTask.DefaultTaskName);
            return (Installed: installed, Stale: installed && IsStale());
        });

        Known = fresh;
        return fresh;
    }

    /// <summary>
    /// Что поднимется при входе — режим, выбранный на «Главной»; своего выбора
    /// у автозапуска нет намеренно.
    /// </summary>
    /// <param name="atLogon">«При входе в Windows» в начале — где этого не сказал заголовок.</param>
    public static string Raises(AppSettings settings, bool atLogon)
    {
        var said = WorkModes.Of(settings.Engines) is { } raised
            ? $"поднимется режим «{WorkModes.Name(raised)}»."
            : "ничего не поднимется: режим не выбран.";

        return atLogon ? "При входе в Windows " + said : char.ToUpperInvariant(said[0]) + said[1..];
    }

    /// <summary>
    /// Заводит задачу, если её нет, иначе убирает.
    /// </summary>
    /// <returns>Почему не вышло; <c>null</c> — вышло.</returns>
    /// <remarks>
    /// Задача поднимает эту же программу в трей, а движки та заводит сама —
    /// теми же ключами, что и кнопка «Запустить». Ответ планировщика после
    /// этого устарел и спрашивается заново.
    /// </remarks>
    public static string? Toggle()
    {
        Known = null;

        var exe = Environment.ProcessPath;

        if (exe is null)
            return "Не удалось определить путь к программе — задача не заведена.";

        try
        {
            if (AutostartTask.IsInstalled(AutostartTask.DefaultTaskName))
            {
                var (removed, output) = AutostartTask.Remove(AutostartTask.DefaultTaskName);
                return removed ? null : "Не удалось убрать автозапуск: " + output;
            }

            return Install(exe);
        }
        catch (Exception ex)
        {
            return "Планировщик отказал: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Ставит автозапуск таким, как выбрано: заводит задачу или убирает её.
    /// </summary>
    /// <returns>Почему не вышло; <c>null</c> — стало как выбрано.</returns>
    /// <remarks>
    /// Для мастера первого запуска (решение владельца 12.11: автозапуск выбирает
    /// человек там). schtasks — десятки миллисекунд: звать не из потока окна.
    /// </remarks>
    public static string? Set(bool on)
    {
        if (on)
            return TurnOn();

        Known = null;

        try
        {
            if (!AutostartTask.IsInstalled(AutostartTask.DefaultTaskName))
                return null;

            var (removed, output) = AutostartTask.Remove(AutostartTask.DefaultTaskName);
            return removed ? null : "Не удалось убрать автозапуск: " + output;
        }
        catch (Exception ex)
        {
            return "Планировщик отказал: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Заводит задачу, если её ещё нет; заведённую не трогает.
    /// </summary>
    /// <returns>Почему не вышло; <c>null</c> — задача есть.</returns>
    public static string? TurnOn()
    {
        Known = null;

        var exe = Environment.ProcessPath;

        if (exe is null)
            return "Не удалось определить путь к программе — задача не заведена.";

        try
        {
            return AutostartTask.IsInstalled(AutostartTask.DefaultTaskName) ? null : Install(exe);
        }
        catch (Exception ex)
        {
            return "Планировщик отказал: " + ex.GetBaseException().Message;
        }
    }

    private static string? Install(string exe)
    {
        var (ok, output) = AutostartTask.Install(new AutostartOptions
        {
            TaskName = AutostartTask.DefaultTaskName,
            ExecutablePath = exe,
            Arguments = TrayIcon.Switch,
            WorkingDirectory = Path.GetFullPath("."),
            // SID, а не имя: см. AutostartTask.CurrentUserId.
            UserId = AutostartTask.CurrentUserId(),
        });

        return ok ? null : "Не удалось завести автозапуск: " + output;
    }

    /// <summary>
    /// Запускает ли задача не ту программу.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Задача переживает обновление, а её команда — нет: она записана внутрь
    /// задачи целиком, путём и ключами. До 0.5.0 автозапуск поднимал
    /// netzapret.exe, которого в поставке уже нет, и «заведена» при мёртвой
    /// команде — худший из возможных ответов.
    /// </para>
    /// <para>
    /// Сверяется имя файла, а не путь целиком, и не ключи: путь может
    /// содержать кириллицу, а schtasks при перенаправлении отвечает
    /// однобайтовой OEM — имя же латинское и переживает любую из них.
    /// </para>
    /// </remarks>
    private static bool IsStale()
    {
        try
        {
            // Кодировка OEM системы, чтобы кириллица в пути к папке программы декодировалась
            // корректно и IsStale замечал переезд программы в другую папку.
            System.Text.Encoding? oem = null;
            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                int cp = System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
                oem = System.Text.Encoding.GetEncoding(cp > 0 ? cp : 866);
            }
            catch (Exception)
            {
            }

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                ArgumentList = { "/query", "/tn", AutostartTask.DefaultTaskName, "/xml" },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = oem,
                StandardErrorEncoding = oem,
            });

            if (process is null)
                return false;

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception) { }
                return false;
            }

            Task.WaitAll([stdoutTask, stderrTask], 2_000);
            var xml = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;

            if (xml.Length == 0 || Environment.ProcessPath is not { Length: > 0 } currentExe)
                return false;

            var match = System.Text.RegularExpressions.Regex.Match(
                xml,
                @"<Command>\s*(.+?)\s*</Command>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

            if (match.Success)
            {
                var cmd = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value).Trim().Trim('"');
                if (!string.IsNullOrEmpty(cmd) && !cmd.Contains('?'))
                {
                    try
                    {
                        return !string.Equals(
                            Path.GetFullPath(cmd),
                            Path.GetFullPath(currentExe),
                            StringComparison.OrdinalIgnoreCase);
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            return Path.GetFileName(currentExe) is { Length: > 0 } name
                && !xml.Contains(name, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // Не прочиталось — молчим: пугать задачей, о которой ничего не выяснили, хуже.
            return false;
        }
    }
}
