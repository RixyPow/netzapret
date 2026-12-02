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

    private readonly Regex _regex;
    private readonly string _pattern;

    private GlobMatcher(Regex regex, string pattern)
    {
        _regex = regex;
        _pattern = pattern;
    }

    public static GlobMatcher Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new RuleConfigurationException("Пустой шаблон в правиле.");

        var trimmed = pattern.Trim();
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

        return new GlobMatcher(regex, trimmed);
    }

    public bool IsMatch(string input)
    {
        try
        {
            return _regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public override string ToString() => _pattern;
}
