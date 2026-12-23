using System.Text;
using System.Text.RegularExpressions;

namespace NetZapret.Core.Rules;

/// <summary>
/// Сопоставление по маске с <c>*</c> и <c>?</c>, регистронезависимое.
/// </summary>
/// <remarks>
/// Для доменов действует правило, привычное по конфигам прокси-клиентов:
/// маска <c>*.example.com</c> покрывает и сам <c>example.com</c>, потому что
/// иначе почти каждое правило приходилось бы писать двумя строками.
/// Если нужен строго поддомен — пишите <c>*.*.example.com</c> либо явный хост.
/// </remarks>
public sealed class GlobMatcher
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);

    private enum MatchMode
    {
        Exact,
        DomainSuffix,
        Regex,
    }

    private readonly MatchMode _mode;
    private readonly string _literal;
    private readonly Regex? _regex;
    private readonly string _pattern;

    private GlobMatcher(MatchMode mode, string literal, Regex? regex, string pattern)
    {
        _mode = mode;
        _literal = literal;
        _regex = regex;
        _pattern = pattern;
    }

    public static GlobMatcher Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new RuleConfigurationException("Пустой шаблон в правиле.");

        var trimmed = pattern.Trim();

        // Подавляющее большинство правил — точное имя (game.exe, example.com) либо
        // зона вида «*.example.com». Обходимся без компиляции Regex и генерации IL:
        // это ускоряет сборку RuleEngine и убирает накладные расходы Regex на горячем пути ETW.
        if (trimmed.IndexOfAny(['*', '?']) < 0)
            return new GlobMatcher(MatchMode.Exact, trimmed, null, trimmed);

        if (trimmed.StartsWith("*.", StringComparison.Ordinal)
            && trimmed.Length > 2
            && trimmed.AsSpan(2).IndexOfAny('*', '?') < 0)
        {
            return new GlobMatcher(MatchMode.DomainSuffix, trimmed[2..], null, trimmed);
        }

        var builder = new StringBuilder("^");

        // "*.example.com" -> необязательная левая часть, чтобы совпадал и голый домен.
        int start = 0;
        if (trimmed.StartsWith("*.", StringComparison.Ordinal))
        {
            builder.Append("(?:.*\\.)?");
            start = 2;
        }

        bool lastWasStar = false;

        for (int i = start; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            switch (c)
            {
                case '*':
                    // Подряд идущие звёздочки смысла не меняют, но порождают
                    // экспоненциальный откат в движке регулярных выражений.
                    if (!lastWasStar)
                    {
                        builder.Append(".*");
                        lastWasStar = true;
                    }
                    break;
                case '?':
                    builder.Append('.');
                    lastWasStar = false;
                    break;
                default:
                    builder.Append(Regex.Escape(c.ToString()));
                    lastWasStar = false;
                    break;
            }
        }

        builder.Append('$');

        var regex = new Regex(
            builder.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
            MatchTimeout);

        return new GlobMatcher(MatchMode.Regex, string.Empty, regex, trimmed);
    }

    public bool IsMatch(string input)
    {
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
                try
                {
                    return _regex!.IsMatch(input);
                }
                catch (RegexMatchTimeoutException)
                {
                    return false;
                }
        }
    }

    public override string ToString() => _pattern;
}
