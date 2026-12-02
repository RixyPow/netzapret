using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetZapret.Core.Mods;
using NetZapret.ModApi;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Mods;

/// <summary>Декларативная запись службы от UI-мода, передаваемая супервизору через файл.</summary>
internal sealed record StagedModService(string ModId, string ModDirectory, ModProcessServiceSpec Spec);

/// <summary>
/// Загрузчик и исполнитель модов внутри фонового процесса супервизора (<c>--supervisor</c>).
/// </summary>
/// <remarks>
/// Загружает только включённые и подтверждённые по SHA-256 моды с флагом
/// <c>"runInSupervisor": true</c> в <c>mod.json</c>, чтобы не тратить память на
/// чисто интерфейсные моды. Поддерживает хук <c>ConfigureWinws</c>, внешние
/// процессы <see cref="ModProcessService"/> и фоновые задачи <c>RunBackgroundAsync</c>.
/// </remarks>
internal sealed class SupervisorModHost
{
    public static string StagedServicesPath => Path.Combine("runtime", "mods-services.json");

    /// <summary>
    /// Переменная окружения, передаваемая окном дочернему процессу супервизора
    /// с SHA-256 актуального <c>mods-services.json</c>. Не даёт стороннему процессу
    /// подменить файл и выполнить произвольную команду с правами администратора.
    /// </summary>
    public const string StagedServicesHashEnv = "NETZAPRET_MOD_SERVICES_SHA256";

    private readonly string _modsDirectory;
    private readonly string _statePath;
    private readonly string _stagedServicesPath;
    private readonly Action<string> _log;
    private readonly List<LoadedSupervisorMod> _loaded = [];
    private readonly List<Task> _backgroundTasks = [];

    public SupervisorModHost(
        string? modsDirectory = null,
        string? statePath = null,
        string? stagedServicesPath = null,
        Action<string>? log = null)
    {
        _modsDirectory = Path.GetFullPath(modsDirectory ?? ModDiscovery.DefaultDirectory);
        _statePath = Path.GetFullPath(statePath ?? ModsState.DefaultPath);
        _stagedServicesPath = Path.GetFullPath(stagedServicesPath ?? StagedServicesPath);
        _log = log ?? (msg => Console.WriteLine($"[моды] {msg}"));
    }

    public int LoadedCount => _loaded.Count;

    /// <summary>Загружает все активные подтверждённые моды с <c>runInSupervisor: true</c>.</summary>
    public void Load(bool noMods)
    {
        if (noMods)
            return;

        foreach (var mod in ModContent.ActiveMods(_modsDirectory, _statePath))
        {
            if (mod.Manifest is not { RunInSupervisor: true } || mod.EntryPath is null)
                continue;

            try
            {
                Directory.CreateDirectory(mod.DataDirectory);
                var loadContext = new ModLoadContext(mod.Id, mod.EntryPath);
                var assembly = loadContext.LoadFromAssemblyPath(mod.EntryPath);
                var supType = FindSupervisorModType(assembly);

                if (supType is null)
                {
                    _log($"мод «{mod.Id}» помечен runInSupervisor, но не реализует ISupervisorMod");
                    continue;
                }

                var instance = (ISupervisorMod)Activator.CreateInstance(supType)!;
                var ctx = new SupervisorModContext(mod, _log);
                _loaded.Add(new LoadedSupervisorMod(mod, loadContext, instance, ctx));
                _log($"подключён в супервизоре мод «{mod.Id}» v{mod.Manifest.Version}");
            }
            catch (Exception ex)
            {
                _log($"сбой загрузки мода «{mod.Id}» в супервизоре: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }
        }
    }

    /// <summary>Прогоняет аргументы <c>winws2</c> через хуки всех загруженных супервизор-модов.</summary>
    public void ConfigureWinws(IList<string> arguments, string presetName, string zapretRoot)
    {
        foreach (var entry in _loaded)
        {
            var backup = arguments.ToList();

            try
            {
                var hookCtx = new WinwsHookContext(arguments, presetName, zapretRoot, entry.Context.Log);
                entry.Instance.ConfigureWinws(entry.Context, hookCtx);
            }
            catch (Exception ex)
            {
                arguments.Clear();
                foreach (var a in backup)
                    arguments.Add(a);

                _log($"ошибка ConfigureWinws в моде «{entry.Mod.Id}» (откачено): {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }
        }
    }

    /// <summary>Собирает внешние службы модов из <c>ISupervisorMod</c> и файла <c>mods-services.json</c>.</summary>
    public IReadOnlyList<SupervisedService> CreateServices(bool noMods, string? expectedStagedSha256 = null)
    {
        if (noMods)
            return [];

        var result = new List<SupervisedService>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in _loaded)
        {
            try
            {
                foreach (var spec in entry.Instance.CreateServices(entry.Context))
                {
                    if (string.IsNullOrWhiteSpace(spec.Name) || string.IsNullOrWhiteSpace(spec.ExecutablePath))
                        continue;

                    var service = new ModProcessService(entry.Mod.Id, entry.Mod.Directory, spec);
                    if (seen.Add(service.Name))
                        result.Add(service);
                }
            }
            catch (Exception ex)
            {
                _log($"ошибка CreateServices в моде «{entry.Mod.Id}»: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }
        }

        // Декларативные службы от UI-модов принимаются только при совпадении SHA-256 файла
        // с хэшем, переданным окном супервизору через переменную окружения, и только от
        // активных подтверждённых .dll-модов (с их настоящей папкой на диске).
        var expectedHash = expectedStagedSha256 ?? Environment.GetEnvironmentVariable(StagedServicesHashEnv);
        var stagedList = ReadVerifiedStagedServices(_stagedServicesPath, expectedHash);

        if (stagedList.Count > 0)
        {
            var activeCodeMods = ModContent.ActiveMods(_modsDirectory, _statePath)
                .Where(m => m.HasCode)
                .ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

            foreach (var staged in stagedList)
            {
                if (!activeCodeMods.TryGetValue(staged.ModId, out var ownerMod)
                    || string.IsNullOrWhiteSpace(staged.Spec.Name)
                    || string.IsNullOrWhiteSpace(staged.Spec.ExecutablePath))
                {
                    continue;
                }

                // Всегда используем проверенную папку мода на диске, а не поле ModDirectory из JSON.
                var service = new ModProcessService(ownerMod.Id, ownerMod.Directory, staged.Spec);
                if (seen.Add(service.Name))
                    result.Add(service);
            }
        }

        return result;
    }

    /// <summary>Запускает фоновые задачи всех загруженных супервизор-модов.</summary>
    public void StartBackground(CancellationToken cancellationToken)
    {
        foreach (var entry in _loaded)
        {
            var task = Task.Run(async () =>
            {
                try
                {
                    await entry.Instance.RunBackgroundAsync(entry.Context, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _log($"сбой фоновой задачи мода «{entry.Mod.Id}»: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
                }
            }, CancellationToken.None);

            _backgroundTasks.Add(task);
        }
    }

    /// <summary>Дожидается завершения фоновых задач модов при остановке супервизора.</summary>
    public async Task StopBackgroundAsync(TimeSpan timeout)
    {
        if (_backgroundTasks.Count == 0)
            return;

        try
        {
            await Task.WhenAll(_backgroundTasks).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Таймаут или отмена — супервизор всё равно выходит.
        }
    }

    private static readonly JsonSerializerOptions StagedJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Записывает декларативные службы UI-модов и возвращает SHA-256 записанного файла.</summary>
    public static string? SaveStagedServices(IEnumerable<StagedModService> services, string? path = null)
    {
        var file = Path.GetFullPath(path ?? StagedServicesPath);
        var list = services.ToList();

        try
        {
            if (list.Count == 0)
            {
                if (File.Exists(file))
                    File.Delete(file);
                return null;
            }

            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(list, StagedJsonOptions);
            var bytes = new UTF8Encoding(false).GetBytes(json);
            var temp = $"{file}.{Guid.NewGuid():N}.tmp";

            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, file, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch (Exception)
                {
                }
            }

            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private IReadOnlyList<StagedModService> ReadVerifiedStagedServices(string path, string? expectedSha256)
    {
        if (!File.Exists(path) || ModDiscovery.IsReparsePoint(path))
            return [];

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            _log("файл mods-services.json проигнорирован: отсутствует проверочная подпись окна");
            return [];
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actualSha),
                Encoding.ASCII.GetBytes(expectedSha256.Trim().ToLowerInvariant())))
            {
                _log("файл mods-services.json проигнорирован: контрольная сумма не совпала с окном");
                return [];
            }

            var json = Encoding.UTF8.GetString(bytes);
            return JsonSerializer.Deserialize<List<StagedModService>>(json, StagedJsonOptions) ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static Type? FindSupervisorModType(Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }

        return types.FirstOrDefault(t =>
            t.IsClass
            && !t.IsAbstract
            && typeof(ISupervisorMod).IsAssignableFrom(t)
            && t.GetConstructor(Type.EmptyTypes) is not null);
    }

    private sealed record LoadedSupervisorMod(
        InstalledMod Mod,
        ModLoadContext LoadContext,
        ISupervisorMod Instance,
        SupervisorModContext Context);

    private sealed class SupervisorModContext(InstalledMod installed, Action<string> log) : ISupervisorModContext
    {
        public int ApiVersion => ModApiVersion.Current;

        public ModMetadata Mod { get; } = new(
            installed.Manifest!.Id,
            installed.Manifest.Name,
            installed.Manifest.Version,
            installed.Manifest.Author,
            installed.Manifest.Description,
            installed.Directory,
            installed.DataDirectory);

        public void Log(string message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                log($"[{Mod.Id}] {LogSecrets.Scrub(message)}");
        }
    }
}
