using TelegramAggregator.WebAPI.Models.Entities;

namespace TelegramAggregator.WebAPI.Infrastructure;

public static class NewsQueueOrder
{
    public static IOrderedQueryable<News> ByPriority(IQueryable<News> news, DateTimeOffset now)
    {
        var cutoff = News.GetPublicationCutoff(now);
        return news.Where(item => item.NewsStatusId == StatusEnumeration.InQueue.Id
                && item.PubDate >= cutoff && item.PubDate <= now)
            .OrderByDescending(item => item.Score ?? 0)
            .ThenByDescending(item => item.PubDate)
            .ThenBy(item => item.Id);
    }
}
