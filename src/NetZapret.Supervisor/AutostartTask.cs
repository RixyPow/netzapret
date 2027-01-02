using System.Diagnostics;
using System.Security;
using System.Text;

namespace NetZapret.Supervisor;

public sealed class AutostartOptions
{
    public string TaskName { get; init; } = AutostartTask.DefaultTaskName;

    /// <summary>Полный путь к netzapret.exe.</summary>
    public required string ExecutablePath { get; init; }

    /// <summary>Аргументы запуска — обычно строка команды <c>start</c>.</summary>
    public required string Arguments { get; init; }

    /// <summary>
    /// Рабочий каталог. Важен: пути конфигов в аргументах относительные,
    /// а задача иначе стартует в system32.
    /// </summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Учётная запись, под которой запускать.</summary>
    public required string UserId { get; init; }
}

/// <summary>
/// Автозапуск через планировщик заданий Windows.
/// </summary>
/// <remarks>
/// <para>
/// Планировщик, а не служба Windows. Нам нужны права администратора для TUN
/// и WinDivert; задача с наивысшими привилегиями поднимается при входе
/// и не показывает запрос UAC. Служба дала бы старт до входа в систему,
/// но потребовала бы переписать консольное приложение под сервисную модель
/// вместе с логами и остановкой — цена несопоставима с выигрышем.
/// </para>
/// <para>
/// Установка и удаление меняют состояние системы и требуют прав
/// администратора, поэтому выполняются только по явной команде пользователя.
/// </para>
/// </remarks>
public static class AutostartTask
{
    public const string DefaultTaskName = "NetZapret";

    private static readonly Encoding? OemEncoding = ResolveOemEncoding();

    /// <summary>
    /// Кодировка ответов планировщика.
    /// </summary>
    /// <remarks>
    /// schtasks отвечает в кодировке OEM. В .NET Core устаревших кодовых
    /// страниц нет без явной регистрации поставщика, а без них обращение
    /// падает с NotSupportedException. Если регистрация почему-то не удалась,
    /// возвращается <c>null</c> — тогда используется кодировка по умолчанию,
    /// сообщения будут нечитаемы, но код возврата останется верным.
    /// </remarks>
    private static Encoding? ResolveOemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            int cp = Console.OutputEncoding.CodePage == 65001
                ? System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage
                : Console.OutputEncoding.CodePage;
            return Encoding.GetEncoding(cp > 0 ? cp : 866);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Строит XML описания задачи.
    /// </summary>
    /// <remarks>
    /// Через XML, а не через ключи <c>schtasks /create</c>: только так задаются
    /// неограниченное время выполнения и работа от батареи. По умолчанию
    /// планировщик убивает задачу через трое суток и не запускает её на
    /// ноутбуке без питания — для постоянно работающего десинка и то и другое
    /// неприемлемо.
    /// </remarks>
    /// <summary>
    /// Кем запускать задачу: SID текущего пользователя, а не имя.
    /// </summary>
    /// <remarks>
    /// Голое имя (Environment.UserName) планировщик не всегда сопоставляет
    /// с учётной записью: 29.09 у пользователя «kirihomu» — «ERROR: The parameter
    /// is incorrect. (10,26):UserId», строка UserId триггера входа. Так бывает,
    /// когда имя компьютера совпадает с именем пользователя, или у учётной
    /// записи Microsoft. SID однозначен — так пишет пользователя сама Windows
    /// в выгруженных задачах.
    /// </remarks>
    public static string CurrentUserId()
    {
        // WindowsIdentity и SID есть только на Windows; на других ОС возвращаем имя пользователя.
        if (!OperatingSystem.IsWindows())
            return Environment.UserName;

        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? Environment.UserName;
    }

    public static string BuildXml(AutostartOptions options)
    {
        var command = SecurityElement.Escape(options.ExecutablePath);
        var arguments = SecurityElement.Escape(options.Arguments);
        var workingDirectory = SecurityElement.Escape(options.WorkingDirectory);
        var userId = SecurityElement.Escape(options.UserId);

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>NetZapret: десинк и VPN под общим присмотром</Description>
                <URI>\{SecurityElement.Escape(options.TaskName)}</URI>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{userId}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{userId}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>true</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>{arguments}</Arguments>
                  <WorkingDirectory>{workingDirectory}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    /// <summary>Регистрирует задачу. Требует прав администратора.</summary>
    public static (bool Ok, string Output) Install(AutostartOptions options)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "автозапуск через планировщик заданий доступен только на Windows");

        var xmlPath = Path.Combine(Path.GetTempPath(), $"netzapret-task-{Guid.NewGuid():N}.xml");

        try
        {
            // Планировщик принимает описание только в UTF-16.
            File.WriteAllText(xmlPath, BuildXml(options), new UnicodeEncoding(false, true));

            return RunSchtasks("/create", "/tn", options.TaskName, "/xml", xmlPath, "/f");
        }
        finally
        {
            try
            {
                File.Delete(xmlPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Временный файл; неудача удаления ни на что не влияет.
            }
        }
    }

    public static (bool Ok, string Output) Remove(string taskName) =>
        OperatingSystem.IsWindows()
            ? RunSchtasks("/delete", "/tn", taskName, "/f")
            : (false, "автозапуск через планировщик заданий доступен только на Windows");

    public static bool IsInstalled(string taskName) =>
        OperatingSystem.IsWindows() && RunSchtasks("/query", "/tn", taskName).Ok;

    private static (bool Ok, string Output) RunSchtasks(params string[] arguments)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "автозапуск через планировщик заданий доступен только на Windows");

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = OemEncoding,
            StandardErrorEncoding = OemEncoding,
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(startInfo);

            if (process is null)
                return (false, "не удалось запустить schtasks.exe");

            // Читаем оба потока параллельно и ограничиваем ожидание:
            // последовательный ReadToEnd может взаимно заблокироваться при
            // заполнении буфера stderr.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception) { }
                return (false, "schtasks.exe не ответил за 10 с");
            }

            Task.WaitAll([stdoutTask, stderrTask], 2_000);
            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;

            return (process.ExitCode == 0, (stdout + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.GetBaseException().Message);
        }
    }
}
