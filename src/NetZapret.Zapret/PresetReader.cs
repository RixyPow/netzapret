using System.Net;

namespace NetZapret.Zapret;

/// <summary>
/// Читает пресеты winws2 и списки, на которые они ссылаются.
/// </summary>
public sealed class PresetReader
{
    private const string SectionSeparator = "--new";

    /// <summary>
    /// Перечисляет пресеты в каталоге, разбирая каждый целиком.
    /// </summary>
    /// <remarks>
    /// Файлы небольшие — десятки килобайт, — поэтому отдельный «быстрый» режим
    /// разбора только шапки усложнил бы код без выигрыша.
    /// </remarks>
    public IReadOnlyList<ZapretPreset> List(string presetDirectory) =>
        Directory.Exists(presetDirectory)
            ? Read(Directory.EnumerateFiles(presetDirectory, "*.txt").OrderBy(p => p).ToList())
            : [];

    /// <summary>
    /// Читает названные файлы пресетов.
    /// </summary>
    /// <remarks>
    /// Списком файлов, а не каталогом: встроенные пресеты Zapret берутся
    /// поимённо — их там больше сотни, и показывать все значило бы утопить
    /// в переборных вариантах те, между которыми человек выбирает.
    /// Повторы отсеиваются по пути, а не по названию: два разных файла
    /// вправе объявлять одно имя, и решать за человека, который из них
    /// лишний, мы не беремся.
    /// </remarks>
    public IReadOnlyList<ZapretPreset> Read(IReadOnlyList<string> presetFiles)
    {
        var presets = new List<ZapretPreset>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in presetFiles)
        {
            if (!seen.Add(Path.GetFullPath(path)))
                continue;

            try
            {
                presets.Add(Load(path));
            }
            catch (IOException)
            {
                // Нечитаемый файл не должен ронять перечисление остальных.
            }
        }

        return presets;
    }

    public ZapretPreset Load(string presetPath)
    {
        var lines = File.ReadAllLines(presetPath);

        string? description = null;
        string? builtinVersion = null;
        string? iconColor = null;
        string? headerName = null;

        var globals = new List<string>();
        var sections = new List<ZapretSection>();
        var current = new List<string>();
        bool seenSeparator = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();

            if (line.Length == 0)
                continue;

            if (line.StartsWith('#'))
            {
                ReadMetadata(line, ref headerName, ref description, ref builtinVersion, ref iconColor);
                continue;
            }

            foreach (var argument in Arguments(line))
            {
                if (argument.Equals(SectionSeparator, StringComparison.OrdinalIgnoreCase))
                {
                    if (!seenSeparator)
                    {
                        // Всё до первого --new — глобальные ключи.
                        globals.AddRange(current);
                        seenSeparator = true;
                    }
                    else if (current.Count > 0)
                    {
                        sections.Add(BuildSection(current));
                    }

                    current = new List<string>();
                    continue;
                }

                current.Add(argument);
            }
        }

        // Хвост после последнего --new.
        if (current.Count > 0)
        {
            if (seenSeparator)
                sections.Add(BuildSection(current));
            else
                globals.AddRange(current);
        }

        return new ZapretPreset
        {
            Name = headerName ?? Path.GetFileNameWithoutExtension(presetPath),
            FilePath = presetPath,
            Description = description,
            BuiltinVersion = builtinVersion,
            IconColor = iconColor,
            GlobalArguments = globals,
            Sections = sections,
        };
    }

    private static void ReadMetadata(
        string line,
        ref string? name,
        ref string? description,
        ref string? builtinVersion,
        ref string? iconColor)
    {
        var body = line.TrimStart('#').Trim();
        int colon = body.IndexOf(':');

        if (colon <= 0)
            return;

        var key = body[..colon].Trim();
        var value = body[(colon + 1)..].Trim();

        if (value.Length == 0)
            return;

        // Только известные ключи: обычные комментарии внутри пресета тоже
        // содержат двоеточия и метаданными не являются.
        switch (key.ToLowerInvariant())
        {
            case "preset":
                name ??= value;
                break;
            case "description":
                description ??= value;
                break;
            case "builtinversion":
                builtinVersion ??= value;
                break;
            case "iconcolor":
                iconColor ??= value;
                break;
        }
    }

    /// <summary>
    /// Ключи одной строки пресета: обычно один, но бывает и несколько.
    /// </summary>
    /// <remarks>
    /// В пресетах Zapret GUI «white sni (circular)» и «shadow probes (circular)»
    /// (08.10) пара рецептов одной стратегии стоит на одной строке:
    /// <c>--lua-desync=fake:…:strategy=25 --lua-desync=multidisorder:…:strategy=25</c>.
    /// Строка целиком уходила в winws2 одним ключом, и номер стратегии доезжал
    /// как «25 --lua-desync=multidisorder…» — «circular: strategy number … is
    /// invalid», рецепт не работал. Делится там, где после пробела начинается
    /// новый ключ: «--» и буква. Названия секций с пробелами («Все сайты
    /// (айпи)») так не режутся — в них нет « --».
    /// </remarks>
    private static readonly System.Text.RegularExpressions.Regex ArgumentSplitter =
        new(@"\s+(?=--[A-Za-z])", System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static IEnumerable<string> Arguments(string line) =>
        ArgumentSplitter.Split(line)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0);

    private static ZapretSection BuildSection(IReadOnlyList<string> arguments)
    {
        string name = string.Empty;
        var hostLists = new List<string>();
        var inlineDomains = new List<string>();
        var ipSets = new List<string>();
        var recipes = new List<string>();

        foreach (var argument in arguments)
        {
            var (key, value) = SplitArgument(argument);

            switch (key)
            {
                case "--name":
                    name = value ?? string.Empty;
                    break;

                case "--hostlist":
                    if (value is not null)
                        hostLists.Add(value);
                    break;

                case "--hostlist-domains":
                    if (value is not null)
                    {
                        inlineDomains.AddRange(value.Split(
                            ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    }

                    break;

                case "--ipset":
                    if (value is not null)
                        ipSets.Add(value);
                    break;

                case "--lua-desync":
                    if (value is not null)
                        recipes.Add(value);
                    break;
            }
        }

        bool isPassThrough = recipes.Count > 0
            && recipes.All(r => r.Equals("pass", StringComparison.OrdinalIgnoreCase));

        return new ZapretSection
        {
            Name = name,
            HostListPaths = hostLists,
            InlineDomains = inlineDomains,
            IpSetPaths = ipSets,
            DesyncRecipes = recipes,
            IsPassThrough = isPassThrough,
            RawArguments = arguments.ToList(),
        };
    }

    private static (string Key, string? Value) SplitArgument(string argument)
    {
        int equals = argument.IndexOf('=');

        return equals < 0
            ? (argument.Trim(), null)
            : (argument[..equals].Trim(), argument[(equals + 1)..].Trim());
    }

    /// <summary>
    /// Собирает домены, которые пресет покрывает десинком.
    /// </summary>
    /// <param name="preset">Разобранный пресет.</param>
    /// <param name="zapretRoot">Корень установки Zapret — относительно него заданы пути списков.</param>
    /// <param name="includePassThrough">
    /// Включать ли секции с <c>--lua-desync=pass</c>. По умолчанию нет: такие
    /// сервисы работают сами, десинком не покрыты и в исключениях не нуждаются.
    /// </param>
    public IReadOnlySet<string> CollectCoveredDomains(
        ZapretPreset preset,
        string zapretRoot,
        bool includePassThrough = false)
    {
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sections = includePassThrough ? preset.Sections : preset.ActiveSections;

        foreach (var section in sections)
        {
            foreach (var domain in HostListReader.Parse(section.InlineDomains))
                domains.Add(domain);

            foreach (var relative in section.HostListPaths)
            {
                if (!seenFiles.Add(relative.Replace('\\', '/')))
                    continue;

                foreach (var domain in HostListReader.Parse(ReadListFile(zapretRoot, relative)))
                    domains.Add(domain);
            }
        }

        return domains;
    }

    /// <summary>
    /// Собирает адреса и подсети, которые пресет покрывает десинком.
    /// </summary>
    /// <remarks>
    /// Это прямой источник для <c>route_exclude_address</c> у TUN-инбаунда
    /// sing-box: такой трафик обязан идти мимо туннеля, иначе WinDivert увидит
    /// переоткрытый сокет вместо исходного потока и часть рецептов перестанет
    /// работать. См. docs/coexistence.md.
    /// </remarks>
    public IReadOnlyList<string> CollectCoveredAddresses(
        ZapretPreset preset,
        string zapretRoot,
        bool includePassThrough = false)
    {
        var addresses = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sections = includePassThrough ? preset.Sections : preset.ActiveSections;

        foreach (var section in sections)
        {
            foreach (var relative in section.IpSetPaths)
            {
                if (!seenFiles.Add(relative.Replace('\\', '/')))
                    continue;

                foreach (var line in ReadListFile(zapretRoot, relative))
                {
                    var cidr = NormalizeCidr(line);
                    if (cidr is not null && seen.Add(cidr))
                        addresses.Add(cidr);
                }
            }
        }

        return addresses;
    }

    /// <summary>
    /// Читает файл списка: по записи на строку, комментарии с <c>#</c> и пустые
    /// строки пропускаются.
    /// </summary>
    private static IEnumerable<string> ReadListFile(string zapretRoot, string relativePath)
    {
        var path = Path.Combine(zapretRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(path))
            yield break;

        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();

            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            // В строке может быть комментарий после значения.
            int comment = line.IndexOf('#');
            if (comment > 0)
                line = line[..comment].Trim();

            if (line.Length > 0)
                yield return line;
        }
    }

    /// <summary>
    /// Приводит запись ipset к виду CIDR. Голый адрес получает полную маску:
    /// sing-box принимает в <c>route_exclude_address</c> только префиксы.
    /// </summary>
    private static string? NormalizeCidr(string value)
    {
        var text = value.Trim();

        if (text.Contains('/'))
        {
            var slash = text.IndexOf('/');
            if (!IPAddress.TryParse(text[..slash], out var addr) || !int.TryParse(text[(slash + 1)..], out int prefix))
                return null;

            bool isV6 = addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            int max = isV6 ? 128 : 32;
            if (prefix < 0 || prefix > max)
                return null;

            if (isV6 && addr.ScopeId != 0)
                return $"{new IPAddress(addr.GetAddressBytes())}/{prefix}";

            return text;
        }

        if (!IPAddress.TryParse(text, out var address))
            return null;

        bool v6 = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        int bits = v6 ? 128 : 32;
        if (v6 && address.ScopeId != 0)
            address = new IPAddress(address.GetAddressBytes());

        return $"{address}/{bits}";
    }
}
