using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace NetZapret.Subscriptions;

/// <summary>
/// Кто спрашивает подписку: постоянный номер устройства и его описание —
/// то, что панели с привязкой к устройству (HWID) требуют в заголовках.
/// </summary>
/// <remarks>
/// <para>
/// Запрос из чата 23.09: подписка «с HWID» у нас не читается. Сам sing-box
/// тут ни при чём — подписку качает программа, а панель (обычно Remnawave)
/// раздаёт её только устройствам, назвавшим себя заголовком <c>x-hwid</c>,
/// как это делают Happ и v2rayTun. Без него — пустой список или отказ.
/// </para>
/// <para>
/// Номер обязан быть постоянным: меняйся он между запусками, панель
/// считала бы каждый запуск новым устройством и упёрлась бы в лимит.
/// Берётся из <c>MachineGuid</c> Windows — он живёт до переустановки
/// системы, — но не сам, а его отпечаток с солью программы: панели незачем
/// знать настоящий идентификатор машины, и по отпечатку его не восстановить.
/// Реестр только читается.
/// </para>
/// </remarks>
public static class DeviceIdentity
{
    private static readonly Lazy<string> Hwid = new(Compute);

    /// <summary>Постоянный номер этого устройства: 32 шестнадцатеричных знака.</summary>
    public static string Id => Hwid.Value;

    /// <summary>Заголовки, которыми клиенты с HWID называют себя панели.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Headers() =>
    [
        new("x-hwid", Id),
        new("x-device-os", DeviceOs()),
        new("x-ver-os", Environment.OSVersion.Version.ToString()),
        new("x-device-model", Model()),
    ];

    /// <summary>Отпечаток из идентификатора машины; запасной — из имени машины.</summary>
    internal static string FromSeed(string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("NetZapret HWID:" + seed)))[..32]
            .ToLowerInvariant();

    /// <summary>
    /// Проверяет сырое имя модели для HTTP-заголовка <c>x-device-model</c>:
    /// допускаются только печатные ASCII-символы, иначе подставляется <paramref name="fallback"/>.
    /// </summary>
    internal static string SanitizeModel(string? raw, string fallback)
    {
        var model = raw?.Trim();

        // Заголовок HTTP — только печатные ASCII: модель с чем-то иным
        // уронила бы весь запрос подписки, а не одно поле.
        return string.IsNullOrEmpty(model) || model.Any(c => c < 0x20 || c > 0x7E)
            ? fallback
            : model;
    }

    private static string DeviceOs()
    {
        if (OperatingSystem.IsWindows())
            return "Windows";

        if (OperatingSystem.IsLinux())
            return "Linux";

        if (OperatingSystem.IsMacOS())
            return "macOS";

        return Environment.OSVersion.Platform.ToString();
    }

    private static string Compute()
    {
        if (OperatingSystem.IsWindows())
        {
            // Без MachineGuid (урезанная система, запрет на чтение) — имя машины:
            // тоже постоянное, и тоже уходит только отпечатком.
            var seed = Read(@"SOFTWARE\Microsoft\Cryptography", "MachineGuid") ?? Environment.MachineName;
            return FromSeed(seed);
        }

        if (OperatingSystem.IsLinux())
        {
            // В systemd-дистрибутивах постоянный идентификатор установки лежит в /etc/machine-id,
            // в минимальных или старых системах — в /var/lib/dbus/machine-id.
            var seed = ReadTrimmedFile("/etc/machine-id")
                ?? ReadTrimmedFile("/var/lib/dbus/machine-id")
                ?? Environment.MachineName;
            return FromSeed(seed);
        }

        return FromSeed(Environment.MachineName);
    }

    /// <summary>Модель компьютера из описания BIOS/DMI; неизвестна — запасное имя для ОС.</summary>
    private static string Model()
    {
        if (OperatingSystem.IsWindows())
            return SanitizeModel(Read(@"HARDWARE\DESCRIPTION\System\BIOS", "SystemProductName"), "Windows PC");

        if (OperatingSystem.IsLinux())
            return SanitizeModel(ReadTrimmedFile("/sys/class/dmi/id/product_name"), "Linux PC");

        if (OperatingSystem.IsMacOS())
            return "Mac";

        return "PC";
    }

    private static string? ReadTrimmedFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var text = File.ReadAllText(path, Encoding.UTF8).Trim();
            return text.Length > 0 ? text : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? Read(string key, string name)
    {
        // Ветка реестра HKLM существует только на Windows (CA1416).
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var sub = hive.OpenSubKey(key);

            return sub?.GetValue(name) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
