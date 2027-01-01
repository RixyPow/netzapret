using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core.Mods;
using NetZapret.ModApi;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Mods;

/// <summary>
/// Внешний фоновый процесс мода под присмотром <see cref="ProcessSupervisor"/>.
/// </summary>
/// <remarks>
/// Включается в общий <see cref="ProcessJob"/> супервизора, пишет вывод в
/// <c>runtime\mod-&lt;имя&gt;.log</c>, автоматически перезапускается при падении
/// и завершается вместе с остановкой движков.
/// </remarks>
internal sealed class ModProcessService : SupervisedService, IEngineBackgroundService
{
    private readonly string _modId;
    private readonly string _modDirectory;
    private readonly ModProcessServiceSpec _spec;
    private readonly string _executableFullPath;
    private readonly string _workingDirectory;

    public ModProcessService(string modId, string modDirectory, ModProcessServiceSpec spec)
    {
        _modId = modId;
        _modDirectory = Path.GetFullPath(modDirectory);
        _spec = spec;

        _executableFullPath = Path.IsPathRooted(spec.ExecutablePath)
            ? Path.GetFullPath(spec.ExecutablePath)
            : Path.GetFullPath(Path.Combine(_modDirectory, spec.ExecutablePath));

        _workingDirectory = string.IsNullOrWhiteSpace(spec.WorkingDirectory)
            ? _modDirectory
            : Path.IsPathRooted(spec.WorkingDirectory)
                ? Path.GetFullPath(spec.WorkingDirectory)
                : Path.GetFullPath(Path.Combine(_modDirectory, spec.WorkingDirectory));

        var safeName = SanitizeFileName($"{modId}-{spec.Name}");
        OutputLogPath = Path.Combine("runtime", $"mod-{safeName}.log");
    }

    public override string Name => $"mod:{_modId}:{_spec.Name}";

    public override TimeSpan? ReadinessTimeout =>
        _spec.ReadyTimeoutSeconds > 0 ? TimeSpan.FromSeconds(_spec.ReadyTimeoutSeconds) : null;

    /// <summary>Запускать эту службу до <c>sing-box</c> (для локальных транспортных прокси модов).</summary>
    public bool StartBeforeEngines => _spec.StartBeforeEngines;

    /// <summary>Локальный TCP-порт готовности службы, если задан модом.</summary>
    public int? ReadyTcpPort => _spec.ReadyTcpPort;

    /// <summary>Разрешать процессу прямой выход через фильтры WFP при включённом Kill Switch.</summary>
    public bool AllowThroughKillSwitch => _spec.AllowThroughKillSwitch;

    /// <summary>Полный путь к исполняемому файлу службы.</summary>
    public string ExecutableFullPath => _executableFullPath;

    // Пусто намеренно: FindOrphans ищет и снимает процессы только по голому имени файла.
    // Если мод запустил скрипт через python.exe/node.exe/cmd.exe, снятие по имени убило бы
    // чужие процессы пользователя; сами процессы служб модов завершаются через ProcessJob.
    public override IReadOnlyList<string> EngineProcessNames => [];

    public override string? ValidatePrerequisites()
    {
        if (IsUncPath(_spec.ExecutablePath) || IsUncPath(_executableFullPath))
            return $"Сетевые UNC-пути для служб модов запрещены: {_spec.ExecutablePath}";

        if (IsUncPath(_spec.WorkingDirectory) || IsUncPath(_workingDirectory))
            return $"Сетевой рабочий каталог для служб модов запрещён: {_workingDirectory}";

        if (!File.Exists(_executableFullPath))
            return $"Файл службы мода «{_modId}» не найден: {_executableFullPath}";

        if (ModDiscovery.IsReparsePoint(_executableFullPath) || HasReparsePointAncestor(_executableFullPath, _modDirectory))
            return $"Файл службы мода «{_modId}» (или его родительский каталог) является символической ссылкой — запуск запрещён.";

        if (!Directory.Exists(_workingDirectory))
            return $"Рабочий каталог службы мода «{_modId}» не найден: {_workingDirectory}";

        if (ModDiscovery.IsReparsePoint(_workingDirectory) || HasReparsePointAncestor(_workingDirectory, _modDirectory))
            return $"Рабочий каталог службы мода «{_modId}» (или его родительский каталог) является символической ссылкой — запуск запрещён.";

        return null;
    }

    private static bool HasReparsePointAncestor(string path, string stopAt)
    {
        var current = Path.GetDirectoryName(Path.GetFullPath(path));
        var boundary = Path.GetFullPath(stopAt).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrEmpty(current))
        {
            if (ModDiscovery.IsReparsePoint(current))
                return true;

            var trimmed = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmed, boundary, StringComparison.OrdinalIgnoreCase))
                break;

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;

            current = parent;
        }

        return false;
    }

    private static bool IsUncPath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal));

    protected override ProcessStartInfo BuildStartInfo()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _executableFullPath,
            WorkingDirectory = _workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (_spec.Arguments is not null)
        {
            foreach (var arg in _spec.Arguments)
            {
                if (arg is not null)
                    psi.ArgumentList.Add(arg);
            }
        }

        if (_spec.Environment is not null)
        {
            foreach (var (key, value) in _spec.Environment)
                psi.Environment[key] = value;
        }

        return psi;
    }

    protected override bool IsFailureLine(string line) =>
        base.IsFailureLine(line)
        || line.Contains("ошибка:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("error:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("panic:", StringComparison.OrdinalIgnoreCase);

    protected override Task OnReadyAsync(CancellationToken cancellationToken)
    {
        Note(_spec.ReadyTcpPort is { } port and > 0 and <= 65535
            ? $"готов (локальный порт 127.0.0.1:{port} отвечает)"
            : "процесс запущен");
        return Task.CompletedTask;
    }

    protected override void OnStopped()
    {
        Note("служба остановлена");
    }

    public override async Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken)
    {
        if (!IsProcessAlive)
            return ServiceCheck.Broken;

        if (_spec.ReadyTcpPort is not { } port || port <= 0 || port > 65535)
            return ServiceCheck.Healthy;

        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await client.ConnectAsync("127.0.0.1", port, timeout.Token).ConfigureAwait(false);
            return ServiceCheck.Healthy;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServiceCheck.Broken;
        }
    }

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray();
        var clean = new string(chars).Trim('-');
        return clean.Length > 0 ? clean : "service";
    }
}
