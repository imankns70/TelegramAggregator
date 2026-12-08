using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using TelegramAggregator.WebAPI.Models.Entities;

namespace TelegramAggregator.WebAPI.Infrastructure;

public static class CaptionMakerExtension
{
    private const int MaxRichTextBytes = 32_768;
    private const int BodyPreviewLength = 220;
    private const string DetailsLabel = "🔹 متن کامل خبر";
    private const string SectionBreak = "\n\n";
    private static readonly char[] SentenceEndings = { '.', '!', '?', '؟', '۔', '\n' };
    private static readonly char[] RepeatedTextSeparators = { ' ', '\n', '.', '!', '?', '؟', '۔', '،', ',', ':', '؛', '–', '—' };
    private const string OriginalSourceNames = """
              (?:خبر[\s\u200C]+)?ورزش[\s\u200C]*(?:سه|[3۳٣]) | varzesh[\s\u200C]*3
            | طرفدار[یي] | tarafdari
            | خبر[\s\u200C]*ورزش[یي] | khabar[\s\u200C]*varzeshi
            | فوتبال[\s\u200C]*(?:[3۳٣][6۶٦][0۰٠]|فور[یي]) | football[\s\u200C]*360
        """;
    private static readonly Regex SourceNames = new(
        $@"(?<![\p{{L}}\p{{M}}\p{{N}}])(?:{OriginalSourceNames})(?![\p{{L}}\p{{M}}\p{{N}}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
    private const string BodySourceNames = OriginalSourceNames + """
            | خبر[\s\u200C]+فور[یي] | فوتبالی | ورزش[\s\u200C]+نیوز | ورزش[\s\u200C]+آنلاین
            | ایرنا | ایسنا | تسنیم | ایلنا | ایپنا | ایسکانیوز | برنا | ایمنا
            | باشگاه[\s\u200C]+خبرنگاران[\s\u200C]+جوان | خبر[\s\u200C]*آنلاین | مشرق[\s\u200C]*نیوز
            | رویترز | آسوشیتد[\s\u200C]*پرس | فرانس[\s\u200C]*پرس | اسکای[\s\u200C]+اسپورت(?:س|ز)?
            | irna | isna | tasnim | ilna | reuters | associated[\s\u200C]+press | sky[\s\u200C]+sports
            | بی[\s\u200C]*بی[\s\u200C]*سی | ای[\s\u200C]*اس[\s\u200C]*پی[\s\u200C]*ان | bbc | espn
        """;
    private const string AgencyPrefix = @"خبر[\s\u200C]*گزار[یي][\s\u200C]+";
    private const string AttributionPrefix = @"به[\s\u200C]*(?:گزارش|نقل[\s\u200C]+از)[\s\u200C]+";
    private const string SourceNameWords = @"[\p{L}\p{M}\p{N}\u200C]+(?:[ ]+[\p{L}\p{M}\p{N}\u200C]+){0,4}";
    private const string ContextualSourceNames = BodySourceNames + " | فارس | مهر | میزان";
    private static readonly Regex BodySourceReferences = new(
        $$"""
        (?<![\p{L}\p{M}\p{N}])
        (?:
            {{AttributionPrefix}}
            (?:
                (?:{{AgencyPrefix}})?["«“„'][^"»”‟'\r\n]+["»”‟']
              | (?:{{AgencyPrefix}})?(?:{{ContextualSourceNames}})(?![\p{L}\p{M}\p{N}])
              | {{AgencyPrefix}}{{SourceNameWords}}(?=[ ]*[،,:؛])
            )
            (?:[\s\u200C]+و[\s\u200C]+(?:{{AgencyPrefix}})?["«“„']?(?:{{ContextualSourceNames}})
                (?![\p{L}\p{M}\p{N}])["»”‟']?)*
            (?:[ ]*[،,:؛–—-])?
          | \A{{AttributionPrefix}}{{SourceNameWords}}[ ]*[،,:؛]
          | {{AgencyPrefix}}["«“„']?(?:{{ContextualSourceNames}})(?![\p{L}\p{M}\p{N}])["»”‟']?
          | ["«“„']?(?:{{BodySourceNames}})
            (?![\p{L}\p{M}\p{N}])["»”‟']?
        )
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
    private static readonly Regex OrphanedBodyPunctuation = new(
        @"(?<=[،,؛:]) +(?=[،,؛:])| +(?=[،,؛:.!?؟])", RegexOptions.CultureInvariant);
    private const string BrandMention = "[\"«“„']?خبر[ \\u200C]+فوری[\"»”‟']?(?![\\p{L}\\p{M}\\p{N}])";
    private static readonly Regex RepeatedBrandMentions = new(
        $@"(?<![\p{{L}}\p{{M}}\p{{N}}])(?<first>(?<attribution>(?:به[ \u200C]+گزارش )?){BrandMention})"
        + $@"(?:(?:[،,] *| +)\k<attribution>{BrandMention})+",
        RegexOptions.CultureInvariant);

    public static string GetRichHtml(News item)
    {
        var title = CleanText(item.Title);
        if (title.Length == 0)
        {
            title = "خبر فوتبال";
        }

        var summary = WithoutRepeatedOpening(CleanText(item.ShortDescription), title);
        var body = GetBody(item.FullDescription, CleanBodyText(title));
        var hasDetails = body.Length > 0;
        var preview = summary.Length == 0 && body.Length > BodyPreviewLength
            ? body[..FindBreak(body, BodyPreviewLength)].TrimEnd() : "";

        title = Shorten(title, 180);
        summary = Shorten(summary, 260);

        var headlineEmoji = item.Score switch
        {
            >= 200 => "🔥",
            >= 150 => "⚡",
            >= 100 => "⭐",
            _ => "⚽"
        };
        var headline = $"{headlineEmoji} {title}";
        var sections = new List<string> { $"<p><b>{WebUtility.HtmlEncode(headline)}</b></p>" };
        if (summary.Length > 0)
        {
            sections.Add(ToParagraph(summary));
        }

        if (preview.Length > 0)
        {
            sections.Add(ToParagraph(preview));
        }

        if (hasDetails)
        {
            var fixedText = string.Join(SectionBreak, headline, summary, preview, DetailsLabel);
            var bodyBudget = MaxRichTextBytes - Encoding.UTF8.GetByteCount(fixedText) - SectionBreak.Length;
            var details = FitBody(body, bodyBudget);
            sections.Add($"<details><summary>{DetailsLabel}</summary><blockquote>{ToParagraph(details)}</blockquote></details>");
        }

        return string.Join('\n', sections);
    }

    /// <summary>Rejects missing, failed or summary-only article extraction before publication.</summary>
    public static bool HasFullBody(News item) => HasFullBody(item.FullDescription, item.Title, item.ShortDescription);

    public static bool HasFullBody(string? fullDescription, string? title, string? summary)
    {
        if (string.IsNullOrWhiteSpace(fullDescription) || fullDescription.Contains("خطا در دریافت محتوا"))
            return false;
        var body = GetBody(fullDescription, CleanBodyText(title ?? ""));
        var cleanSummary = CleanBodyText(summary ?? "");
        static string Comparable(string value) => Regex.Replace(value.ToLowerInvariant()
            .Replace('ي', 'ی').Replace('ك', 'ک'), @"[^\p{L}\p{M}\p{N}]+", "");
        var content = Comparable(body);
        var excerpt = Comparable(cleanSummary);
        if (Encoding.UTF8.GetByteCount(body) > MaxRichTextBytes - 2048) return false;
        if (content.Length < 25 || (excerpt.Length > 0 && excerpt.Contains(content, StringComparison.Ordinal)))
            return false;
        if (excerpt.Length > 0 && content.StartsWith(excerpt, StringComparison.Ordinal)
            && content.Length - excerpt.Length < 20)
            return false;
        return true;
    }

    public static string GetPlainText(News item)
    {
        // Use the same cleaned, source-independent content as the rich post.
        var text = Regex.Replace(GetRichHtml(item), @"</(?:p|summary)>|<br\s*/?>", SectionBreak,
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"</?[a-zA-Z][a-zA-Z0-9]*\b[^<>]*>", "");
        return Shorten(Regex.Replace(WebUtility.HtmlDecode(text), @"\n{3,}", SectionBreak).Trim(), 4000);
    }

    private static string GetBody(string text, string title)
    {
        text = Regex.Replace(text ?? "", @"</(?:p|div|li|h[1-6])\s*>|<br\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"https?://[^\s<]+", "", RegexOptions.IgnoreCase);
        var paragraphs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n'))
        {
            var paragraph = WithoutRepeatedOpening(CleanBodyText(line), title);

            if (paragraph.Length > 0 && seen.Add(paragraph))
            {
                paragraphs.Add(paragraph);
            }
        }

        return string.Join(SectionBreak, paragraphs);
    }

    private static string ToParagraph(string text)
    {
        // Keep article breaks inside one Telegram block, even for articles with many paragraphs.
        var html = WebUtility.HtmlEncode(text).Replace(SectionBreak, "<br><br>");
        return $"<p>{html}</p>";
    }

    private static string FitBody(string body, int byteBudget)
    {
        if (Encoding.UTF8.GetByteCount(body) <= byteBudget)
        {
            return body;
        }

        const string ellipsis = "…";
        var remaining = byteBudget - Encoding.UTF8.GetByteCount(ellipsis);
        var end = 0;
        while (end < body.Length)
        {
            var length = StringInfo.GetNextTextElementLength(body.AsSpan(end));
            remaining -= Encoding.UTF8.GetByteCount(body.AsSpan(end, length));
            if (remaining < 0)
            {
                break;
            }

            end += length;
        }

        return body[..end].TrimEnd() + ellipsis;
    }

    private static string CleanText(string text)
    {
        text = SourceNames.Replace(NormalizeText(text), "خبر فوری");
        return RepeatedBrandMentions.Replace(text, "${first}");
    }

    private static string CleanBodyText(string text)
    {
        text = NormalizeText(text);
        var withoutSources = BodySourceReferences.Replace(text, " ");
        if (withoutSources == text)
        {
            return text;
        }

        text = Regex.Replace(withoutSources, " +", " ");
        text = OrphanedBodyPunctuation.Replace(text, "");
        text = Regex.Replace(text, @"[،,؛:]{2,}", match => match.Value[..1]);
        return text.Trim().TrimStart(RepeatedTextSeparators).TrimEnd('،', ',', ':', '؛', '–', '—', ' ');
    }

    private static string NormalizeText(string text)
    {
        text = Regex.Replace(text ?? "", @"</?[a-zA-Z][a-zA-Z0-9]*\b[^<>]*>", " ");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"(?:https?://|www\.)[^\s<>]+", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"[\u200B\u200D\uFEFF\u2066-\u2069\u202A-\u202E]", "");
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static string WithoutRepeatedOpening(string text, string opening)
    {
        opening = opening.TrimEnd(RepeatedTextSeparators);
        if (opening.Length == 0 || !text.StartsWith(opening, StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        if (text.Length == opening.Length || RepeatedTextSeparators.Contains(text[opening.Length]))
        {
            return text[opening.Length..].TrimStart(RepeatedTextSeparators);
        }

        return text;
    }

    private static string Shorten(string text, int limit)
    {
        if (text.Length <= limit)
        {
            return text;
        }

        return text[..FindBreak(text, limit - 1)].TrimEnd() + "…";
    }

    private static int FindBreak(string text, int limit)
    {
        if (text.Length <= limit)
        {
            return text.Length;
        }

        var textElementOffsets = StringInfo.ParseCombiningCharacters(text);
        var cutoff = textElementOffsets.Last(offset => offset <= limit);
        if (cutoff == 0)
        {
            return 0;
        }

        var paragraphEnd = text.LastIndexOf(SectionBreak, cutoff - 1, StringComparison.Ordinal);
        if (paragraphEnd > 0)
        {
            return paragraphEnd;
        }

        var end = text.LastIndexOfAny(SentenceEndings, cutoff - 1);
        if (end >= cutoff * 2 / 3 && Array.BinarySearch(textElementOffsets, end + 1) >= 0)
        {
            return end + 1;
        }

        var space = text.LastIndexOf(' ', cutoff - 1);
        if (space >= cutoff * 2 / 3 && Array.BinarySearch(textElementOffsets, space) >= 0)
        {
            cutoff = space;
        }

        return cutoff;
    }

}
