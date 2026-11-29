using System.Globalization;
using System.Net;
using System.Text.Json;

namespace NetZapret.Linux;

/// <summary>Учёт сетевого состояния sing-box внутри выделенного блока Linux policy routing.</summary>
public sealed class RouteLease
{
    private const int LastOffset = 10;
    private readonly string _journalPath;
    private readonly string _interfaceName;
    private readonly int _tableIndex;
    private readonly int _ruleIndex;
    private readonly Func<string[], CancellationToken, Task<string>> _ip;
    private bool _preflightPassed;

    public RouteLease(string stateDirectory, string interfaceName, int tableIndex, int ruleIndex)
        : this(stateDirectory, interfaceName, tableIndex, ruleIndex,
            (arguments, token) => Command.RunAsync("ip", arguments, token))
    {
    }

    internal RouteLease(string stateDirectory, string interfaceName, int tableIndex, int ruleIndex,
        Func<string[], CancellationToken, Task<string>> ip)
    {
        if (string.IsNullOrEmpty(interfaceName) || interfaceName.Length > 15 || interfaceName[0] == '-'
            || interfaceName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))
            throw new ArgumentException("Некорректное имя TUN-интерфейса.", nameof(interfaceName));
        if (tableIndex < 256)
            throw new ArgumentOutOfRangeException(nameof(tableIndex), "Нужна выделенная таблица маршрутизации.");
        if (ruleIndex <= 0 || ruleIndex >= 32766 - LastOffset)
            throw new ArgumentOutOfRangeException(nameof(ruleIndex), "Блок правил должен предшествовать системной таблице main.");

        _journalPath = Path.Combine(stateDirectory, "route-lease.json");
        _interfaceName = interfaceName;
        _tableIndex = tableIndex;
        _ruleIndex = ruleIndex;
        _ip = ip;
    }

    public bool HasJournal => File.Exists(_journalPath);

    public async Task EnsureFreeAsync(CancellationToken token)
    {
        _preflightPassed = false;
        if (HasJournal)
            throw new InvalidOperationException("Сначала требуется очистить сохранённое сетевое состояние.");

        if (await FindLinkAsync(token) is not null)
            throw new InvalidOperationException($"Интерфейс {_interfaceName} уже существует.");
        if ((await ReadRulesAsync(token)).Any(IsReserved))
            throw new InvalidOperationException($"Занят блок правил {_ruleIndex}–{_ruleIndex + LastOffset} или таблица {_tableIndex}.");
        if (await HasRoutesAsync(token))
            throw new InvalidOperationException($"Таблица маршрутизации {_tableIndex} уже содержит маршруты.");

        _preflightPassed = true;
    }

    public async Task RecordAsync(CancellationToken token)
    {
        if (!_preflightPassed || HasJournal)
            throw new InvalidOperationException("Снимку сетевых правил должна предшествовать проверка свободных ресурсов.");

        var rules = (await ReadRulesAsync(token)).Where(IsReserved).ToArray();
        if (rules.Any(rule => !IsEngineRule(rule)) || rules.Distinct().Count() != rules.Length)
            throw new InvalidOperationException("В выделенном блоке обнаружены неизвестные или дублирующиеся правила.");

        var link = await FindLinkAsync(token);
        if (link is { IsTun: false } || link?.Alias is not null)
            throw new InvalidOperationException($"Интерфейс {_interfaceName} не является новым TUN NetZapret.");

        var alias = link is null ? null : $"netzapret:{Guid.NewGuid():N}";
        var journal = new Journal(NetworkScope.Namespace(), NetworkScope.BootId(), _interfaceName, _tableIndex, _ruleIndex,
            link?.Index, alias, rules);
        await WriteJournalAsync(journal, token);

        if (alias is not null)
            await _ip(["link", "set", "dev", _interfaceName, "alias", alias], token);
        _preflightPassed = false;
    }

    internal async Task<int?> OwnedInterfaceIndexAsync(CancellationToken token)
    {
        if (!HasJournal)
            return null;

        var journal = JsonSerializer.Deserialize<Journal>(await File.ReadAllTextAsync(_journalPath, token));
        if (journal is null || journal.InterfaceName != _interfaceName
            || journal.BootId != NetworkScope.BootId() || journal.NetworkNamespace != NetworkScope.Namespace())
            return null;

        var link = await FindLinkAsync(token);
        return link is { IsTun: true, Alias: not null } && link.Index == journal.LinkIndex && link.Alias == journal.LinkAlias
            ? link.Index
            : null;
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        _preflightPassed = false;
        if (!HasJournal)
            return;

        var journal = JsonSerializer.Deserialize<Journal>(await File.ReadAllTextAsync(_journalPath, token))
            ?? throw new InvalidDataException("Пустой журнал сетевых правил.");
        if (!Guid.TryParse(journal.BootId, out _))
            throw new InvalidDataException("Некорректный идентификатор загрузки в журнале.");
        if (journal.BootId != NetworkScope.BootId())
        {
            File.Delete(_journalPath);
            return;
        }

        if (journal.NetworkNamespace != NetworkScope.Namespace() || journal.InterfaceName != _interfaceName
            || journal.TableIndex != _tableIndex || journal.RuleIndex != _ruleIndex
            || journal.Rules is null || journal.Rules.Any(rule => !IsEngineRule(rule)))
            throw new InvalidDataException("Журнал сетевых правил не соответствует текущему запуску.");

        var rules = (await ReadRulesAsync(token)).Where(IsReserved).ToArray();
        // RTM_DELRULE не сравнивает некоторые неуказанные селекторы.
        // Соседнее неизвестное правило с тем же priority исключает безопасное удаление.
        if (rules.Except(journal.Rules).Any() || rules.Distinct().Count() != rules.Length)
            throw new InvalidOperationException("В выделенном блоке появились чужие правила. Журнал сохранён.");

        var link = await FindLinkAsync(token);
        if (link is not null && (!link.IsTun || link.Index != journal.LinkIndex
            || link.Alias is null || link.Alias != journal.LinkAlias))
            throw new InvalidOperationException($"Интерфейс {_interfaceName} принадлежит другому процессу. Журнал сохранён.");

        foreach (var rule in rules.OrderBy(rule => rule.Priority))
        {
            await _ip([rule.Family, "rule", "delete", "priority", Number(rule.Priority), .. rule.Selectors], token);
        }

        if (link is not null)
            await _ip(["link", "delete", "dev", _interfaceName], token);

        if ((await ReadRulesAsync(token)).Any(IsReserved) || await FindLinkAsync(token) is not null || await HasRoutesAsync(token))
            throw new InvalidOperationException("Часть сетевого состояния осталась после очистки. Журнал сохранён.");

        File.Delete(_journalPath);
    }

    private async Task<List<Rule>> ReadRulesAsync(CancellationToken token)
    {
        var rules = new List<Rule>();
        foreach (string family in new[] { "-4", "-6" })
        {
            string output = await _ip(["-N", family, "-o", "rule", "show"], token);
            foreach (string line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0 || !int.TryParse(line.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out int priority))
                    throw new InvalidDataException("Не удалось разобрать вывод ip rule.");

                var selectors = line[(colon + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Where(word => word is not ("[detached]" or "[unresolved]"));
                rules.Add(new Rule(family, priority, string.Join(' ', selectors)));
            }
        }
        return rules;
    }

    private bool IsReserved(Rule rule)
    {
        var selectors = rule.Selectors;
        return InBlock(rule.Priority) || HasPair(selectors, "lookup", Number(_tableIndex))
            || Enumerable.Range(_ruleIndex, LastOffset + 1).Any(priority => HasPair(selectors, "goto", Number(priority)));
    }

    private bool IsEngineRule(Rule rule)
    {
        // Селекторы сверены с Linux policy routing sing-box 1.14.3.
        // Неизвестные варианты требуют нового прогона стенда, прежде чем их можно удалять.
        string table = Number(_tableIndex);
        string last = Number(_ruleIndex + LastOffset);
        int offset = rule.Priority - _ruleIndex;
        string[] selectors = rule.Selectors;

        return (rule.Family, offset, selectors) switch
        {
            ("-4", 0, ["from", "all", "to", var network, "lookup", var actual]) =>
                actual == table && IsPrefix(network, System.Net.Sockets.AddressFamily.InterNetwork),
            ("-4", 1, ["from", "all", "lookup", var actual, "suppress_prefixlength", "0"]) => actual == table,
            ("-6", 0, ["from", "all", "lookup", var actual, "suppress_prefixlength", "0"]) => actual == table,
            ("-4", 2, ["not", "from", "all", "dport", "53", "lookup", "254", "suppress_prefixlength", "0"]) => true,
            ("-6", 1, ["not", "from", "all", "dport", "53", "lookup", "254", "suppress_prefixlength", "0"]) => true,
            ("-4" or "-6", 2, ["from", "all", "iif", var name, "goto", var target]) =>
                name == _interfaceName && target == last,
            ("-6", 2, ["from", "::/1" or "8000::/1", "iif", "lo", "goto", var target]) => target == last,
            ("-4", 3, ["not", "from", "all", "iif", "lo", "lookup", var actual]) => actual == table,
            ("-4", 3, ["from", var source, "iif", "lo", "lookup", var actual]) =>
                actual == table && (source == "0.0.0.0" || IsPrefix(source, System.Net.Sockets.AddressFamily.InterNetwork)),
            ("-6", 1, ["from", var source, "iif", "lo", "lookup", var actual]) =>
                actual == table && IsPrefix(source, System.Net.Sockets.AddressFamily.InterNetworkV6),
            ("-6", 3, ["from", "all", "lookup", var actual]) => actual == table,
            ("-4" or "-6", LastOffset, ["from", "all", "nop"]) => true,
            _ => false,
        };
    }

    private async Task<Link?> FindLinkAsync(CancellationToken token)
    {
        using var links = JsonDocument.Parse(await _ip(["-j", "-d", "link", "show"], token));
        foreach (var link in links.RootElement.EnumerateArray())
        {
            if (link.GetProperty("ifname").GetString() != _interfaceName)
                continue;
            bool isTun = link.TryGetProperty("linkinfo", out var info)
                && info.TryGetProperty("info_kind", out var kind) && kind.GetString() == "tun"
                && info.TryGetProperty("info_data", out var data)
                && data.TryGetProperty("type", out var type) && type.GetString() == "tun";
            string? alias = link.TryGetProperty("ifalias", out var aliasValue) ? aliasValue.GetString() : null;
            return new Link(link.GetProperty("ifindex").GetInt32(), isTun, alias);
        }
        return null;
    }

    private async Task<bool> HasRoutesAsync(CancellationToken token)
    {
        foreach (string family in new[] { "-4", "-6" })
        {
            using var routes = JsonDocument.Parse(await _ip(["-N", "-j", family, "route", "show", "table", "all"], token));
            if (routes.RootElement.EnumerateArray().Any(route => route.TryGetProperty("table", out var table) &&
                (table.ValueKind == JsonValueKind.String ? table.GetString() : table.GetRawText()) == Number(_tableIndex)))
                return true;
        }
        return false;
    }

    private async Task WriteJournalAsync(Journal journal, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();

        string temporary = _journalPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var file = new FileStream(temporary, new FileStreamOptions
            {
                Access = FileAccess.Write,
                Mode = FileMode.CreateNew,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                await JsonSerializer.SerializeAsync(file, journal, cancellationToken: token);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, _journalPath);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private bool InBlock(int priority) => priority >= _ruleIndex && priority <= _ruleIndex + LastOffset;

    private static bool HasPair(string[] parts, string key, string value)
    {
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i] == key && parts[i + 1] == value)
                return true;
        }
        return false;
    }

    private static bool IsPrefix(string value, System.Net.Sockets.AddressFamily family) =>
        IPNetwork.TryParse(value, out var network) && network.BaseAddress.AddressFamily == family;

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed record Rule(string Family, int Priority, string Description)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string[] Selectors => Description.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed record Link(int Index, bool IsTun, string? Alias);

    private sealed record Journal(string NetworkNamespace, string BootId, string InterfaceName, int TableIndex,
        int RuleIndex, int? LinkIndex, string? LinkAlias, Rule[] Rules);
}
