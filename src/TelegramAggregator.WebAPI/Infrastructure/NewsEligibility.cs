#nullable enable
namespace TelegramAggregator.WebAPI.Infrastructure;

/// <summary>
/// Rejects topics outside men's football before they can compete in ranking.
/// Keep this guard at both ingestion and publication selection so queued items
/// from an older deployment cannot slip through after a filter change.
/// </summary>
public static class NewsEligibility
{
    public static string? GetRejectionReason(string? title, string? shortDescription,
        IEnumerable<string> otherSportsKeywords, IEnumerable<string> womenKeywords)
    {
        var text = $"{title} {shortDescription}".ToLowerInvariant();
        var otherSport = otherSportsKeywords.FirstOrDefault(keyword =>
            !string.IsNullOrWhiteSpace(keyword) && text.Contains(keyword.ToLowerInvariant()));
        if (otherSport is not null)
            return otherSport;
        return womenKeywords.Any(keyword => !string.IsNullOrWhiteSpace(keyword)
            && text.Contains(keyword.ToLowerInvariant())) ? "فوتبال بانوان" : null;
    }
}
