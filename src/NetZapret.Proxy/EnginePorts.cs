using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace NetZapret.Proxy;

/// <summary>Служебные порты движка из его конфига: Clash API и вход проверки <c>health-in</c>.</summary>
public sealed record EnginePortSet(int ClashPort, int HealthPort);

/// <summary>
/// Подбор и чтение служебных портов <c>sing-box</c> (<c>clash_api</c> и <c>health-in</c>).
/// </summary>
/// <remarks>
/// <para>
/// Issue #85 (23.11): при включённом Hyper-V, WSL2 или Docker служба Windows
/// <c>winnat</c> резервирует случайные диапазоны TCP-портов. Когда порт
/// <c>21090</c> (<c>health-in</c>) или <c>9090</c> (<c>clash_api</c>) попадает
/// в такой диапазон, <c>sing-box</c> падает при запуске с
/// <c>WSAEACCES</c> («An attempt was made to access a socket in a way forbidden
/// by its access permissions»).
/// </para>
/// <para>
/// Перед сборкой конфига порт проверяется пробной привязкой на петле; если он
/// запрещён системой или занят чужим процессом, берётся свободный порт от ОС.
/// Надзор, окно и <c>nz</c> читают фактические порты из <c>runtime\singbox.json</c>
/// (с кэшем по времени записи файла, как <see cref="EngineKeys.Current"/>).
/// </para>
/// </remarks>
public static class EnginePorts
{
    private static readonly EnginePortSet Defaults =
        new(TunnelStatus.DefaultClashPort, SingBoxOptions.DefaultHealthPort);

    /// <summary>Сбрасывает кэш портов при перезаписи <c>singbox.json</c>.</summary>
    public static void Invalidate(string? configPath = null)
    {
        lock (Cache)
        {
            if (configPath is null)
                Cache.Clear();
            else
                Cache.Remove(Path.GetFullPath(configPath));
        }
    }

    /// <summary>Фактические служебные порты из конфига; если файла нет — порты по умолчанию.</summary>
    public static EnginePortSet Current(string? configPath = null)
    {
        var path = Path.GetFullPath(configPath ?? EngineKeys.DefaultConfigPath);

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                lock (Cache)
                    Cache.Remove(path);
                return Defaults;
            }

            var stamp = info.LastWriteTimeUtc;
            var length = info.Length;
            bool cacheable = (DateTime.UtcNow - stamp) > TimeSpan.FromSeconds(2);

            if (cacheable)
            {
                lock (Cache)
                {
                    if (Cache.TryGetValue(path, out var cached) && cached.Stamp == stamp && cached.Length == length)
                        return cached.Ports;
                }
            }

            var ports = Parse(Core.AtomicFile.ReadAllTextWithRetry(path, attempts: 3, delayMs: 15));

            if (cacheable)
            {
                lock (Cache)
                    Cache[path] = (stamp, length, ports);
            }

            return ports;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Defaults;
        }
    }

    public static int CurrentClashPort(string? configPath = null) => Current(configPath).ClashPort;

    public static string CurrentClashListen(string? configPath = null) => $"127.0.0.1:{CurrentClashPort(configPath)}";

    public static int CurrentHealthPort(string? configPath = null) => Current(configPath).HealthPort;

    /// <summary>Читает порты <c>clash_api</c> и <c>health-in</c> из текста <c>singbox.json</c>.</summary>
    public static EnginePortSet Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return Defaults;

        int clashPort = Defaults.ClashPort;
        int healthPort = Defaults.HealthPort;

        if (root.TryGetProperty("experimental", out var experimental)
            && experimental.ValueKind == JsonValueKind.Object
            && experimental.TryGetProperty("clash_api", out var clash)
            && clash.ValueKind == JsonValueKind.Object
            && clash.TryGetProperty("external_controller", out var controller)
            && controller.ValueKind == JsonValueKind.String
            && controller.GetString() is { Length: > 0 } listen)
        {
            int colon = listen.LastIndexOf(':');
            if (colon >= 0 && int.TryParse(listen[(colon + 1)..], out int parsed) && parsed is > 0 and <= 65535)
                clashPort = parsed;
        }

        if (root.TryGetProperty("inbounds", out var inbounds) && inbounds.ValueKind == JsonValueKind.Array)
        {
            foreach (var inbound in inbounds.EnumerateArray())
            {
                if (inbound.ValueKind == JsonValueKind.Object
                    && inbound.TryGetProperty("tag", out var tag)
                    && tag.ValueKind == JsonValueKind.String
                    && tag.GetString() == "health-in"
                    && inbound.TryGetProperty("listen_port", out var portEl)
                    && portEl.ValueKind == JsonValueKind.Number
                    && portEl.TryGetInt32(out int parsed)
                    && parsed is > 0 and <= 65535)
                {
                    healthPort = parsed;
                    break;
                }
            }
        }

        return new EnginePortSet(clashPort, healthPort);
    }

    /// <summary>
    /// Выбирает пригодный порт на <c>127.0.0.1</c>: сначала пробует <paramref name="preferred"/>,
    /// а если он запрещён системой (резерв Hyper-V / WinNAT, <c>WSAEACCES</c>) или занят чужой
    /// программой, берёт свободный порт у ОС.
    /// </summary>
    /// <remarks>
    /// При пересборке конфига при ещё работающем нашем <c>sing-box</c> порт занят им же
    /// (<see cref="SocketError.AddressAlreadyInUse"/>). Если <paramref name="engineRunning"/>
    /// истинно и порт записан в текущем конфиге, оставляем его — старый движок отпустит порт
    /// перед стартом нового. Когда движок остановлен, старый <c>singbox.json</c> на диске
    /// не маскирует чужой процесс, занявший порт (Issue #85, 27.11), и при
    /// <see cref="SocketError.AccessDenied"/> (Hyper-V / WinNAT) всегда уходим на другой.
    /// </remarks>
    public static int Pick(
        int preferred,
        string? configPath = null,
        IReadOnlyCollection<int>? avoid = null,
        Func<int, SocketError?>? probe = null,
        Func<int>? allocate = null,
        bool engineRunning = false)
    {
        var check = probe ?? ProbeLoopback;
        var blocked = avoid is { Count: > 0 } ? new HashSet<int>(avoid) : null;

        if (blocked is null || !blocked.Contains(preferred))
        {
            var error = check(preferred);

            if (error is null)
                return preferred;

            if (error == SocketError.AddressAlreadyInUse && engineRunning && HeldByConfig(preferred, configPath))
                return preferred;
        }

        var next = allocate ?? AllocateLoopbackPort;

        for (int attempt = 0; attempt < 16; attempt++)
        {
            int candidate = next();
            if (candidate is > 0 and <= 65535
                && (blocked is null || !blocked.Contains(candidate))
                && (probe is null || check(candidate) is null))
            {
                return candidate;
            }
        }

        return preferred;
    }

    private static bool HeldByConfig(int port, string? configPath)
    {
        var path = Path.GetFullPath(configPath ?? EngineKeys.DefaultConfigPath);
        if (!File.Exists(path))
            return false;

        var current = Current(path);
        return current.ClashPort == port || current.HealthPort == port;
    }

    internal static SocketError? ProbeLoopback(int port)
    {
        // На Windows TcpListener на 127.0.0.1 может не заметить чужого слушателя на
        // 0.0.0.0:port (замер 29.11), поэтому сначала смотрим таблицу активных портов.
        try
        {
            foreach (var endpoint in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
            {
                if (endpoint.Port == port
                    && (endpoint.Address.Equals(IPAddress.Loopback) || endpoint.Address.Equals(IPAddress.Any)))
                {
                    return SocketError.AddressAlreadyInUse;
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Таблица недоступна — проверит пробная привязка ниже.
        }

        TcpListener? listener = null;

        try
        {
            listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            listener.Start();
            return null;
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode;
        }
        finally
        {
            listener?.Stop();
        }
    }

    internal static int AllocateLoopbackPort()
    {
        TcpListener? listener = null;

        try
        {
            listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        catch (SocketException)
        {
            return 0;
        }
        finally
        {
            listener?.Stop();
        }
    }

    private static readonly Dictionary<string, (DateTime Stamp, long Length, EnginePortSet Ports)> Cache =
        new(StringComparer.OrdinalIgnoreCase);
}
