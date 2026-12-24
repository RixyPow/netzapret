using System.Net;
using System.Text;

namespace NetZapret.Proxy;

/// <summary>
/// Линейный (<c>O(N)</c>) однопроходный разбор HTML-тегов и извлечение видимого текста
/// без регулярных выражений с откатом (исключает ReDoS на аномальных страницах).
/// </summary>
internal static class HtmlTagScanner
{
    public enum TagKind
    {
        None,
        Script,
        Link,
        Iframe,
        Img,
        Source,
        Video,
        Audio,
    }

    public readonly ref struct TagAttrs
    {
        public ReadOnlySpan<char> Src { get; init; }
        public ReadOnlySpan<char> Href { get; init; }
        public ReadOnlySpan<char> Rel { get; init; }
        public ReadOnlySpan<char> Poster { get; init; }
        public ReadOnlySpan<char> SrcSet { get; init; }
    }

    public delegate void TagCallback(TagKind kind, TagAttrs attrs);

    /// <summary>
    /// Проходит HTML за один линейный проход, вызывая <paramref name="onTag"/> для тегов
    /// <c>script</c>, <c>link</c>, <c>iframe</c>, <c>img</c>, <c>source</c>, <c>video</c>, <c>audio</c>.
    /// </summary>
    public static void Scan(string html, bool skipComments, bool onlyScriptsAndLinks, TagCallback onTag)
    {
        if (string.IsNullOrEmpty(html))
            return;

        var span = html.AsSpan();
        int len = span.Length;
        int pos = 0;
        bool noMoreCommentClose = false;
        bool noMoreDoubleQuote = false;
        bool noMoreSingleQuote = false;

        while (pos < len)
        {
            int relLt = span[pos..].IndexOf('<');
            if (relLt < 0)
                break;

            int lt = pos + relLt;

            // HTML-комментарий <!-- ... -->
            if (skipComments
                && lt + 3 < len
                && span[lt + 1] == '!'
                && span[lt + 2] == '-'
                && span[lt + 3] == '-')
            {
                if (!noMoreCommentClose)
                {
                    int closeRel = span[(lt + 4)..].IndexOf("-->");
                    if (closeRel >= 0)
                    {
                        pos = lt + 4 + closeRel + 3;
                        continue;
                    }

                    noMoreCommentClose = true;
                }

                pos = lt + 4;
                continue;
            }

            int nameStart = lt + 1;
            if (nameStart >= len)
                break;

            char first = span[nameStart];
            if (!IsAsciiLetter(first))
            {
                pos = nameStart;
                continue;
            }

            int nameEnd = nameStart + 1;
            while (nameEnd < len && IsTagNameChar(span[nameEnd]))
                nameEnd++;

            var kind = ClassifyTag(span.Slice(nameStart, nameEnd - nameStart), onlyScriptsAndLinks);
            if (kind == TagKind.None)
            {
                pos = nameEnd;
                continue;
            }

            // Требуем границу слова после имени тега (пробел, '>', '/').
            if (nameEnd < len && !IsTagBoundary(span[nameEnd]))
            {
                pos = nameEnd;
                continue;
            }

            int i = nameEnd;
            ReadOnlySpan<char> src = default;
            ReadOnlySpan<char> href = default;
            ReadOnlySpan<char> rel = default;
            ReadOnlySpan<char> poster = default;
            ReadOnlySpan<char> srcSet = default;

            while (i < len)
            {
                while (i < len && IsHtmlWhitespace(span[i]))
                    i++;

                if (i >= len)
                    break;

                char ch = span[i];
                if (ch == '>')
                {
                    i++;
                    break;
                }

                if (ch == '<')
                {
                    // Незакрытый тег перед следующим '<': выходим и разбираем следующий тег с этого '<'.
                    break;
                }

                if (ch == '/')
                {
                    i++;
                    continue;
                }

                int attrNameStart = i;
                while (i < len && !IsAttrNameStop(span[i]))
                    i++;

                var attrName = span.Slice(attrNameStart, i - attrNameStart);
                if (attrName.IsEmpty)
                {
                    i++;
                    continue;
                }

                while (i < len && IsHtmlWhitespace(span[i]))
                    i++;

                ReadOnlySpan<char> attrVal = default;
                bool hasValue = false;

                if (i < len && span[i] == '=')
                {
                    i++;
                    while (i < len && IsHtmlWhitespace(span[i]))
                        i++;

                    if (i < len)
                    {
                        char q = span[i];
                        if (q is '"' or '\'')
                        {
                            bool noMore = q == '"' ? noMoreDoubleQuote : noMoreSingleQuote;
                            int valStart = i + 1;
                            if (!noMore)
                            {
                                int closeRel = span[valStart..].IndexOf(q);
                                if (closeRel >= 0)
                                {
                                    attrVal = span.Slice(valStart, closeRel);
                                    hasValue = true;
                                    i = valStart + closeRel + 1;
                                }
                                else
                                {
                                    if (q == '"') noMoreDoubleQuote = true;
                                    else noMoreSingleQuote = true;
                                    i = valStart;
                                }
                            }
                            else
                            {
                                i = valStart;
                            }
                        }
                        else
                        {
                            int valStart = i;
                            while (i < len && !IsUnquotedValStop(span[i]))
                                i++;

                            attrVal = span.Slice(valStart, i - valStart);
                            hasValue = true;
                        }
                    }
                }

                if (!hasValue || attrVal.IsEmpty)
                    continue;

                if (src.IsEmpty && attrName.Equals("src", StringComparison.OrdinalIgnoreCase))
                    src = attrVal;
                else if (href.IsEmpty && attrName.Equals("href", StringComparison.OrdinalIgnoreCase))
                    href = attrVal;
                else if (rel.IsEmpty && attrName.Equals("rel", StringComparison.OrdinalIgnoreCase))
                    rel = attrVal;
                else if (poster.IsEmpty && attrName.Equals("poster", StringComparison.OrdinalIgnoreCase))
                    poster = attrVal;
                else if (srcSet.IsEmpty && attrName.Equals("srcset", StringComparison.OrdinalIgnoreCase))
                    srcSet = attrVal;
            }

            if (!src.IsEmpty || !href.IsEmpty || !poster.IsEmpty || !srcSet.IsEmpty)
            {
                var attrs = new TagAttrs
                {
                    Src = src,
                    Href = href,
                    Rel = rel,
                    Poster = poster,
                    SrcSet = srcSet,
                };
                onTag(kind, attrs);
            }

            pos = i;
        }
    }

    /// <summary>Проверяет наличие слова <paramref name="token"/> в значении атрибута <c>rel</c> (с учётом границ слова).</summary>
    public static bool HasRelToken(ReadOnlySpan<char> rel, ReadOnlySpan<char> token)
    {
        if (rel.IsEmpty || token.IsEmpty || rel.Length < token.Length)
            return false;

        int offset = 0;
        while (offset <= rel.Length - token.Length)
        {
            int found = rel[offset..].IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
                return false;

            int at = offset + found;
            bool leftOk = at == 0 || !IsWordChar(rel[at - 1]);
            int after = at + token.Length;
            bool rightOk = after == rel.Length || !IsWordChar(rel[after]);

            if (leftOk && rightOk)
                return true;

            offset = at + 1;
        }

        return false;
    }

    /// <summary>
    /// Линейное (<c>O(N)</c>) извлечение видимого текста из HTML: вырезает
    /// <c>&lt;script&gt;…&lt;/script&gt;</c>, <c>&lt;style&gt;…&lt;/style&gt;</c>,
    /// остальные теги <c>&lt;…&gt;</c>, декодирует HTML-сущности и схлопывает пробелы.
    /// </summary>
    public static string VisibleText(string body)
    {
        if (string.IsNullOrEmpty(body))
            return string.Empty;

        var span = body.AsSpan();
        int len = span.Length;
        var raw = new StringBuilder(Math.Min(len, 4096));
        int pos = 0;
        bool noMoreGt = false;
        bool noCloseScript = false;
        bool noCloseStyle = false;
        bool hasAmp = false;

        while (pos < len)
        {
            if (noMoreGt)
            {
                AppendTextSlice(raw, span[pos..], ref hasAmp);
                break;
            }

            int relLt = span[pos..].IndexOf('<');
            if (relLt < 0)
            {
                AppendTextSlice(raw, span[pos..], ref hasAmp);
                break;
            }

            if (relLt > 0)
                AppendTextSlice(raw, span.Slice(pos, relLt), ref hasAmp);

            int lt = pos + relLt;
            int gtRel = span[(lt + 1)..].IndexOf('>');
            if (gtRel < 0)
            {
                noMoreGt = true;
                AppendTextSlice(raw, span[lt..], ref hasAmp);
                break;
            }

            int afterOpen = lt + 1 + gtRel + 1;
            var tagInner = span.Slice(lt + 1, gtRel);

            if (StartsWithTagWord(tagInner, "script"))
            {
                if (!noCloseScript)
                {
                    int closeAfter = FindClosingTagEnd(span, afterOpen, "script");
                    if (closeAfter >= 0)
                    {
                        raw.Append(' ');
                        pos = closeAfter;
                        continue;
                    }

                    noCloseScript = true;
                }

                raw.Append(' ');
                pos = afterOpen;
                continue;
            }

            if (StartsWithTagWord(tagInner, "style"))
            {
                if (!noCloseStyle)
                {
                    int closeAfter = FindClosingTagEnd(span, afterOpen, "style");
                    if (closeAfter >= 0)
                    {
                        raw.Append(' ');
                        pos = closeAfter;
                        continue;
                    }

                    noCloseStyle = true;
                }

                raw.Append(' ');
                pos = afterOpen;
                continue;
            }

            raw.Append(' ');
            pos = afterOpen;
        }

        if (raw.Length == 0)
            return string.Empty;

        string decoded = hasAmp ? WebUtility.HtmlDecode(raw.ToString()) : raw.ToString();
        return CollapseWhitespace(decoded);
    }

    private static void AppendTextSlice(StringBuilder sb, ReadOnlySpan<char> slice, ref bool hasAmp)
    {
        if (!hasAmp && slice.IndexOf('&') >= 0)
            hasAmp = true;

        sb.Append(slice);
    }

    private static bool StartsWithTagWord(ReadOnlySpan<char> inner, ReadOnlySpan<char> word) =>
        inner.Length >= word.Length
        && inner[..word.Length].Equals(word, StringComparison.OrdinalIgnoreCase)
        && (inner.Length == word.Length || !IsWordChar(inner[word.Length]));

    private static int FindClosingTagEnd(ReadOnlySpan<char> span, int from, ReadOnlySpan<char> tagName)
    {
        int pos = from;
        int minLen = 2 + tagName.Length + 1; // </tag>

        while (pos <= span.Length - minLen)
        {
            int rel = span[pos..].IndexOf("</", StringComparison.Ordinal);
            if (rel < 0)
                return -1;

            int at = pos + rel;
            int nameStart = at + 2;
            if (nameStart + tagName.Length <= span.Length
                && span.Slice(nameStart, tagName.Length).Equals(tagName, StringComparison.OrdinalIgnoreCase))
            {
                int k = nameStart + tagName.Length;
                while (k < span.Length && IsHtmlWhitespace(span[k]))
                    k++;

                if (k < span.Length && span[k] == '>')
                    return k + 1;
            }

            pos = at + 2;
        }

        return -1;
    }

    private static string CollapseWhitespace(string text)
    {
        var span = text.AsSpan();
        int start = 0;
        int end = span.Length - 1;

        while (start <= end && char.IsWhiteSpace(span[start]))
            start++;

        while (end >= start && char.IsWhiteSpace(span[end]))
            end--;

        if (start > end)
            return string.Empty;

        var trimmed = span.Slice(start, end - start + 1);
        var sb = new StringBuilder(trimmed.Length);
        bool inSpace = false;

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsWhiteSpace(c))
            {
                if (!inSpace)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                inSpace = false;
            }
        }

        return sb.ToString();
    }

    private static TagKind ClassifyTag(ReadOnlySpan<char> name, bool onlyScriptsAndLinks)
    {
        if (name.Length == 6 && name.Equals("script", StringComparison.OrdinalIgnoreCase))
            return TagKind.Script;
        if (name.Length == 4 && name.Equals("link", StringComparison.OrdinalIgnoreCase))
            return TagKind.Link;

        if (onlyScriptsAndLinks)
            return TagKind.None;

        return name.Length switch
        {
            3 when name.Equals("img", StringComparison.OrdinalIgnoreCase) => TagKind.Img,
            5 when name.Equals("video", StringComparison.OrdinalIgnoreCase) => TagKind.Video,
            5 when name.Equals("audio", StringComparison.OrdinalIgnoreCase) => TagKind.Audio,
            6 when name.Equals("iframe", StringComparison.OrdinalIgnoreCase) => TagKind.Iframe,
            6 when name.Equals("source", StringComparison.OrdinalIgnoreCase) => TagKind.Source,
            _ => TagKind.None,
        };
    }

    private static bool IsAsciiLetter(char c) => (uint)((c | 0x20) - 'a') <= ('z' - 'a');

    private static bool IsTagNameChar(char c) => IsAsciiLetter(c) || char.IsAsciiDigit(c) || c is '-' or '_';

    private static bool IsTagBoundary(char c) => IsHtmlWhitespace(c) || c is '>' or '/';

    private static bool IsHtmlWhitespace(char c) => c is ' ' or '\t' or '\r' or '\n' or '\f';

    private static bool IsAttrNameStop(char c) => IsHtmlWhitespace(c) || c is '=' or '>' or '<' or '/' or '"' or '\'';

    private static bool IsUnquotedValStop(char c) => IsHtmlWhitespace(c) || c is '>' or '<' or '"' or '\'';

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
