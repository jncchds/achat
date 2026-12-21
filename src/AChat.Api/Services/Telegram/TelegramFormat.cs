using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// Text for Telegram (§3.2): replies are Markdown-ish model output, Telegram wants
/// its HTML subset with everything else escaped, and a message holds at most 4096
/// characters.
/// </summary>
public static partial class TelegramFormat
{
    public const int MaxMessage = 4096;
    /// <summary>Raw chunk size before conversion — escaping and tags grow the text.</summary>
    private const int RawChunk = 3500;

    /// <summary>Escapes text for Telegram HTML (only &amp;, &lt;, &gt; are special; quotes only inside attributes).</summary>
    public static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>A service message (§2.3): visibly marked so it can't be mistaken for the friend talking. <paramref name="html"/> is already HTML.</summary>
    public static string Service(string html) => "⚙ " + html;

    /// <summary>
    /// Converts the common Markdown of model replies to Telegram HTML: fenced and inline
    /// code, **bold**, *italic* / _italic_, ~~strike~~, [text](http…) links. Anything
    /// else stays literal text, escaped.
    /// </summary>
    public static string MarkdownToHtml(string md)
    {
        var sb = new StringBuilder();
        var pos = 0;
        foreach (Match m in Fence().Matches(md))
        {
            sb.Append(Inline(md[pos..m.Index]));
            var lang = m.Groups[1].Value;
            var code = Escape(m.Groups[2].Value.TrimEnd('\n'));
            sb.Append(lang.Length > 0
                ? $"<pre><code class=\"language-{Escape(lang)}\">{code}</code></pre>"
                : $"<pre>{code}</pre>");
            pos = m.Index + m.Length;
        }
        sb.Append(Inline(md[pos..]));
        return sb.ToString();
    }

    private static string Inline(string text)
    {
        // Inline code first, so nothing inside it is formatted.
        var sb = new StringBuilder();
        var pos = 0;
        foreach (Match m in InlineCode().Matches(text))
        {
            sb.Append(Emphasis(text[pos..m.Index]));
            sb.Append("<code>").Append(Escape(m.Groups[1].Value)).Append("</code>");
            pos = m.Index + m.Length;
        }
        sb.Append(Emphasis(text[pos..]));
        return sb.ToString();
    }

    private static string Emphasis(string text)
    {
        var s = Escape(text);
        s = Link().Replace(s, m =>
            $"<a href=\"{m.Groups[2].Value.Replace("\"", "&quot;")}\">{m.Groups[1].Value}</a>");
        s = Bold().Replace(s, "<b>$1</b>");
        s = Strike().Replace(s, "<s>$1</s>");
        s = ItalicStar().Replace(s, "$1<i>$2</i>");
        s = ItalicUnderscore().Replace(s, "$1<i>$2</i>");
        return s;
    }

    /// <summary>
    /// Splits a reply into Telegram-sized HTML messages, at paragraph (then line, then
    /// word) boundaries of the raw text, converting each piece on its own so no tag spans
    /// two messages. Returns at least one element for non-empty input.
    /// </summary>
    public static List<string> ToMessages(string markdown, string? prefixHtml = null, string? suffixHtml = null)
    {
        var parts = SplitRaw(markdown.Trim(), RawChunk);
        var html = parts.Select(MarkdownToHtml).ToList();
        if (html.Count == 0) html.Add("");
        if (prefixHtml is not null) html[0] = prefixHtml + html[0];
        if (suffixHtml is not null) html[^1] += suffixHtml;
        // A piece that still overflows (pathological escaping) degrades to plain text.
        return html.SelectMany(h => h.Length <= MaxMessage ? [h] : HardSplit(h)).ToList();
    }

    /// <summary>Splits raw text at paragraph, then line, then word boundaries into pieces of at most <paramref name="max"/> characters.</summary>
    public static List<string> SplitRaw(string s, int max = RawChunk)
    {
        var result = new List<string>();
        while (s.Length > max)
        {
            var cut = Cut(s, max, "\n\n") ?? Cut(s, max, "\n") ?? Cut(s, max, " ") ?? max;
            result.Add(s[..cut].TrimEnd());
            s = s[cut..].TrimStart();
        }
        if (s.Length > 0) result.Add(s);
        return result;
    }

    private static int? Cut(string s, int max, string sep)
    {
        var i = s.LastIndexOf(sep, max, StringComparison.Ordinal);
        return i > max / 3 ? i : null;
    }

    private static IEnumerable<string> HardSplit(string html)
    {
        var plain = ToPlainHtml(html);
        const int step = MaxMessage - 96;
        var i = 0;
        while (i < plain.Length)
        {
            var end = Math.Min(plain.Length, i + step);
            if (end < plain.Length)
            {
                // Never cut inside an entity (&amp; …).
                var amp = plain.LastIndexOf('&', end - 1, Math.Min(8, end - i));
                if (amp > i && plain.IndexOf(';', amp) >= end) end = amp;
            }
            yield return plain[i..end];
            i = end;
        }
    }

    /// <summary>The same text with every tag dropped (still escaped) — the fallback when Telegram can't parse our HTML.</summary>
    public static string ToPlainHtml(string html) => Escape(WebUtility.HtmlDecode(TagRegex().Replace(html, "")));

    [GeneratedRegex(@"```([\w+-]*)\n?(.*?)```", RegexOptions.Singleline)]
    private static partial Regex Fence();
    [GeneratedRegex(@"`([^`\n]+)`")]
    private static partial Regex InlineCode();
    [GeneratedRegex(@"\[([^\]\n]+)\]\((https?://[^\s)]+)\)")]
    private static partial Regex Link();
    [GeneratedRegex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*", RegexOptions.Singleline)]
    private static partial Regex Bold();
    [GeneratedRegex(@"~~(?=\S)(.+?)(?<=\S)~~")]
    private static partial Regex Strike();
    [GeneratedRegex(@"(^|[^\w*])\*(?=\S)([^*\n]+?)(?<=\S)\*(?!\w)")]
    private static partial Regex ItalicStar();
    [GeneratedRegex(@"(^|[^\w])_(?=\S)([^_\n]+?)(?<=\S)_(?!\w)")]
    private static partial Regex ItalicUnderscore();
    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();
}
