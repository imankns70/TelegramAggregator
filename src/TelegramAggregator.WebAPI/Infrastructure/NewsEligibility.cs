#nullable enable
using System.Text.RegularExpressions;
using TelegramAggregator.WebAPI.Models;

namespace TelegramAggregator.WebAPI.Infrastructure;

/// <summary>
/// Identifies topics that receive a lower score and distinguishes other sports.
/// </summary>
public static class NewsEligibility
{
    internal const string MatchHighlightTitlePattern =
        @"(^|[\s\u200c:،«»(\[|–—-])(خلاصه[ٔ‌\s]*[یي]?[‌\s]+(باز[یي]|مسابقه|د[یي]دار)|ها[یي][‌\s]*لا[یي]ت)" +
        @"($|[\s\u200c:،؛.!؟«»)\]|–—-])";

    public static bool IsMatchHighlight(string? title)
    {
        return title is not null && Regex.IsMatch(title, MatchHighlightTitlePattern);
    }

    public static bool IsVideoNews(NewsItem item)
    {
        if (string.Equals(item.Type?.Trim(), "Video", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(item.VideoUrl))
            return true;

        // Photo galleries and slides are not video items.
        var title = item.Title ?? string.Empty;
        return new[] { "ویدیو", "ویدئو", "فیلم", "کلیپ" }
            .Any(keyword => title.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    public static string? GetLowPriorityReason(string? title, string? shortDescription,
        IEnumerable<string> excludedTopicsKeywords, IEnumerable<string> womenKeywords)
    {
        var text = $"{title} {shortDescription}".ToLowerInvariant();
        var excludedTopic = excludedTopicsKeywords.FirstOrDefault(keyword =>
            !string.IsNullOrWhiteSpace(keyword) && text.Contains(keyword.ToLowerInvariant()));
        if (excludedTopic is not null)
            return excludedTopic;
        return womenKeywords.Any(keyword => !string.IsNullOrWhiteSpace(keyword)
            && text.Contains(keyword.ToLowerInvariant())) ? "فوتبال بانوان" : null;
    }

    public static bool IsOtherSport(string? title, string? shortDescription,
        IEnumerable<string> otherSportsKeywords)
    {
        if (title?.Contains("فوتبال", StringComparison.OrdinalIgnoreCase) == true)
            return false;
        var text = $"{title} {shortDescription}";
        return otherSportsKeywords.Any(keyword => !string.IsNullOrWhiteSpace(keyword)
            && text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsMajorOtherSportEvent(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var decisiveTitle = new[] { "قهرمان جهان شد", "قهرمان المپیک شد", "قهرمان آسیا شد",
            "مدال طلا گرفت", "مدال طلا کسب کرد", "مدال طلا را برد",
            "طلای جهان را برد", "طلای المپیک را برد",
            "رکورد جهان را شکست", "رکورد جهانی را شکست", "رکورد جهانی ثبت کرد" }
            .Any(phrase => title.Contains(phrase, StringComparison.OrdinalIgnoreCase));
        var worldFinal = new[] { "صعود به فینال", "راهی فینال شد" }
            .Any(phrase => title.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            && new[] { "جهان", "المپیک" }
                .Any(phrase => title.Contains(phrase, StringComparison.OrdinalIgnoreCase));
        return decisiveTitle || worldFinal;
    }
}
