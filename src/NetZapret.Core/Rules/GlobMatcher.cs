namespace NetZapret.Core.Rules;

/// <summary>
/// Сопоставление по маске с <c>*</c> и <c>?</c>, регистронезависимое.
/// </summary>
/// <remarks>
/// <para>
/// Для доменов действует правило, привычное по конфигам прокси-клиентов:
/// маска <c>*.example.com</c> покрывает и сам <c>example.com</c>, потому что
/// иначе почти каждое правило приходилось бы писать двумя строками.
/// Если нужен строго поддомен — пишите <c>*.*.example.com</c> либо явный хост.
/// </para>
/// <para>
/// Сопоставление линейно по времени (<c>O(N + M)</c>) без движка регулярных выражений
/// и откатов (устойчиво к ReDoS на длинных строках и шаблонах вида <c>*a*a*a*a*b</c>).
/// </para>
/// </remarks>
public sealed class GlobMatcher
{
    private enum MatchMode
    {
        Exact,
        DomainSuffix,
        Wildcard,
    }

    private readonly MatchMode _mode;
    private readonly string _literal;
    private readonly string _pattern;
    private readonly bool _optionalDotPrefix;
    private readonly string[]? _segments;
    private readonly bool[]? _segmentHasQuestion;
    private readonly string[]? _dotPrefixSegments;
    private readonly bool[]? _dotPrefixHasQuestion;

    private GlobMatcher(
        MatchMode mode,
        string literal,
        string pattern,
        bool optionalDotPrefix = false,
        string[]? segments = null,
        bool[]? segmentHasQuestion = null,
        string[]? dotPrefixSegments = null,
        bool[]? dotPrefixHasQuestion = null)
    {
        _mode = mode;
        _literal = literal;
        _pattern = pattern;
        _optionalDotPrefix = optionalDotPrefix;
        _segments = segments;
        _segmentHasQuestion = segmentHasQuestion;
        _dotPrefixSegments = dotPrefixSegments;
        _dotPrefixHasQuestion = dotPrefixHasQuestion;
    }

    internal bool IsExact => _mode == MatchMode.Exact;

    internal bool IsDomainSuffix => _mode == MatchMode.DomainSuffix;

    internal string Literal => _literal;

    public static GlobMatcher Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new RuleConfigurationException("Пустой шаблон в правиле.");

        var trimmed = pattern.Trim();

        // Подавляющее большинство правил — точное имя (game.exe, example.com) либо
        // зона вида «*.example.com». Обходимся прямым сравнением строк без аллокаций.
        if (trimmed.IndexOfAny(['*', '?']) < 0)
            return new GlobMatcher(MatchMode.Exact, trimmed, trimmed);

        if (trimmed.StartsWith("*.", StringComparison.Ordinal)
            && trimmed.Length > 2
            && trimmed.AsSpan(2).IndexOfAny('*', '?') < 0)
        {
            return new GlobMatcher(MatchMode.DomainSuffix, trimmed[2..], trimmed);
        }

        // "*.foo*bar" совпадает и с голым "foo*bar", и с поддоменом "*.foo*bar".
        bool optionalDotPrefix = trimmed.StartsWith("*.", StringComparison.Ordinal);
        if (optionalDotPrefix)
        {
            var (bareSegs, bareQ) = CompileSegments(trimmed.AsSpan(2));
            var (dotSegs, dotQ) = CompileSegments(trimmed.AsSpan());
            return new GlobMatcher(
                MatchMode.Wildcard,
                string.Empty,
                trimmed,
                optionalDotPrefix: true,
                segments: bareSegs,
                segmentHasQuestion: bareQ,
                dotPrefixSegments: dotSegs,
                dotPrefixHasQuestion: dotQ);
        }

        var (segs, hasQ) = CompileSegments(trimmed.AsSpan());
        return new GlobMatcher(
            MatchMode.Wildcard,
            string.Empty,
            trimmed,
            optionalDotPrefix: false,
            segments: segs,
            segmentHasQuestion: hasQ);
    }

    public bool IsMatch(string input)
    {
        if (input is null)
            return false;

        switch (_mode)
        {
            case MatchMode.Exact:
                return string.Equals(input, _literal, StringComparison.OrdinalIgnoreCase);

            case MatchMode.DomainSuffix:
                return string.Equals(input, _literal, StringComparison.OrdinalIgnoreCase)
                    || (input.Length > _literal.Length
                        && input[input.Length - _literal.Length - 1] == '.'
                        && input.EndsWith(_literal, StringComparison.OrdinalIgnoreCase));

            default:
                var span = input.AsSpan();
                if (_optionalDotPrefix)
                {
                    return MatchSegments(_segments!, _segmentHasQuestion!, span)
                        || MatchSegments(_dotPrefixSegments!, _dotPrefixHasQuestion!, span);
                }

                return MatchSegments(_segments!, _segmentHasQuestion!, span);
        }
    }

    private static (string[] Segments, bool[] HasQuestion) CompileSegments(ReadOnlySpan<char> pattern)
    {
        // Схлопываем подряд идущие '*' и разбиваем шаблон на литерально-вопросительные сегменты.
        var list = new List<string>();
        var qList = new List<bool>();

        int i = 0;
        while (true)
        {
            int star = pattern[i..].IndexOf('*');
            ReadOnlySpan<char> piece = star < 0 ? pattern[i..] : pattern.Slice(i, star);
            list.Add(piece.ToString());
            qList.Add(piece.IndexOf('?') >= 0);

            if (star < 0)
                break;

            i += star + 1;
            while (i < pattern.Length && pattern[i] == '*')
                i++;
        }

        return (list.ToArray(), qList.ToArray());
    }

    private static bool MatchSegments(string[] segments, bool[] hasQuestion, ReadOnlySpan<char> input)
    {
        if (segments.Length == 1)
        {
            var only = segments[0].AsSpan();
            return input.Length == only.Length && SegmentEquals(input, only, hasQuestion[0]);
        }

        // Первый сегмент — обязательный префикс.
        var first = segments[0].AsSpan();
        if (first.Length > input.Length || !SegmentEquals(input[..first.Length], first, hasQuestion[0]))
            return false;

        int pos = first.Length;

        // Последний сегмент — обязательный суффикс.
        int lastIdx = segments.Length - 1;
        var last = segments[lastIdx].AsSpan();
        int endLimit = input.Length - last.Length;
        if (endLimit < pos || !SegmentEquals(input[endLimit..], last, hasQuestion[lastIdx]))
            return false;

        // Внутренние сегменты между '*': жадный первый матч слева направо строго эквивалентен
        // полному сопоставлению и работает за O(N + M) без откатов.
        for (int s = 1; s < lastIdx; s++)
        {
            var seg = segments[s].AsSpan();
            if (seg.IsEmpty)
                continue;

            int found = IndexOfSegment(input.Slice(pos, endLimit - pos), seg, hasQuestion[s]);
            if (found < 0)
                return false;

            pos += found + seg.Length;
        }

        return true;
    }

    private static int IndexOfSegment(ReadOnlySpan<char> haystack, ReadOnlySpan<char> needle, bool hasQuestion)
    {
        if (!hasQuestion)
            return haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase);

        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            if (SegmentEquals(haystack.Slice(i, needle.Length), needle, hasQuestion: true))
                return i;
        }

        return -1;
    }

    private static bool SegmentEquals(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern, bool hasQuestion)
    {
        if (!hasQuestion)
            return text.Equals(pattern, StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < pattern.Length; i++)
        {
            char p = pattern[i];
            if (p == '?')
                continue;

            char t = text[i];
            if (t != p && char.ToUpperInvariant(t) != char.ToUpperInvariant(p))
                return false;
        }

        return true;
    }

    public override string ToString() => _pattern;
}
