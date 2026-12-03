#nullable enable
namespace TelegramAggregator.WebAPI.Infrastructure;

/// <summary>
/// Keeps excluded topics out of the queue and identifies other sports for the
/// stricter publication rule.
/// </summary>
public static class NewsEligibility
{
    public static bool HasMinimumFootballStoredScore(int? storedScore, int minimumScore) =>
        storedScore >= minimumScore;

    public static string? GetRejectionReason(string? title, string? shortDescription,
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
