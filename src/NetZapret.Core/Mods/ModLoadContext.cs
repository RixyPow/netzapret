using System.Reflection;
using System.Runtime.Loader;
namespace NetZapret.Core.Mods;

/// <summary>
/// Изолированный контекст загрузки сборок одного мода.
/// </summary>
/// <remarks>
/// <para>
/// Контракт <c>NetZapret.ModApi</c> и сборки WPF/системы берутся из общего
/// контекста хоста (<see cref="AssemblyLoadContext.Default"/>): тогда интерфейс
/// <c>NetZapret.ModApi.IMod</c> и элементы <c>FrameworkElement</c>
/// совпадают по типам и в обычной сборке, и при <c>PublishSingleFile=true</c>.
/// </para>
/// <para>
/// Собственные зависимости мода (например, сторонние библиотеки рядом с его
/// <c>.dll</c>) загружаются из его папки, не конфликтуя с зависимостями других
/// модов и самой программы.
/// </para>
/// </remarks>
public sealed class ModLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly string _modDirectory;
    private readonly Func<Assembly?>? _resolveModApi;

    public ModLoadContext(string modId, string entryAssemblyPath, Func<Assembly?>? resolveModApi = null)
        : base($"NetZapret.Mod.{modId}", isCollectible: false)
    {
        _resolver = new AssemblyDependencyResolver(entryAssemblyPath);
        _modDirectory = Path.GetDirectoryName(Path.GetFullPath(entryAssemblyPath)) ?? string.Empty;
        _resolveModApi = resolveModApi;
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var name = assemblyName.Name;

        if (string.IsNullOrEmpty(name))
            return null;

        // Контракт модов всегда берётся из уже загруженной сборки хоста независимо от
        // AssemblyVersion в AssemblyRef мода (моды эпохи 1.7.0–1.7.2 ссылаются на 1.7.x.0,
        // новые — на 1.0.0.0; реальная совместимость контролируется через ModApiVersion.Current).
        if (string.Equals(name, "NetZapret.ModApi", StringComparison.OrdinalIgnoreCase))
        {
            if (_resolveModApi?.Invoke() is { } explicitApi)
                return explicitApi;

            var loaded = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "NetZapret.ModApi", StringComparison.OrdinalIgnoreCase));
            if (loaded is not null)
                return loaded;

            try
            {
                return Default.LoadFromAssemblyName(new AssemblyName("NetZapret.ModApi"));
            }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
            {
                return null;
            }
        }

        // Внутренние сборки самой программы и WPF моду не отдаём из его папки.
        if (IsStrictlyHostShared(name))
            return null;

        // Для System.*: если сборка есть в самом рантайме хоста (AssemblyLoadContext.Default),
        // берём её оттуда ради единства типов; если это внешняя NuGet-сборка System.*
        // (например System.Management / System.Reactive), грузим из папки мода.
        if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Default.LoadFromAssemblyName(assemblyName) is not null)
                    return null;
            }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
            {
                // В хосте её нет — попробуем взять из папки мода ниже.
            }
        }

        var resolved = _resolver.ResolveAssemblyToPath(assemblyName);

        if (resolved is not null && IsSafeModFile(resolved))
            return LoadModAssembly(resolved);

        // Резерв на случай, если мод упаковали без .deps.json, просто положив .dll рядом.
        // Имя сборки проверяется на отсутствие разделителей пути и двоеточий.
        if (!string.IsNullOrEmpty(_modDirectory)
            && name.IndexOfAny(['\\', '/', ':']) < 0
            && name is not "." and not "..")
        {
            var local = Path.Combine(_modDirectory, name + ".dll");

            if (IsSafeModFile(local))
                return LoadModAssembly(local);
        }

        return null;
    }

    /// <summary>
    /// Загружает сборку мода из памяти (<see cref="AssemblyLoadContext.LoadFromStream(Stream, Stream?)"/>),
    /// не удерживая файловую блокировку на <c>.dll</c> на диске.
    /// Это позволяет удалять и обновлять моды, даже пока работает фоновый супервизор.
    /// </summary>
    public Assembly LoadModAssembly(string assemblyPath)
    {
        var bytes = File.ReadAllBytes(assemblyPath);
        using var peStream = new MemoryStream(bytes, writable: false);

        var pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
        if (File.Exists(pdbPath) && IsSafeModFile(pdbPath))
        {
            var pdbBytes = File.ReadAllBytes(pdbPath);
            using var pdbStream = new MemoryStream(pdbBytes, writable: false);
            return LoadFromStream(peStream, pdbStream);
        }

        return LoadFromStream(peStream);
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is not null && IsSafeModFile(path) ? LoadUnmanagedDllFromPath(path) : nint.Zero;
    }

    private bool IsSafeModFile(string candidatePath)
    {
        if (string.IsNullOrEmpty(_modDirectory) || !File.Exists(candidatePath))
            return false;

        var rootDir = Path.GetFullPath(_modDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = rootDir + Path.DirectorySeparatorChar;
        var dataPrefix = Path.Combine(rootDir, "data") + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(candidatePath);

        // Запрещаем загрузку исполняемых сборок из изменяемой и нехэшируемой папки mods/<id>/data/.
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Проверяем сам файл и каждый промежуточный каталог вплоть до _modDirectory на junction/symlink.
        if (ModDiscovery.IsReparsePoint(full))
            return false;

        var dir = Path.GetDirectoryName(full);
        while (!string.IsNullOrEmpty(dir))
        {
            var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (ModDiscovery.IsReparsePoint(trimmed))
                return false;

            if (string.Equals(trimmed, rootDir, StringComparison.OrdinalIgnoreCase))
                break;

            dir = Path.GetDirectoryName(trimmed);
        }

        return true;
    }

    private static bool IsStrictlyHostShared(string name) =>
        string.Equals(name, "System", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Presentation", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "WindowsBase", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("UIAutomation", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("DirectWriteForwarder", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("ReachFramework", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase);
}
