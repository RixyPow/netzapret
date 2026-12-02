using System.Text.Json.Serialization;

namespace NetZapret.Core;

/// <summary>Параметры управляемого Linux-профиля, которые принимает служба.</summary>
public sealed record ManagedLinuxProfile
{
    public int LinuxProfileVersion { get; init; } = 1;

    /// <summary>Готовый конфиг туннеля. При одном десинке отсутствует.</summary>
    public string? SingBox { get; init; }

    /// <summary>Исходящий интерфейс для десинка. При одном туннеле отсутствует.</summary>
    public string? OutputInterface { get; init; }

    /// <summary>Зоны для десинка. Префикс ^ ограничивает запись точным хостом.</summary>
    public string[] DesyncDomains { get; init; } = [];

    public bool ManageSystemDns { get; init; }

    public bool StrictTunnel { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DesyncByProcess { get; init; }

    public const int DesyncProcessMark = 0x10000000;
    public const string DesyncProcessOutbound = "netzapret-desync-app";
}
