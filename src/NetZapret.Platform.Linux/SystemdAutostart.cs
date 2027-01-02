using System.Diagnostics;
using System.Text;
using NetZapret.Core.Platform;
using NetZapret.Zapret;

namespace NetZapret.Platform.Linux;

/// <summary>
/// Параметры генерации systemd unit-файла службы NetZapret.
/// </summary>
public sealed record SystemdUnitOptions
{
    public string ServiceName { get; init; } = SystemdAutostart.DefaultServiceName;

    public string Description { get; init; } = "NetZapret: десинк и туннель под общим надзором";

    /// <summary>Полный путь к исполняемому файлу службы (например <c>/opt/netzapret/netzapretd</c>).</summary>
    public required string ExecutablePath { get; init; }

    /// <summary>Аргументы командной строки службы (например <c>start</c>); опционально.</summary>
    public string? Arguments { get; init; }

    /// <summary>Рабочий каталог службы (например <c>/opt/netzapret</c>).</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Опциональный пользователь Linux для запуска службы (<c>User=</c>).</summary>
    public string? User { get; init; }

    /// <summary>Группа службы (<c>Group=</c>); по умолчанию <c>netzapret</c>.</summary>
    public string Group { get; init; } = "netzapret";

    /// <summary>Каталог состояния под <c>/run/</c> (<c>RuntimeDirectory=</c>).</summary>
    public string RuntimeDirectory { get; init; } = "netzapret";

    /// <summary>Права доступа на <see cref="RuntimeDirectory"/> (<c>RuntimeDirectoryMode=</c>).</summary>
    public string RuntimeDirectoryMode { get; init; } = "0750";

    /// <summary>Путь к утилите <c>nft</c> для аварийной очистки таблиц в <c>ExecStopPost</c>.</summary>
    public string NftPath { get; init; } = "/usr/sbin/nft";

    /// <summary>Пауза перед перезапуском после сбоя (<c>RestartSec=</c>).</summary>
    public string RestartSec { get; init; } = "3";

    /// <summary>Минимальный набор Linux capabilities, передаваемых дочерним процессам.</summary>
    public IReadOnlyList<string> AmbientCapabilities { get; init; } =
        ["CAP_NET_ADMIN", "CAP_NET_RAW", "CAP_DAC_READ_SEARCH"];

    /// <summary>
    /// Верхняя граница capabilities службы (<c>CapabilityBoundingSet=</c>): включает
    /// <c>CAP_SETUID</c>/<c>CAP_SETGID</c> для штатного сброса прав внутри <c>nfqws2 --uid</c>.
    /// </summary>
    public IReadOnlyList<string> CapabilityBoundingSet { get; init; } =
        ["CAP_NET_ADMIN", "CAP_NET_RAW", "CAP_DAC_READ_SEARCH", "CAP_SETUID", "CAP_SETGID"];
}

/// <summary>
/// Автозапуск и управление службой NetZapret через <c>systemd</c> на Linux.
/// </summary>
/// <remarks>
/// <para>
/// <c>ExecStopPost=-/usr/sbin/nft delete table inet ...</c> гарантирует, что даже после
/// аварийного завершения или <c>SIGKILL</c> службы правила <c>nftables</c> (десинк,
/// kill-switch и DNS guard) будут гарантированно сняты и сеть пользователя не останется
/// заблокированной. Ведущий дефис <c>-</c> делает неуспех удаления несуществующей таблицы
/// нефатальным для статуса службы.
/// </para>
/// </remarks>
public sealed class SystemdAutostart : IPlatformAutostart
{
    public const string DefaultServiceName = "netzapret";
    public const string DefaultUnitDirectory = "/etc/systemd/system";

    private readonly string _unitDirectory;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<bool>> _runSystemctl;
    private readonly Func<string, bool> _fileExists;
    private readonly Action<string, string> _writeUnitFile;
    private readonly Action<string> _deleteUnitFile;
    private readonly bool _isLinux;

    public SystemdAutostart(
        string serviceName = DefaultServiceName,
        string unitDirectory = DefaultUnitDirectory,
        Func<IReadOnlyList<string>, CancellationToken, Task<bool>>? runSystemctl = null,
        Func<string, bool>? fileExists = null,
        Action<string, string>? writeUnitFile = null,
        Action<string>? deleteUnitFile = null,
        bool? isLinuxOverride = null)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            throw new ArgumentException("Имя службы systemd не может быть пустым.", nameof(serviceName));

        if (string.IsNullOrWhiteSpace(unitDirectory))
            throw new ArgumentException("Каталог unit-файлов не может быть пустым.", nameof(unitDirectory));

        ServiceName = NormalizeServiceName(serviceName);
        _unitDirectory = unitDirectory.Trim();
        _runSystemctl = runSystemctl ?? RunSystemctlAsync;
        _fileExists = fileExists ?? File.Exists;
        _writeUnitFile = writeUnitFile ?? WriteUtf8NoBom;
        _deleteUnitFile = deleteUnitFile ?? DeleteIfExists;
        _isLinux = isLinuxOverride ?? OperatingSystem.IsLinux();
    }

    /// <summary>Имя службы без суффикса <c>.service</c>.</summary>
    public string ServiceName { get; }

    /// <summary>Имя unit-файла (<c>netzapret.service</c>).</summary>
    public string UnitFileName => $"{ServiceName}.service";

    /// <summary>Полный путь к unit-файлу (<c>/etc/systemd/system/netzapret.service</c>).</summary>
    public string UnitFilePath => JoinPath(_unitDirectory, UnitFileName);

    /// <summary>Генерирует содержимое systemd unit-файла (LF, UTF-8 без BOM).</summary>
    public static string BuildUnitFile(SystemdUnitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var executable = RequireSingleLine(options.ExecutablePath, nameof(options.ExecutablePath));
        var workingDirectory = RequireSingleLine(options.WorkingDirectory, nameof(options.WorkingDirectory));
        var description = RequireSingleLine(options.Description, nameof(options.Description));
        var nftPath = RequireSingleLine(options.NftPath, nameof(options.NftPath));
        var group = RequireSingleLine(options.Group, nameof(options.Group));
        var runtimeDir = RequireSingleLine(options.RuntimeDirectory, nameof(options.RuntimeDirectory));
        var runtimeMode = RequireSingleLine(options.RuntimeDirectoryMode, nameof(options.RuntimeDirectoryMode));
        var restartSec = RequireSingleLine(options.RestartSec, nameof(options.RestartSec));

        var execStart = QuoteIfNeeded(executable);
        if (!string.IsNullOrWhiteSpace(options.Arguments))
        {
            var args = RequireSingleLine(options.Arguments, nameof(options.Arguments));
            execStart = $"{execStart} {args}";
        }

        var caps = options.AmbientCapabilities
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => RequireSingleLine(c, nameof(options.AmbientCapabilities)))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var boundingCaps = (options.CapabilityBoundingSet.Count > 0 ? options.CapabilityBoundingSet : caps)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => RequireSingleLine(c, nameof(options.CapabilityBoundingSet)))
            .Concat(caps)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder(768);

        sb.Append("[Unit]\n");
        sb.Append($"Description={description}\n");
        sb.Append("After=network-online.target\n");
        sb.Append("Wants=network-online.target\n\n");

        sb.Append("[Service]\n");
        sb.Append("Type=simple\n");
        sb.Append($"WorkingDirectory={workingDirectory}\n");
        sb.Append($"ExecStart={execStart}\n");
        sb.Append($"ExecStopPost=-{nftPath} delete table inet {NftablesDesyncFirewall.TableName}\n");
        sb.Append($"ExecStopPost=-{nftPath} delete table inet {NftablesFirewall.KillSwitchTable}\n");
        sb.Append($"ExecStopPost=-{nftPath} delete table inet {NftablesFirewall.DnsGuardTable}\n");
        sb.Append("KillMode=control-group\n");
        sb.Append("Restart=on-failure\n");
        sb.Append($"RestartSec={restartSec}\n");

        if (!string.IsNullOrWhiteSpace(options.User))
            sb.Append($"User={RequireSingleLine(options.User, nameof(options.User))}\n");

        sb.Append($"Group={group}\n");
        sb.Append("UMask=0007\n");
        sb.Append($"RuntimeDirectory={runtimeDir}\n");
        sb.Append($"RuntimeDirectoryMode={runtimeMode}\n");

        if (caps.Count > 0)
        {
            sb.Append($"AmbientCapabilities={string.Join(' ', caps)}\n");
            sb.Append($"CapabilityBoundingSet={string.Join(' ', boundingCaps)}\n");
        }

        sb.Append('\n');
        sb.Append("[Install]\n");
        sb.Append("WantedBy=multi-user.target\n");

        return sb.ToString();
    }

    /// <inheritdoc />
    public bool IsInstalled() => _isLinux && _fileExists(UnitFilePath);

    /// <inheritdoc />
    public async Task<bool> EnableAsync(
        string executablePath,
        string arguments,
        string workingDirectory,
        CancellationToken ct)
    {
        if (!_isLinux)
            return false;

        ct.ThrowIfCancellationRequested();

        var unit = BuildUnitFile(new SystemdUnitOptions
        {
            ServiceName = ServiceName,
            ExecutablePath = executablePath,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
        });

        try
        {
            _writeUnitFile(UnitFilePath, unit);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (!await _runSystemctl(["daemon-reload"], ct).ConfigureAwait(false))
            return false;

        return await _runSystemctl(["enable", UnitFileName], ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> DisableAsync(CancellationToken ct)
    {
        if (!_isLinux)
            return false;

        ct.ThrowIfCancellationRequested();

        // Ошибка disable допустима, если юнит уже был отключён вручную — продолжаем удаление файла.
        await _runSystemctl(["disable", UnitFileName], ct).ConfigureAwait(false);

        try
        {
            _deleteUnitFile(UnitFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return await _runSystemctl(["daemon-reload"], ct).ConfigureAwait(false);
    }

    private static string NormalizeServiceName(string serviceName)
    {
        var name = serviceName.Trim();
        if (name.EndsWith(".service", StringComparison.OrdinalIgnoreCase))
            name = name[..^".service".Length];

        if (name.Length == 0 || name.IndexOfAny(['/', '\\', '\r', '\n', ' ']) >= 0)
            throw new ArgumentException("Недопустимое имя службы systemd.", nameof(serviceName));

        return name;
    }

    private static string RequireSingleLine(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Значение параметра systemd не может быть пустым.", paramName);

        var trimmed = value.Trim();
        if (trimmed.IndexOfAny(['\r', '\n']) >= 0)
            throw new ArgumentException("Значение параметра systemd не должно содержать переносов строк.", paramName);

        return trimmed;
    }

    private static string QuoteIfNeeded(string path) =>
        path.Any(char.IsWhiteSpace)
            ? "\"" + path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : path;

    private static string JoinPath(string directory, string fileName) =>
        directory.Contains('/') && !directory.Contains('\\')
            ? directory.TrimEnd('/') + "/" + fileName
            : Path.Combine(directory, fileName);

    private static void WriteUtf8NoBom(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }

    private static async Task<bool> RunSystemctlAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return false;

        var startInfo = new ProcessStartInfo
        {
            FileName = "systemctl",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
                return false;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

            return process.ExitCode == 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// Точка инициализации Linux-слоя NetZapret: регистрирует реализации в <see cref="PlatformServices"/>.
/// </summary>
public static class LinuxPlatform
{
    /// <summary>
    /// Регистрирует <see cref="NftablesFirewall"/>, <see cref="LinuxDns"/> и <see cref="SystemdAutostart"/>
    /// в <see cref="PlatformServices"/> и при необходимости настраивает <see cref="AppPaths"/>.
    /// </summary>
    public static void Register(
        NftablesFirewallOptions? firewallOptions = null,
        INftExecutor? nftExecutor = null,
        bool configurePaths = false,
        string? portableRoot = null)
    {
        if (configurePaths)
            LinuxPaths.Apply(portableRoot);

        Register(
            v => PlatformServices.Firewall = v,
            v => PlatformServices.DesyncFirewall = v,
            v => PlatformServices.Dns = v,
            v => PlatformServices.Autostart = v,
            firewallOptions,
            nftExecutor);
    }

    internal static void Register(
        Action<IPlatformFirewall> setFirewall,
        Action<IPlatformDns> setDns,
        Action<IPlatformAutostart> setAutostart,
        NftablesFirewallOptions? firewallOptions = null,
        INftExecutor? nftExecutor = null) =>
        Register(setFirewall, _ => { }, setDns, setAutostart, firewallOptions, nftExecutor);

    internal static void Register(
        Action<IPlatformFirewall> setFirewall,
        Action<IPlatformDesyncFirewall> setDesyncFirewall,
        Action<IPlatformDns> setDns,
        Action<IPlatformAutostart> setAutostart,
        NftablesFirewallOptions? firewallOptions = null,
        INftExecutor? nftExecutor = null)
    {
        var firewall = new NftablesFirewall(nftExecutor, firewallOptions);
        setFirewall(firewall);
        setDesyncFirewall(firewall);
        setDns(new LinuxDns());
        setAutostart(new SystemdAutostart());
    }
}
