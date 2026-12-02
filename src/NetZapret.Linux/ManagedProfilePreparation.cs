using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core;

namespace NetZapret.Linux;

/// <summary>Преобразует переносимые настройки в закрытый каталог конфигурации службы.</summary>
[SupportedOSPlatform("linux")]
internal static class ManagedProfilePreparation
{
    private const int MaxProfileSize = 32 * 1024 * 1024;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    private static readonly JsonSerializerOptions ProfileOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
    };

    public static async Task PrepareAsync(string profile, string engineRoot, string configRoot, string output,
        string validationEngineRoot, CancellationToken token)
    {
        if (!new[] { profile, engineRoot, configRoot, output, validationEngineRoot }.All(Path.IsPathFullyQualified))
            throw new ArgumentException("Пути профиля, движков и каталогов конфигурации должны быть абсолютными.");

        if (!Directory.Exists(output)
            || (File.GetAttributes(output) & FileAttributes.ReparsePoint) != 0
            || (File.GetUnixFileMode(output) & ~PrivateDirectory) != 0
            || Directory.EnumerateFileSystemEntries(output).Any())
            throw new IOException("Выходной каталог должен быть пустым и закрытым (0700).");

        var text = await ReadProfileAsync(profile, token);
        var settings = ReadSettings(text);

        if (settings.ManageSystemDns && settings.SingBox is null)
            throw new ArgumentException("Изменение системного DNS требует туннеля.");

        if (settings.StrictTunnel && (settings.SingBox is null || settings.OutputInterface is not null
            || settings.DesyncDomains.Length > 0 || settings.DesyncByProcess))
            throw new ArgumentException("Строгий туннель требует VPN без десинка.");

        if (settings.DesyncByProcess && settings.SingBox is null)
            throw new ArgumentException("Для правил Zapret по программам нужен классификатор процессов.");

        var domains = settings.DesyncDomains.Select(NormalizeDomain).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        if (domains.Length > 4096)
            throw new ArgumentException("Профиль десинка поддерживает до 4096 доменов.");

        TunnelPlan? tunnel = null;
        CapturePlan? capture = null;
        string? stagedTunnel = null;

        try
        {
            if (settings.SingBox is { } config)
            {
                ManagedTunnelPolicy.Validate(config, settings.DesyncByProcess);
                if (settings.StrictTunnel)
                    config = TunnelGuard.SetSocketMark(config);
                var candidate = Path.Combine(output, "sing-box.json");
                await WritePrivateAsync(candidate, config, token);
                stagedTunnel = candidate;
                var validation = new TunnelPlan
                {
                    Executable = Path.Combine(validationEngineRoot, "sing-box"),
                    ConfigFile = stagedTunnel,
                };
                validation.ReadRouting();
                if (settings.ManageSystemDns)
                    TunnelDns.CheckProfile(stagedTunnel);

                await Command.RunAsync(validation.Executable, ["check", "-c", stagedTunnel], token,
                    workingDirectory: output);

                tunnel = new TunnelPlan
                {
                    Executable = Path.Combine(engineRoot, "sing-box"),
                    ConfigFile = Path.Combine(configRoot, "sing-box.json"),
                };
            }

            if (domains.Length > 0 || settings.OutputInterface is not null || settings.DesyncByProcess)
            {
                if (settings.OutputInterface is not { } iface || !InterfaceName.IsValid(iface) || iface == "lo" || (domains.Length == 0 && !settings.DesyncByProcess))
                    throw new ArgumentException("Для десинка укажите сетевой интерфейс и хотя бы один домен или программу.");

                if (tunnel is not null)
                {
                    var staged = new TunnelPlan { Executable = tunnel.Executable, ConfigFile = stagedTunnel! };
                    if (staged.ReadRouting().Interface == iface)
                        throw new ArgumentException("Интерфейс десинка должен отличаться от интерфейса TUN.");
                }

                capture = CreateCapturePlan(engineRoot, configRoot, iface, domains.Length > 0, settings.DesyncByProcess,
                    alongsideTunnel: tunnel is not null);
                capture.BuildBatch(Guid.Empty);
            }

            if (tunnel is null && capture is null)
                throw new ArgumentException("В профиле выбран пустой набор движков.");

            if (capture is not null && domains.Length > 0)
                await WritePrivateAsync(Path.Combine(output, "desync.hosts"), string.Join('\n', domains) + '\n', token);

            var plan = new ServicePlan
            {
                Tunnel = tunnel,
                Capture = capture,
                ManageSystemDns = settings.ManageSystemDns,
                StrictTunnel = settings.StrictTunnel,
                ClassifierOnly = settings.DesyncByProcess && IsClassifierOnly(settings.SingBox!),
            };
            await WritePrivateAsync(Path.Combine(output, "service.json"), JsonSerializer.Serialize(plan), token);
        }
        catch
        {
            if (stagedTunnel is not null)
                File.Delete(stagedTunnel);
            if (capture is not null)
                File.Delete(Path.Combine(output, "desync.hosts"));
            throw;
        }
    }

    private static bool IsClassifierOnly(string config)
    {
        using var document = JsonDocument.Parse(config);
        var root = document.RootElement;
        return (!root.TryGetProperty("endpoints", out var endpoints) || endpoints.GetArrayLength() == 0)
            && root.GetProperty("outbounds").EnumerateArray().All(
                outbound => outbound.GetProperty("type").GetString() is "direct" or "block");
    }

    private static CapturePlan CreateCapturePlan(string engineRoot, string configRoot, string iface,
        bool hasDomains, bool byProcess, bool alongsideTunnel)
    {
        string mark = $"0x{ManagedLinuxProfile.DesyncProcessMark:X}";
        string[] tls = ["--filter-tcp=443", "--filter-l7=tls", "--payload=tls_client_hello",
            "--lua-desync=multisplit:pos=1"];
        var arguments = new List<string>
        {
            "--lua-init=@" + Path.Combine(engineRoot, "lua", "zapret-lib.lua"),
            "--lua-init=@" + Path.Combine(engineRoot, "lua", "zapret-antidpi.lua"),
        };
        // Preserve the original egress interface of packets generated by nfqws2.
        // Otherwise a full TUN can capture the generated packet again.
        if (alongsideTunnel)
            arguments.AddRange(["--bind-fix4", "--bind-fix6"]);
        if (byProcess)
            arguments.AddRange([$"--filter-mark={mark}/{mark}", .. tls]);
        if (hasDomains)
        {
            if (byProcess)
                arguments.Add("--new");
            arguments.Add("--hostlist=" + Path.Combine(configRoot, "desync.hosts"));
            arguments.AddRange(tls);
        }

        return new CapturePlan
        {
            Executable = Path.Combine(engineRoot, "nfqws2"),
            OutputInterface = iface,
            Queue = 220,
            Destinations = ["0.0.0.0/0", "::/0"],
            TcpPorts = [443],
            ProcessTrafficOnly = byProcess && !hasDomains,
            Arguments = arguments.ToArray(),
        };
    }

    private static ManagedLinuxProfile ReadSettings(string text)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Профиль должен быть объектом JSON.");

        if (!root.EnumerateObject().Any(p => p.Name.Equals("linuxProfileVersion", StringComparison.OrdinalIgnoreCase)))
            return new ManagedLinuxProfile { LinuxProfileVersion = 1, SingBox = text, DesyncDomains = [] };

        var parsed = root.Deserialize<ManagedLinuxProfile>(ProfileOptions);
        if (parsed is not { LinuxProfileVersion: 1, DesyncDomains: not null })
            throw new InvalidDataException("Неизвестная версия профиля Linux или отсутствует список доменов.");

        return parsed;
    }

    private static string NormalizeDomain(string? entry)
    {
        var domain = entry?.Trim().ToLowerInvariant() ?? "";
        bool exact = domain.StartsWith('^');
        if (exact)
            domain = domain[1..];
        if (domain.EndsWith('.'))
            domain = domain[..^1];

        var labels = domain.Split('.');
        if (domain.Length > 253 || labels.Length < 2 || System.Net.IPAddress.TryParse(domain, out _)
            || labels.Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-'
                || !label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')))
            throw new ArgumentException("В списке десинка указано недопустимое DNS-имя.");

        return exact ? "^" + domain : domain;
    }

    private static async Task<string> ReadProfileAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        if (file.Length > MaxProfileSize)
            throw new InvalidDataException("Размер профиля превышает 32 МБ.");

        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var result = new StringBuilder();
        var buffer = new char[64 * 1024];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), token);
            if (count == 0)
                break;
            if (result.Length + count > MaxProfileSize)
                throw new InvalidDataException("Размер профиля превышает 32 МБ.");
            result.Append(buffer, 0, count);
        }

        var text = result.ToString();
        if (Encoding.UTF8.GetByteCount(text) > MaxProfileSize)
            throw new InvalidDataException("Размер профиля превышает 32 МБ.");
        return text;
    }

    private static async Task WritePrivateAsync(string path, string content, CancellationToken token)
    {
        var options = new FileStreamOptions
        {
            Access = FileAccess.Write,
            Mode = FileMode.CreateNew,
            UnixCreateMode = PrivateFile,
        };
        var stream = new FileStream(path, options);
        try
        {
            await using var owned = stream;
            await using var writer = new StreamWriter(owned, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await writer.WriteAsync(content.AsMemory(), token);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }
}
