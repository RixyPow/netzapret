using System.Net;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Zapret;

/// <summary>
/// Автоматический десинк SNI для прямых зарубежных DoH/DoT-резолверов в <c>winws2</c>.
/// </summary>
/// <remarks>
/// <para>
/// Записывает домены <c>tls.server_name</c> активных прямых шифрованных резолверов в
/// <c>runtime/desync-doh.txt</c> (исключая российские резолверы вроде Яндекса и BI.ZONE)
/// и формирует свой профиль <see cref="OwnDesyncProfile"/> с проверенным рецептом
/// разреза TLS SNI без подделки пакетов, совместимым с активным пресетом и TUN.
/// </para>
/// </remarks>
public static class DohDesync
{
    /// <summary>Путь к авто-списку SNI прямого DoH/DoT.</summary>
    public static string DefaultListPath => Path.Combine("runtime", "desync-doh.txt");

    /// <summary>Имя профиля в командной строке <c>winws2</c> (<c>--name=NetZapret: прямой DoH</c>).</summary>
    public const string ProfileName = "прямой DoH";

    /// <summary>
    /// Извлекает уникальные зарубежные SNI прямых DoH/DoT-резолверов и нужные TCP-порты
    /// (<c>443</c> для DoH, <c>853</c> для DoT). Российские резолверы и зоны <c>.ru/.su/.рф</c> исключаются.
    /// </summary>
    public static (IReadOnlyList<string> Domains, string Ports) CollectTargets(IEnumerable<DohEndpoint> endpoints)
    {
        var domains = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var portSet = new SortedSet<int>();

        foreach (var endpoint in endpoints)
        {
            if (endpoint.IsRussian)
                continue;

            var type = (endpoint.Type ?? string.Empty).Trim().ToLowerInvariant();
            if (type is not ("https" or "tls"))
                continue;

            var sni = (endpoint.ServerName ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
            if (sni.Length == 0 || !sni.Contains('.') || IPAddress.TryParse(sni, out _)
                || sni.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')))
            {
                continue;
            }

            if (RuZones.Covers(sni))
                continue;

            int port = endpoint.Port is > 0 and <= 65535
                ? endpoint.Port.Value
                : type == "tls" ? 853 : 443;
            portSet.Add(port);

            if (seen.Add(sni))
                domains.Add(sni);
        }

        string ports = portSet.Count > 0
            ? string.Join(',', portSet)
            : "443";

        return (domains, ports);
    }

    /// <summary>
    /// Подбирает безопасный рабочий рецепт разреза TLS SNI для <paramref name="preset"/>.
    /// Сначала ищет чистые рецепты без подделок (<c>multidisorder</c> и др. из каталога),
    /// чтобы не конфликтовать с TUN, затем — первую рабочую секцию пресета.
    /// </summary>
    public static IReadOnlyList<string> PickSteps(
        ZapretPreset preset,
        IReadOnlyDictionary<string, string>? providers = null)
    {
        // 1. Предпочитаем чистый разрез SNI без fake-пакетов (уживается с TUN, см. RecipeCatalog).
        foreach (var candidate in RecipeCatalog.All)
        {
            if (candidate.Id == RecipeCatalog.Pass || candidate.Fakes)
                continue;

            var lookup = RecipeResolver.Find(preset, candidate.Id, providers);
            if (lookup.Runnable)
                return lookup.Steps;
        }

        // 2. Любой другой рабочий рецепт каталога (кроме pass).
        foreach (var candidate in RecipeCatalog.All)
        {
            if (candidate.Id == RecipeCatalog.Pass)
                continue;

            var lookup = RecipeResolver.Find(preset, candidate.Id, providers);
            if (lookup.Runnable)
                return lookup.Steps;
        }

        // 3. Резерв: первая не-pass секция самого пресета.
        foreach (var recipe in DesyncRecipes.FromPresetFile(preset))
        {
            if (recipe.Steps.Count > 0 && !RecipeCatalog.IsPass(recipe.Steps))
                return recipe.Steps;
        }

        return [];
    }

    /// <summary>
    /// Атомарно обновляет <c>runtime/desync-doh.txt</c> и возвращает профиль <see cref="OwnDesyncProfile"/>
    /// для <c>winws2</c>, либо <c>null</c>, если авто-десинк выключен или целей нет.
    /// </summary>
    public static OwnDesyncProfile? WriteProfile(
        ZapretPreset preset,
        IEnumerable<DohEndpoint> endpoints,
        bool enabled,
        IReadOnlyDictionary<string, string>? providers = null,
        string? listPath = null)
    {
        var targetPath = listPath ?? DefaultListPath;

        if (!enabled)
        {
            WriteListFile(targetPath, []);
            return null;
        }

        var (domains, ports) = CollectTargets(endpoints);
        if (domains.Count == 0)
        {
            WriteListFile(targetPath, []);
            return null;
        }

        var steps = PickSteps(preset, providers);
        if (steps.Count == 0)
        {
            WriteListFile(targetPath, []);
            return null;
        }

        WriteListFile(targetPath, domains);

        return new OwnDesyncProfile
        {
            Name = ProfileName,
            Steps = steps,
            HostListPath = Path.GetFullPath(targetPath),
            Ports = ports,
        };
    }

    private static void WriteListFile(string path, IReadOnlyList<string> domains)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Авто-десинк прямого зарубежного DoH/DoT (NetZapret)");
        foreach (var domain in domains)
            sb.AppendLine(domain);

        AtomicFile.WriteAllText(path, sb.ToString());
    }
}
