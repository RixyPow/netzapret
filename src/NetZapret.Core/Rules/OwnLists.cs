using System.Text;

namespace NetZapret.Core.Rules;

/// <summary>
/// Свои списки имён — файлы в <c>config/lists/own/</c>.
/// </summary>
/// <remarks>
/// <para>
/// Свой домен — одна строка <c>domain: "*.example.com"</c> в rules.user.yaml,
/// и так остаётся, пока человек сам не попросит файл: ссылка «список»
/// у своего домена предлагает его завести, с названием на выбор. Тогда
/// правило переходит на hostlist этого файла, как у части сервиса, и к нему
/// можно дописать другие имена того же сайта. Убрали — убрался и файл.
/// </para>
/// <para>
/// Сам файл не заводится (владелец, 26.09): одно и то же имя в двух
/// файлах — два правила, спорящих о нём, и заводить второе без спроса
/// значит плодить спор, о котором человек не знает. Поэтому только
/// по просьбе, и окно создания называет список, с которым будет спор.
/// </para>
/// <para>
/// Папка отдельная, и это не порядок ради порядка. Файлы личные — в git
/// им нельзя (.gitignore), а build.cmd и pack.cmd копируют только
/// <c>config\lists\*.txt</c> без подпапок, так что в поставку и к движку
/// Zapret свои списки не уезжают. И по папке движок узнаёт, что список
/// свой, — см. <see cref="RuleEngine.Tier"/>.
/// </para>
/// </remarks>
public static class OwnLists
{
    /// <summary>Папка своих списков, в том виде, в каком путь пишется в правило.</summary>
    public const string Folder = "config/lists/own/";

    /// <summary>Путь списка с этим названием — значение правила.</summary>
    public static string PathFor(string name) => Folder + name + ".txt";

    /// <summary>Свой ли это список (без обхода каталога через «..» и абсолютных путей).</summary>
    public static bool IsOwn(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var normalized = value.Replace('\\', '/');
        if (!normalized.StartsWith(Folder, StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = normalized[Folder.Length..];
        if (rest.Length == 0 || rest.StartsWith('/') || rest.Contains(':'))
            return false;

        foreach (var segment in rest.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                return false;
        }

        return true;
    }

    /// <summary>Название списка — имя файла без расширения.</summary>
    public static string NameOf(string value) =>
        System.IO.Path.GetFileNameWithoutExtension(value.Replace('\\', '/'));

    /// <summary>
    /// Название, годное для файла; <c>null</c> — не годится.
    /// </summary>
    /// <remarks>
    /// Буквы, цифры, точка, дефис и подчёркивание — чтобы имя файла читалось
    /// одинаково в Проводнике, в yaml и в командной строке. Пробелы
    /// становятся дефисами: «мои сайты» — законное желание, а не ошибка.
    /// </remarks>
    public static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var trimmed = name.Trim().ToLowerInvariant().Replace(' ', '-');

        if (trimmed.EndsWith(".txt", StringComparison.Ordinal))
            trimmed = trimmed[..^4];

        if (trimmed.Length == 0 || trimmed.Length > 64 || trimmed.Trim('.').Length == 0 || trimmed.EndsWith('.'))
            return null;

        var stem = trimmed.Split('.', 2)[0];
        if (IsReservedDeviceName(stem))
            return null;

        return trimmed.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_')
            ? trimmed
            : null;
    }

    private static bool IsReservedDeviceName(string stem) =>
        stem.Equals("con", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("prn", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("aux", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("nul", StringComparison.OrdinalIgnoreCase)
        || (stem.Length == 4
            && (stem.StartsWith("com", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("lpt", StringComparison.OrdinalIgnoreCase))
            && stem[3] is >= '1' and <= '9');

    /// <summary>Есть ли уже список с таким названием.</summary>
    public static bool Exists(string name, string? root = null) =>
        TryFull(PathFor(name), root, out var full) && File.Exists(full);

    /// <summary>
    /// Заводит список с названием <paramref name="name"/> и именами в нём.
    /// </summary>
    /// <returns>Значение правила — путь к списку.</returns>
    /// <exception cref="IOException">Список с таким названием уже есть.</exception>
    /// <remarks>
    /// Существующий не переписывается: в нём могут быть имена, дописанные
    /// руками. Имена пишутся без звёздочки — файловый список сам покрывает
    /// поддомены, у winws2 это «subdomains auto apply», у нашего
    /// сопоставления то же; прежнее «*.example.com» означало ровно это.
    /// </remarks>
    public static string Create(string name, IEnumerable<string> domains, string? root = null)
    {
        var value = PathFor(name);
        if (!TryFull(value, root, out var full))
            throw new ArgumentException($"Недопустимое название списка «{name}».", nameof(name));

        if (File.Exists(full))
            throw new IOException($"Список «{name}» уже есть.");

        var body = new StringBuilder(Header(name));

        foreach (var domain in domains)
            body.Append(domain.Trim().TrimStart('*', '.')).Append("\r\n");

        AtomicFile.WriteAllText(full, body.ToString());
        return value;
    }

    /// <summary>
    /// Дописывает новые записи в существующий свой список (без дублей, сохраняя
    /// прежние строки и комментарии), либо заводит новый, если файла ещё нет.
    /// </summary>
    /// <returns>Путь правила, сколько новых записей добавлено и существовал ли файл раньше.</returns>
    public static (string Path, int Added, bool Existed) AppendOrCreate(
        string name,
        IEnumerable<string> entries,
        string? root = null)
    {
        var value = PathFor(name);
        if (!TryFull(value, root, out var full))
            throw new ArgumentException($"Недопустимое название списка «{name}».", nameof(name));

        var incoming = entries
            .Select(e => e.Trim().TrimStart('*', '.'))
            .Where(e => e.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!File.Exists(full))
        {
            Create(name, incoming, root);
            return (value, incoming.Count, false);
        }

        var existing = new HashSet<string>(Names(value, root), StringComparer.OrdinalIgnoreCase);
        var toAdd = incoming.Where(e => !existing.Contains(e)).ToList();

        if (toAdd.Count == 0)
            return (value, 0, true);

        var current = File.ReadAllText(full);
        var body = new StringBuilder(current);

        if (body.Length > 0 && body[^1] != '\n')
            body.Append("\r\n");

        foreach (var entry in toAdd)
            body.Append(entry).Append("\r\n");

        AtomicFile.WriteAllText(full, body.ToString());
        return (value, toAdd.Count, true);
    }

    /// <summary>Шапка своего списка — одна и у заведённого здесь, и у привезённого пакетом (<see cref="RouteBundles"/>).</summary>
    internal static string Header(string name) =>
        $"# Свой список: {name}.\r\n"
        + "#\r\n"
        + "# Имена по одному в строке, поддомены покрываются сами.\r\n"
        + "# Правка действует со следующего запуска движков. Уберёте\r\n"
        + "# его в «Маршрутах» — удалится и этот файл.\r\n";

    /// <summary>
    /// Имена из своего списка — строки без комментариев и звёздочек.
    /// </summary>
    /// <remarks>
    /// Свой формат, свой разбор: файл заводит программа, и читать его
    /// через разбор списков Zapret незачем — ссылок на чужую установку
    /// в нём не бывает.
    /// </remarks>
    public static IReadOnlyList<string> Names(string value, string? root = null)
    {
        try
        {
            if (!TryFullReadable(value, root, out var full) || !File.Exists(full))
                return [];

            return File.ReadAllLines(full)
                .Select(line => line.Split('#')[0].Trim().TrimStart('*', '.'))
                .Where(line => line.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Подпись строки проверки у своего домена.</summary>
    public const string DomainLabel = "свой домен";

    /// <summary>Подпись строки, когда проверяют одно имя, вписанное руками.</summary>
    public const string NameLabel = "своё имя";

    /// <summary>Начало подписи строки проверки у своего списка.</summary>
    public const string ListLabelPrefix = "свой · ";

    /// <summary>
    /// Добавлено ли имя человеком, судя по подписи строки проверки.
    /// </summary>
    /// <remarks>
    /// Нужно проверке, чтобы не прятать такое имя в «маркеры зон». У имени
    /// из каталога нет записи A — значит, оно покрывает зону (scdn.co).
    /// У своего — значит, опечатка или сайт закрылся, и сказать об этом надо
    /// строкой в таблице. 26.09 так пропали из отчёта haram.baby и haram.bitch.
    /// </remarks>
    public static bool IsOwnTarget(string? label) =>
        label is not null
        && (label == DomainLabel
            || label.StartsWith(ListLabelPrefix, StringComparison.Ordinal)
            || label == NameLabel);

    /// <summary>
    /// Что из своего проверять в «Проверке блокировок»: имя и подпись строки.
    /// </summary>
    /// <param name="perList">Сколько имён брать со своего списка — как с части сервиса.</param>
    /// <remarks>
    /// <para>
    /// Владелец 26.09: «всё, что мы добавляем, должно быть и в блокчеке, на то
    /// и смысл». Проверка брала имена только из каталога сервисов, и свой
    /// список «harambaby» в отчёте не появился — хотя маршрут на него был.
    /// </para>
    /// <para>
    /// Свой домен — одним именем. Свой список — первыми <paramref name="perList"/>
    /// именами, как часть сервиса: быстрая берёт одно, полная — два.
    /// Выключенные записи не проверяются: маршрута у них нет.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<(string Host, string Label)> CheckTargets(
        UserRulesFile file,
        int perList,
        string? root = null)
    {
        var targets = new List<(string, string)>();

        foreach (var entry in file.Entries.Where(e => e.Enabled && !e.Off))
        {
            if (entry.Match == MatchKind.Domain)
            {
                var host = entry.Value.Trim().TrimStart('*', '.');

                if (host.Contains('.'))
                    targets.Add((host, DomainLabel));
            }
            else if (entry.Match == MatchKind.HostList && IsOwn(entry.Value))
            {
                var label = ListLabelPrefix + NameOf(entry.Value);

                // Адреса и подсети — мимо: проверка стучится по имени, а свой
                // список с 0.16.0 бывает смешанным. 14.10 адреса маршрута
                // программы repo.exe (82.117.225.0/24) попали в отчёт строками
                // «нет адреса у имени».
                foreach (var host in Names(entry.Value, root).Where(n => n.Contains('.') && !IsAddress(n)).Take(perList))
                    targets.Add((host, label));
            }
        }

        return targets;
    }

    /// <summary>Адрес или подсеть, а не имя: 82.117.225.0/24, 2a02:e00::1.</summary>
    private static bool IsAddress(string value) =>
        System.Net.IPAddress.TryParse(value.Split('/')[0].Trim(), out _);

    /// <summary>Удаляет файл своего списка; чужой путь не трогает.</summary>
    public static void Delete(string value, string? root = null)
    {
        if (!TryFull(value, root, out var full))
            return;

        try
        {
            if (File.Exists(full))
                File.Delete(full);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static bool TryFull(string value, string? root, out string full)
    {
        full = string.Empty;

        if (!IsOwn(value))
            return false;

        try
        {
            var baseRoot = System.IO.Path.GetFullPath(root ?? Directory.GetCurrentDirectory());
            var ownRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseRoot, Folder));

            if (!ownRoot.EndsWith(System.IO.Path.DirectorySeparatorChar))
                ownRoot += System.IO.Path.DirectorySeparatorChar;

            var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseRoot, value));

            if (!candidate.StartsWith(ownRoot, StringComparison.OrdinalIgnoreCase))
                return false;

            full = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Безопасное разрешение пути для чтения списка (<see cref="Names"/>):
    /// допускает не только <c>config/lists/own/</c>, но и списки программ/каталога внутри корня,
    /// при этом запрещает переходы «..», абсолютные пути и выход за пределы корня.
    /// </summary>
    private static bool TryFullReadable(string value, string? root, out string full)
    {
        full = string.Empty;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var normalized = value.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            return false;

        foreach (var segment in normalized.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                return false;
        }

        try
        {
            var baseRoot = System.IO.Path.GetFullPath(root ?? Directory.GetCurrentDirectory());
            var baseWithSep = baseRoot.EndsWith(System.IO.Path.DirectorySeparatorChar)
                ? baseRoot
                : baseRoot + System.IO.Path.DirectorySeparatorChar;

            var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseRoot, value));

            if (!candidate.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
                return false;

            full = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
