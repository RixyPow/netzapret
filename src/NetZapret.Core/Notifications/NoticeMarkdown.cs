using System.Text;

namespace NetZapret.Core.Notifications;

/// <summary>Тип блока в тексте уведомления или ответа разработчика.</summary>
public enum NoticeBlockKind
{
    Paragraph,
    ListItem,
    CodeBlock,
}

/// <summary>Тип инлайн-фрагмента внутри абзаца или пункта списка.</summary>
public enum NoticeSpanKind
{
    Text,
    Bold,
    Italic,
    Code,
    Link,
}

/// <summary>Безопасный фрагмент текста внутри блока уведомления.</summary>
public sealed record NoticeSpan(NoticeSpanKind Kind, string Text, string? Url = null);

/// <summary>Блок разобранного текста уведомления (абзац, пункт списка или блок кода).</summary>
public sealed record NoticeBlock(
    NoticeBlockKind Kind,
    IReadOnlyList<NoticeSpan> Spans,
    string? Marker = null,
    string? Code = null);

/// <summary>
/// Безопасный разбор лёгкого Markdown для объявлений (<c>docs/notices.json</c>)
/// и ответов разработчика из Telegram: жирный, курсив, инлайн-код, блоки кода,
/// списки и публичные <c>https://</c>-ссылки (строго через <see cref="NoticeSafety.NormalizeHttpsUrl"/>).
/// </summary>
public static class NoticeMarkdown
{
    /// <summary>Порог длины обычного текста, после которого карточка в панели сворачивается.</summary>
    public const int CollapseCharThreshold = 280;

    /// <summary>Порог числа логических строк/блоков, после которого карточка сворачивается.</summary>
    public const int CollapseLineThreshold = 4;

    /// <summary>Разбирает текст на безопасные блоки без HTML и без исключений.</summary>
    public static IReadOnlyList<NoticeBlock> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var text = NoticeSafety.Clamp(raw, NoticeSafety.MaxBodyChars)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        var lines = text.Split('\n');
        var blocks = new List<NoticeBlock>();
        var paragraphLines = new List<string>();
        var codeLines = new List<string>();
        bool inCode = false;

        void FlushParagraph()
        {
            if (paragraphLines.Count == 0)
                return;

            var joined = string.Join("\n", paragraphLines);
            paragraphLines.Clear();
            var spans = ParseInline(joined);
            if (spans.Count > 0)
                blocks.Add(new NoticeBlock(NoticeBlockKind.Paragraph, spans));
        }

        void FlushCode()
        {
            var code = string.Join("\n", codeLines).Trim('\n');
            codeLines.Clear();
            if (code.Length > 0)
                blocks.Add(new NoticeBlock(NoticeBlockKind.CodeBlock, [], Code: code));
        }

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCode)
                {
                    FlushParagraph();
                    inCode = true;
                }
                else
                {
                    FlushCode();
                    inCode = false;
                }

                continue;
            }

            if (inCode)
            {
                codeLines.Add(rawLine);
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (TryParseListItem(trimmed, out var marker, out var itemBody))
            {
                FlushParagraph();
                var spans = ParseInline(itemBody);
                if (spans.Count > 0)
                    blocks.Add(new NoticeBlock(NoticeBlockKind.ListItem, spans, Marker: marker));
                continue;
            }

            paragraphLines.Add(rawLine.TrimEnd());
        }

        if (inCode)
            FlushCode();
        else
            FlushParagraph();

        return blocks;
    }

    /// <summary>Снимает Markdown-разметку для тоста, копирования и замера длины.</summary>
    public static string ToPlainText(string? raw) => ToPlainText(Parse(raw));

    /// <summary>Собирает чистый текст из уже разобранных блоков.</summary>
    public static string ToPlainText(IReadOnlyList<NoticeBlock> blocks)
    {
        if (blocks.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        for (int i = 0; i < blocks.Count; i++)
        {
            if (i > 0)
                sb.AppendLine();

            var b = blocks[i];
            if (b.Kind == NoticeBlockKind.CodeBlock)
            {
                sb.Append(b.Code ?? string.Empty);
                continue;
            }

            if (b.Kind == NoticeBlockKind.ListItem && !string.IsNullOrEmpty(b.Marker))
            {
                sb.Append(b.Marker).Append(' ');
            }

            foreach (var s in b.Spans)
                sb.Append(s.Text);
        }

        return sb.ToString().Trim();
    }

    /// <summary>Нужно ли сворачивать сообщение с кнопкой «Развернуть».</summary>
    public static bool NeedsCollapse(IReadOnlyList<NoticeBlock> blocks)
    {
        if (blocks.Count == 0)
            return false;

        int chars = 0;
        int lines = 0;

        foreach (var b in blocks)
        {
            if (b.Kind == NoticeBlockKind.CodeBlock)
            {
                var code = b.Code ?? string.Empty;
                int codeLines = CountLines(code);
                if (codeLines > 3 || code.Length > 140 || blocks.Count > 1)
                    return true;
                chars += code.Length;
                lines += codeLines + 1;
                continue;
            }

            string blockText = SpansToText(b.Spans);
            chars += blockText.Length;
            lines += CountLines(blockText);
        }

        return chars > CollapseCharThreshold || lines > CollapseLineThreshold;
    }

    /// <summary>
    /// Строит безопасное свёрнутое превью прямо по AST (сохраняя жирный, код и списки
    /// и никогда не оставляя незакрытой разметки).
    /// </summary>
    public static IReadOnlyList<NoticeBlock> BuildPreview(
        IReadOnlyList<NoticeBlock> blocks,
        int maxChars = 230,
        int maxLines = 4)
    {
        var result = new List<NoticeBlock>();
        int usedChars = 0;
        int usedLines = 0;
        bool truncated = false;

        foreach (var b in blocks)
        {
            if (usedChars >= maxChars || usedLines >= maxLines)
            {
                truncated = true;
                break;
            }

            if (b.Kind == NoticeBlockKind.CodeBlock)
            {
                var code = b.Code ?? string.Empty;
                int avail = Math.Max(24, maxChars - usedChars);
                var codeLines = code.Split('\n');
                int takeLines = Math.Min(codeLines.Length, Math.Max(1, maxLines - usedLines));
                var slice = string.Join("\n", codeLines.Take(takeLines));
                if (slice.Length > avail || takeLines < codeLines.Length)
                {
                    slice = TrimAtWord(slice, avail) + "…";
                    truncated = true;
                }

                result.Add(b with { Code = slice });
                usedChars += slice.Length;
                usedLines += takeLines;
                if (truncated)
                    break;
                continue;
            }

            var outSpans = new List<NoticeSpan>();
            // Сам блок занимает минимум 1 строку; дополнительные строки внутри блока дают только '\n'.
            usedLines++;
            foreach (var span in b.Spans)
            {
                int remaining = maxChars - usedChars;
                int spanNewlines = CountNewlines(span.Text);
                int remainingNewlines = maxLines - usedLines;

                if (remaining <= 0 || remainingNewlines < 0)
                {
                    truncated = true;
                    break;
                }

                string value = span.Text;
                bool cutHere = false;

                if (spanNewlines > remainingNewlines)
                {
                    var split = value.Split('\n');
                    value = string.Join("\n", split.Take(remainingNewlines + 1));
                    cutHere = true;
                }

                if (value.Length > remaining)
                {
                    value = TrimAtWord(value, remaining);
                    cutHere = true;
                }

                if (value.Length > 0)
                {
                    outSpans.Add(span with { Text = cutHere ? value.TrimEnd() + "…" : value });
                    usedChars += value.Length;
                    usedLines += CountNewlines(value);
                }
                else if (cutHere)
                {
                    AppendEllipsis(outSpans);
                }

                if (cutHere)
                {
                    truncated = true;
                    break;
                }
            }

            if (outSpans.Count > 0)
                result.Add(b with { Spans = outSpans });

            if (truncated)
                break;
        }

        if (truncated && result.Count > 0)
        {
            var last = result[^1];
            if (last.Kind != NoticeBlockKind.CodeBlock && last.Spans.Count > 0)
            {
                var mutable = last.Spans.ToList();
                if (!mutable[^1].Text.EndsWith("…", StringComparison.Ordinal))
                {
                    AppendEllipsis(mutable);
                    result[^1] = last with { Spans = mutable };
                }
            }
        }

        return result;
    }

    private static bool TryParseListItem(string trimmed, out string marker, out string body)
    {
        marker = string.Empty;
        body = string.Empty;

        if (trimmed.Length >= 3 && (trimmed[0] is '-' or '*' or '•') && trimmed[1] == ' ')
        {
            marker = "•";
            body = trimmed[2..].TrimStart();
            return body.Length > 0;
        }

        // Нумерованный список вида «1. Текст» (1..99).
        int digits = 0;
        while (digits < trimmed.Length && digits < 3 && char.IsAsciiDigit(trimmed[digits]))
            digits++;

        if (digits > 0 && digits + 1 < trimmed.Length && trimmed[digits] == '.' && trimmed[digits + 1] == ' ')
        {
            marker = trimmed[..(digits + 1)];
            body = trimmed[(digits + 2)..].TrimStart();
            return body.Length > 0;
        }

        return false;
    }

    private static IReadOnlyList<NoticeSpan> ParseInline(string text)
    {
        var spans = new List<NoticeSpan>();
        var buf = new StringBuilder();

        void FlushText()
        {
            if (buf.Length == 0)
                return;
            spans.Add(new NoticeSpan(NoticeSpanKind.Text, buf.ToString()));
            buf.Clear();
        }

        int i = 0;
        int n = text.Length;

        while (i < n)
        {
            char c = text[i];

            // 1. Инлайн-код `...`
            if (c == '`')
            {
                int close = text.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushText();
                    spans.Add(new NoticeSpan(NoticeSpanKind.Code, text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }

            // 2. Ссылка [подпись](https://...)
            if (c == '[')
            {
                int closeBracket = text.IndexOf(']', i + 1);
                if (closeBracket > i + 1 && closeBracket + 1 < n && text[closeBracket + 1] == '(')
                {
                    int closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 2)
                    {
                        var label = text[(i + 1)..closeBracket].Trim();
                        var rawUrl = text[(closeBracket + 2)..closeParen].Trim();
                        var safeUrl = NoticeSafety.NormalizeHttpsUrl(rawUrl);

                        if (label.Length > 0)
                        {
                            FlushText();
                            if (safeUrl is not null)
                                spans.Add(new NoticeSpan(NoticeSpanKind.Link, label, safeUrl));
                            else
                                spans.Add(new NoticeSpan(NoticeSpanKind.Text, label));

                            i = closeParen + 1;
                            continue;
                        }
                    }
                }
            }

            // 3. Жирный **...** или __...__
            if ((c == '*' && i + 1 < n && text[i + 1] == '*')
                || (c == '_' && i + 1 < n && text[i + 1] == '_'))
            {
                string delim = c == '*' ? "**" : "__";
                int close = text.IndexOf(delim, i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    var inner = text[(i + 2)..close];
                    if (!string.IsNullOrWhiteSpace(inner) && !inner.Contains('\n'))
                    {
                        FlushText();
                        spans.Add(new NoticeSpan(NoticeSpanKind.Bold, inner));
                        i = close + 2;
                        continue;
                    }
                }
            }

            // 4. Курсив *...* (аккуратно, чтобы не ломать шаблоны вида *.youtube.com)
            if (c == '*' && (i == 0 || char.IsWhiteSpace(text[i - 1]) || text[i - 1] is '(' or '«' or '"'))
            {
                if (i + 1 < n && !char.IsWhiteSpace(text[i + 1]) && text[i + 1] != '*')
                {
                    int close = text.IndexOf('*', i + 1);
                    if (close > i + 1 && !char.IsWhiteSpace(text[close - 1]))
                    {
                        var inner = text[(i + 1)..close];
                        if (!inner.Contains('\n') && !inner.StartsWith('.'))
                        {
                            FlushText();
                            spans.Add(new NoticeSpan(NoticeSpanKind.Italic, inner));
                            i = close + 1;
                            continue;
                        }
                    }
                }
            }

            // 5. Голая ссылка https://...
            if (c == 'h' && i + 8 < n && text.AsSpan(i).StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                int end = i + 8;
                while (end < n && !char.IsWhiteSpace(text[end]) && text[end] is not ('<' or '>' or '"'))
                    end++;

                int trimmedEnd = end;
                while (trimmedEnd > i + 8 && text[trimmedEnd - 1] is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']')
                    trimmedEnd--;

                var candidate = text[i..trimmedEnd];
                var safeUrl = NoticeSafety.NormalizeHttpsUrl(candidate);
                if (safeUrl is not null)
                {
                    FlushText();
                    spans.Add(new NoticeSpan(NoticeSpanKind.Link, candidate, safeUrl));
                    i = trimmedEnd;
                    continue;
                }
            }

            buf.Append(c);
            i++;
        }

        FlushText();
        return spans;
    }

    private static string SpansToText(IReadOnlyList<NoticeSpan> spans)
    {
        if (spans.Count == 1)
            return spans[0].Text;

        var sb = new StringBuilder();
        foreach (var s in spans)
            sb.Append(s.Text);
        return sb.ToString();
    }

    private static int CountLines(string text) =>
        string.IsNullOrEmpty(text) ? 0 : CountNewlines(text) + 1;

    private static int CountNewlines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int newlines = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                newlines++;
        }

        return newlines;
    }

    private static string TrimAtWord(string value, int maxLen)
    {
        if (value.Length <= maxLen)
            return value;

        int cut = maxLen;
        int space = value.LastIndexOf(' ', Math.Min(cut, value.Length - 1));
        if (space > maxLen / 2)
            cut = space;

        return value[..cut].TrimEnd();
    }

    private static void AppendEllipsis(List<NoticeSpan> spans)
    {
        if (spans.Count == 0)
            return;

        var last = spans[^1];
        spans[^1] = last with { Text = last.Text.TrimEnd() + "…" };
    }
}
