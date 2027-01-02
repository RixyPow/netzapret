using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NetZapret.Core.Diagnostics;

/// <summary>Браузер, который резолвит имена сам, мимо системы.</summary>
/// <param name="Browser">Имя браузера для человека.</param>
/// <param name="Provider">Куда он ходит за именами, если это видно; иначе <c>null</c>.</param>
/// <param name="Setting">Где это выключается — словами из самого браузера.</param>
public sealed record BrowserDnsBypass(string Browser, string? Provider, string Setting);

/// <summary>
/// Находит браузеры со своим шифрованным DNS.
/// </summary>
/// <remarks>
/// <para>
/// Такой браузер не спрашивает системный резолвер, а с ним обходит и файл
/// hosts, и наш туннель: пины не действуют, fakeip не выдаётся, и маршрут
/// «через VPN» для имени не срабатывает. Со стороны это неотличимо от
/// «программа не работает» (вики Zapret GUI, статья о hosts, 2026).
/// </para>
/// <para>
/// Режим Chromium «автоматически» (умолчание) не в счёт: он переходит на DoH
/// только того резолвера, что стоит в системе, а такой DoH из туннеля
/// отвергается нашим правилом (SingBoxConfigCompiler.BuildDohRejects), и
/// браузер откатывается на обычный запрос. Опасен режим «безопасный» —
/// со своим провайдером, — и DoH в Firefox.
/// </para>
/// <para>
/// Только чтение: файлы настроек браузеров и ветки политик реестра.
/// Выключать за человека нельзя — это его браузер.
/// </para>
/// </remarks>
public static class BrowserDns
{
    private static readonly (string Name, string[] Folders, string? PolicyKey)[] Chromium =
    [
        ("Chrome", [Path.Combine("Google", "Chrome", "User Data")], @"SOFTWARE\Policies\Google\Chrome"),
        ("Edge", [Path.Combine("Microsoft", "Edge", "User Data")], @"SOFTWARE\Policies\Microsoft\Edge"),
        ("Яндекс Браузер", [Path.Combine("Yandex", "YandexBrowser", "User Data")], @"SOFTWARE\Policies\YandexBrowser"),
        ("Brave", [Path.Combine("BraveSoftware", "Brave-Browser", "User Data")], @"SOFTWARE\Policies\BraveSoftware\Brave"),
        ("Vivaldi", [Path.Combine("Vivaldi", "User Data")], @"SOFTWARE\Policies\Vivaldi"),
        ("Opera", [Path.Combine("Opera Software", "Opera Stable")], @"SOFTWARE\Policies\Opera Software\Opera"),
        ("Opera GX", [Path.Combine("Opera Software", "Opera GX Stable")], @"SOFTWARE\Policies\Opera Software\Opera GX"),
        // Helium (imputnet/helium) на Windows хранит профиль в %LOCALAPPDATA%\imput\Helium\User Data
        // (в отдельных сборках — Helium\User Data); найден по отчёту #116 (25.12).
        ("Helium", [Path.Combine("imput", "Helium", "User Data"), Path.Combine("Helium", "User Data")], @"SOFTWARE\Policies\imput\Helium"),
        ("Chromium", [Path.Combine("Chromium", "User Data")], @"SOFTWARE\Policies\Chromium"),
        ("Thorium", [Path.Combine("Thorium", "User Data")], @"SOFTWARE\Policies\Thorium"),
    ];

    private static readonly (string Name, string ProfilesFolder)[] Gecko =
    [
        ("Firefox", Path.Combine("Mozilla", "Firefox", "Profiles")),
        // Форки Firefox (Zen и Waterfox пойманы в отчёте #116, 25.12): каждый хранит
        // prefs.js в своей папке Profiles под %APPDATA%.
        ("Zen", Path.Combine("zen", "Profiles")),
        ("Waterfox", Path.Combine("Waterfox", "Profiles")),
        ("LibreWolf", Path.Combine("librewolf", "Profiles")),
        ("Floorp", Path.Combine("Floorp", "Profiles")),
    ];

    /// <summary>Браузеры, у которых сейчас включён свой DNS.</summary>
    public static IReadOnlyList<BrowserDnsBypass> Scan() => Scan(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        FromPolicy);

    /// <summary>
    /// Тестируемая версия сканера с явными корнями <c>%LOCALAPPDATA%</c> / <c>%APPDATA%</c>
    /// и поставщиком политик реестра.
    /// </summary>
    internal static IReadOnlyList<BrowserDnsBypass> Scan(
        string local,
        string roaming,
        Func<string, (string Mode, string? Template)?> readPolicy)
    {
        var found = new List<BrowserDnsBypass>();

        foreach (var (name, folders, policy) in Chromium)
        {
            if (policy is not null && readPolicy(policy) is { } forced)
            {
                if (forced.Mode == "secure")
                    found.Add(new(name, forced.Template, "включено политикой организации — выключает администратор"));

                continue;
            }

            // Opera и Opera GX держат Local State в Roaming, остальные — в Local.
            string? state = null;
            foreach (var folder in folders)
            {
                var localState = Path.Combine(local, folder, "Local State");
                if (File.Exists(localState))
                {
                    state = localState;
                    break;
                }

                var roamingState = Path.Combine(roaming, folder, "Local State");
                if (File.Exists(roamingState))
                {
                    state = roamingState;
                    break;
                }
            }

            if (state is not null && ChromiumSecure(SafeRead(state)) is { } template)
                found.Add(new(name, template, "Настройки → Конфиденциальность и безопасность → Использовать безопасный DNS"));
        }

        foreach (var (name, profilesFolder) in Gecko)
        {
            var profiles = Path.Combine(roaming, profilesFolder);

            if (!Directory.Exists(profiles))
                continue;

            // prefs.js лежит прямо в корне каждой папки профиля; SearchOption.AllDirectories
            // обходил бы тысячи файлов кэша и расширений.
            foreach (var dir in Directory.EnumerateDirectories(profiles))
            {
                var prefs = Path.Combine(dir, "prefs.js");

                if (File.Exists(prefs) && FirefoxTrr(SafeRead(prefs)) is { } trr)
                {
                    found.Add(new(name, trr, "Настройки → Приватность и защита → DNS через HTTPS"));
                    break;
                }
            }
        }

        return found;
    }

    /// <summary>Шаблон провайдера, если в Local State включён режим «безопасный».</summary>
    /// <returns><c>null</c> — режим не «безопасный»; пустая строка — включён, провайдер не записан.</returns>
    internal static string? ChromiumSecure(string? localState)
    {
        if (string.IsNullOrWhiteSpace(localState))
            return null;

        try
        {
            using var document = JsonDocument.Parse(localState);

            if (!document.RootElement.TryGetProperty("dns_over_https", out var doh)
                || !doh.TryGetProperty("mode", out var mode)
                || mode.GetString() != "secure")
            {
                return null;
            }

            return doh.TryGetProperty("templates", out var templates) ? templates.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Адрес DoH Firefox, если TRR включён (режим 2 — первым, 3 — только он).</summary>
    private static readonly Regex FirefoxTrrMode = new(
        @"user_pref\(""network\.trr\.mode"",\s*(\d+)\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly Regex FirefoxTrrUri = new(
        @"user_pref\(""network\.trr\.uri"",\s*""([^""]*)""\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly Regex FirefoxTrrCustomUri = new(
        @"user_pref\(""network\.trr\.custom_uri"",\s*""([^""]*)""\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly Regex FirefoxTrrUseOhttp = new(
        @"user_pref\(""network\.trr\.use_ohttp"",\s*true\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    internal static string? FirefoxTrr(string? prefs)
    {
        if (string.IsNullOrEmpty(prefs))
            return null;

        try
        {
            bool hasMode = prefs.Contains("network.trr.mode", StringComparison.Ordinal);
            string? modeValue = null;

            if (hasMode)
            {
                var mode = FirefoxTrrMode.Match(prefs);
                if (mode.Success)
                    modeValue = mode.Groups[1].Value;
            }

            // Режим 2 (первым) или 3 (только он) — явный DoH; у Waterfox Oblivious DoH
            // (network.trr.use_ohttp = true) может быть записан без явного mode, но если
            // mode явно 0 или 5 (выключено) — не срабатываем.
            bool enabled = modeValue is ("2" or "3")
                || (modeValue is null && prefs.Contains("network.trr.use_ohttp", StringComparison.Ordinal) && FirefoxTrrUseOhttp.IsMatch(prefs));

            if (!enabled)
                return null;

            if (prefs.Contains("network.trr.uri", StringComparison.Ordinal))
            {
                var uri = FirefoxTrrUri.Match(prefs);
                if (uri.Success && !string.IsNullOrWhiteSpace(uri.Groups[1].Value))
                    return uri.Groups[1].Value;
            }

            if (prefs.Contains("network.trr.custom_uri", StringComparison.Ordinal))
            {
                var custom = FirefoxTrrCustomUri.Match(prefs);
                if (custom.Success && !string.IsNullOrWhiteSpace(custom.Groups[1].Value))
                    return custom.Groups[1].Value;
            }

            return "";
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static (string Mode, string? Template)? FromPolicy(string key)
    {
        // Политики браузеров в реестре существуют только на Windows.
        if (!OperatingSystem.IsWindows())
            return null;

        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var policy = hive.OpenSubKey(key);

                if (policy?.GetValue("DnsOverHttpsMode") is string mode)
                    return (mode, policy.GetValue("DnsOverHttpsTemplates") as string);
            }
            catch (Exception)
            {
                // Ветка закрыта правами — политики, значит, не видно, и судим по файлу.
            }
        }

        return null;
    }

    /// <summary>
    /// Читает файл, который браузер может держать открытым.
    /// </summary>
    private static string? SafeRead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            return reader.ReadToEnd();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
