namespace NetZapret.Core.Rules;

/// <summary>
/// Компактный регистронезависимый индекс доменных зон и точных имён с поиском по
/// <see cref="ReadOnlySpan{T}"/> без выделения подстрок и массивов хвостов.
/// </summary>
/// <remarks>
/// Используется в <see cref="ZoneIndex"/>, <see cref="RoutingRule"/> (списки доменов до
/// 117 тысяч записей) и ленивом доменном индексе <see cref="RuleEngine"/>. Вместо
/// <see cref="Dictionary{TKey, TValue}"/> (в .NET 8 не поддерживающего span-поиск без
/// аллокации <c>string</c>) хранит плоскую хеш-таблицу с открытой адресацией.
/// </remarks>
internal sealed class DomainTrie
{
    private struct Entry
    {
        public string? Key;
        public int Hash;
        public int Value;
    }

    private Entry[] _entries;
    private int _mask;
    private int _count;
    private int _growAt;

    public DomainTrie(int capacity = 16)
    {
        int size = NextPowerOfTwo(Math.Max(16, (int)(capacity / 0.65) + 1));
        _entries = new Entry[size];
        _mask = size - 1;
        _growAt = (int)(size * 0.65);
    }

    public int Count => _count;

    /// <summary>
    /// Добавляет домен со значением <paramref name="value"/>, если его ещё нет.
    /// Возвращает <c>true</c>, если запись добавлена.
    /// </summary>
    public bool TryAdd(string domain, int value = 0)
    {
        if (string.IsNullOrEmpty(domain))
            return false;

        if (_count >= _growAt)
            Resize();

        int hash = HashOrdinalIgnoreCase(domain.AsSpan());
        int idx = hash & _mask;

        while (true)
        {
            ref var entry = ref _entries[idx];
            if (entry.Key is null)
            {
                entry.Key = domain;
                entry.Hash = hash;
                entry.Value = value;
                _count++;
                return true;
            }

            if (entry.Hash == hash && domain.Equals(entry.Key, StringComparison.OrdinalIgnoreCase))
                return false;

            idx = (idx + 1) & _mask;
        }
    }

    /// <summary>
    /// Добавляет домен со значением <paramref name="value"/> либо уменьшает уже хранимое
    /// значение до <see cref="Math.Min(int, int)"/>.
    /// </summary>
    public void AddMin(string domain, int value)
    {
        if (string.IsNullOrEmpty(domain))
            return;

        if (_count >= _growAt)
            Resize();

        int hash = HashOrdinalIgnoreCase(domain.AsSpan());
        int idx = hash & _mask;

        while (true)
        {
            ref var entry = ref _entries[idx];
            if (entry.Key is null)
            {
                entry.Key = domain;
                entry.Hash = hash;
                entry.Value = value;
                _count++;
                return;
            }

            if (entry.Hash == hash && domain.Equals(entry.Key, StringComparison.OrdinalIgnoreCase))
            {
                if (value < entry.Value)
                    entry.Value = value;
                return;
            }

            idx = (idx + 1) & _mask;
        }
    }

    /// <summary>Копирует все домены в <paramref name="target"/> с индексом правила <paramref name="ruleIndex"/>.</summary>
    public void CopyMinInto(DomainTrie target, int ruleIndex)
    {
        var entries = _entries;
        for (int i = 0; i < entries.Length; i++)
        {
            var key = entries[i].Key;
            if (key is not null)
                target.AddMin(key, ruleIndex);
        }
    }

    /// <summary>Точный регистронезависимый поиск без аллокаций.</summary>
    public bool TryGetExact(ReadOnlySpan<char> domain, out int value)
    {
        if (_count == 0 || domain.IsEmpty)
        {
            value = -1;
            return false;
        }

        int hash = HashOrdinalIgnoreCase(domain);
        var entries = _entries;
        int mask = _mask;
        int idx = hash & mask;

        while (true)
        {
            ref readonly var entry = ref entries[idx];
            if (entry.Key is null)
            {
                value = -1;
                return false;
            }

            if (entry.Hash == hash && domain.Equals(entry.Key.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                value = entry.Value;
                return true;
            }

            idx = (idx + 1) & mask;
        }
    }

    /// <summary>Есть ли в индексе само имя или любой его хвост после точки.</summary>
    public bool ContainsCovering(ReadOnlySpan<char> host)
    {
        if (_count == 0 || host.IsEmpty)
            return false;

        if (TryGetExact(host, out _))
            return true;

        var rest = host;
        while (true)
        {
            int dot = rest.IndexOf('.');
            if (dot < 0)
                return false;

            rest = rest[(dot + 1)..];
            if (!rest.IsEmpty && TryGetExact(rest, out _))
                return true;
        }
    }

    /// <summary>
    /// Наименьшее значение среди самого имени и всех его хвостов после точки;
    /// <c>-1</c>, если ни одна зона не покрывает имя.
    /// </summary>
    public int FirstCovering(ReadOnlySpan<char> host)
    {
        if (_count == 0 || host.IsEmpty)
            return -1;

        int best = TryGetExact(host, out var at) ? at : -1;
        var rest = host;

        while (true)
        {
            int dot = rest.IndexOf('.');
            if (dot < 0)
                return best;

            rest = rest[(dot + 1)..];
            if (!rest.IsEmpty && TryGetExact(rest, out at) && (best < 0 || at < best))
                best = at;
        }
    }

    private void Resize()
    {
        var old = _entries;
        int newSize = old.Length << 1;
        var next = new Entry[newSize];
        int mask = newSize - 1;

        for (int i = 0; i < old.Length; i++)
        {
            var entry = old[i];
            if (entry.Key is null)
                continue;

            int idx = entry.Hash & mask;
            while (next[idx].Key is not null)
                idx = (idx + 1) & mask;

            next[idx] = entry;
        }

        _entries = next;
        _mask = mask;
        _growAt = (int)(newSize * 0.65);
    }

    private static int HashOrdinalIgnoreCase(ReadOnlySpan<char> span) =>
        string.GetHashCode(span, StringComparison.OrdinalIgnoreCase);

    private static int NextPowerOfTwo(int value)
    {
        int n = 16;
        while (n < value && n < (1 << 30))
            n <<= 1;
        return n;
    }
}
