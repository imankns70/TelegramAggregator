using Microsoft.EntityFrameworkCore;
using System.Linq;
using TelegramAggregator.WebAPI.Data;
using TelegramAggregator.WebAPI.Data.Repositories;
using TelegramAggregator.WebAPI.Infrastructure;
using TelegramAggregator.WebAPI.Models.Entities;
using TelegramAggregator.WebAPI.Models.FootbalSettings;
using TelegramAggregator.WebAPI.Services;

namespace TelegramAggregator.WebAPI.Models.Repositories
{
    public class NewsRepository : INewsRepository
    {
        private const string IncompleteBodyReason = "متن کامل خبر در دسترس نبود؛ تلاش مجدد";
        private const string VideoReason = "خبر ویدئویی";
        private const string MatchHighlightReason = "خلاصه بازی";
        private readonly TelegramAggregatorContext _context;
        private readonly ILogger<NewsRepository> _logger;
        public NewsRepository(TelegramAggregatorContext context, ILogger<NewsRepository> logger)
        {
            _context = context;
            _logger = logger;
        }

        public IQueryable<News> GetAll()
        {
            return _context.News.AsQueryable();
        }

        public async Task<News> GetByIdAsync(long id, CancellationToken ct)
        {
            return await GetAll()
            .Include(a => a.Histories).FirstOrDefaultAsync(a => a.Id == id, ct);
        }

        public async Task InQueueRangeAsync(List<NewsItem> newsItems, CancellationToken ct)
        {
            newsItems = newsItems.Where(item => GetRejectionReason(item) is null).ToList();
            // Bulk-load all IDs in one query instead of N+1 queries
            var ids = newsItems.Select(n => n.Id).ToHashSet();
            var newsInDb = await GetAll()
                .Include(n => n.Histories)
                .Where(n => ids.Contains(n.Id))
                .ToListAsync(ct);

            var dbLookup = newsInDb.ToDictionary(n => n.Id);
            foreach (var newsItem in newsItems)
            {
                if (dbLookup.TryGetValue(newsItem.Id.GetValueOrDefault(), out var news))
                {
                    if (news.NewsStatusId == StatusEnumeration.Sent.Id
                        || news.Histories.Any(history => history.NewsStatusId == StatusEnumeration.Decay.Id
                            && (history.Reason == VideoReason || history.Reason == MatchHighlightReason)))
                        continue;
                    news.Score = newsItem.Score;
                    if (news.NewsStatusId != StatusEnumeration.InQueue.Id)
                    {
                        news.NewsStatusId = StatusEnumeration.InQueue.Id;
                        news.Histories.Add(new NewsHistory
                        {
                            NewsStatusId = StatusEnumeration.InQueue.Id,
                            InsertDate = DateTimeOffset.UtcNow
                        });
                    }
                }
                else
                {
                    _logger.LogWarning("خبر با لینک {Link} برای تغییر وضعیت به صف یافت نشد", newsItem.Link);
                }
            }
            await _context.SaveChangesAsync(ct);
        }
        public async Task ProcessNewsAsync(List<NewsItem> newsItems, FootbalForiSettings footbalForiSettings, CancellationToken ct)
        {
            await RejectQueuedMatchHighlightsAsync(ct);
            if (newsItems.Count == 0)
            {
                return;
            }

            newsItems = newsItems
                .GroupBy(item => ClearUrl(item.Link))
                .Select(group => group.FirstOrDefault(item => GetRejectionReason(item) is not null) ?? group.First())
                .ToList();
            await ReceiveRangeAsync(newsItems, ct);
            newsItems = newsItems.Where(item => item.Id.HasValue).ToList();
            var rejectedItems = newsItems
                .Select(item => new { Id = item.Id.GetValueOrDefault(), Reason = GetRejectionReason(item) })
                .Where(item => item.Reason is not null)
                .ToDictionary(item => item.Id, item => item.Reason);
            if (rejectedItems.Count > 0)
            {
                var rejectedIds = rejectedItems.Keys.ToArray();
                var rejectedNews = await GetAll()
                    .Where(n => rejectedIds.Contains(n.Id))
                    .ToListAsync(ct);
                foreach (var news in rejectedNews)
                {
                    if (news.NewsStatusId == StatusEnumeration.Sent.Id
                        || news.NewsStatusId == StatusEnumeration.Decay.Id)
                        continue;

                    news.NewsStatusId = StatusEnumeration.Decay.Id;
                    news.Histories.Add(new NewsHistory
                    {
                        NewsStatusId = StatusEnumeration.Decay.Id,
                        InsertDate = DateTimeOffset.UtcNow,
                        Reason = rejectedItems[news.Id]
                    });
                }

                await _context.SaveChangesAsync(ct);
            }

            newsItems = newsItems.Where(item => !rejectedItems.ContainsKey(item.Id.GetValueOrDefault())).ToList();
            if (newsItems.Count == 0)
            {
                return;
            }

            List<NewsItem> inQueueList = new List<NewsItem>();

            var eightHoursAgo = DateTimeOffset.UtcNow.AddHours(-8);
            var dbCandidates = await GetAll()
                .Where(n => n.InsertDate >= eightHoursAgo)
                .AsNoTracking()
                .ToListAsync(ct);

            foreach (var item in newsItems)
            {
                int sportSourceId = NewsUrl.GetSourceId(item.Link);
                var nearDuplicate = false;
                foreach (var dbItem in dbCandidates)
                {
                    if (dbItem.SportSourceId == sportSourceId)
                        continue;

                    var a = $"{item.Title} {item.ShortDescription} {item.FullDescription}".Trim();
                    var b = $"{dbItem.Title} {dbItem.ShortDescription} {dbItem.FullDescription}".Trim();

                    if (!string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
                        TextSimilarity.GetSimilarity(a, b) >= 0.90)
                    {
                        nearDuplicate = true;
                        break;
                    }
                }
                item.Score = ScoreCalculator.Calculate(item, footbalForiSettings, nearDuplicate);
                inQueueList.Add(item);
            }

            if (inQueueList.Any())
            {
                await InQueueRangeAsync(inQueueList, ct);
            }
        }
        public async Task<News> GetBestNews(CancellationToken ct)
        {
            await RejectQueuedMatchHighlightsAsync(ct);

            var now = DateTimeOffset.UtcNow;
            var retryAfter = now.AddMinutes(-10);
            var best = await NewsQueueOrder.ByPriority(GetAll()
                    .Include(n => n.Histories)
                    .Where(n => !n.Histories.Any(h => h.Reason == IncompleteBodyReason && h.InsertDate >= retryAfter)), now)
                .FirstOrDefaultAsync(ct);
            if (best is not null)
                _logger.LogInformation("Selected highest queued score | NewsId={NewsId} Score={Score}",
                    best.Id, best.Score);
            return best;
        }

        private static string GetRejectionReason(NewsItem item)
        {
            if (NewsEligibility.IsMatchHighlight(item.Title))
            {
                return MatchHighlightReason;
            }

            return NewsEligibility.IsVideoNews(item) ? VideoReason : null;
        }

        private async Task RejectQueuedMatchHighlightsAsync(CancellationToken ct)
        {
            var queuedNews = GetAll().Where(news => news.NewsStatusId == StatusEnumeration.InQueue.Id);
            // Run the same .NET rules as ingestion, not PostgreSQL's regex dialect.
            var highlightIds = new List<long>();
            long afterId = 0;
            while (true)
            {
                var page = await queuedNews.AsNoTracking().Where(news => news.Id > afterId)
                    .OrderBy(news => news.Id).Select(news => new { news.Id, news.Title })
                    .Take(500).ToListAsync(ct);
                if (page.Count == 0) break;
                highlightIds.AddRange(page.Where(news => NewsEligibility.IsMatchHighlight(news.Title)).Select(news => news.Id));
                afterId = page[^1].Id;
            }

            if (highlightIds.Count == 0)
            {
                return;
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            var now = DateTimeOffset.UtcNow;
            foreach (var id in highlightIds)
            {
                var updated = await queuedNews.Where(news => news.Id == id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(news => news.NewsStatusId, StatusEnumeration.Decay.Id), ct);
                if (updated > 0)
                {
                    _context.NewsHistories.Add(new NewsHistory
                    {
                        NewsId = id,
                        NewsStatusId = StatusEnumeration.Decay.Id,
                        InsertDate = now,
                        Reason = MatchHighlightReason
                    });
                }
            }

            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        public async Task PublishedAsync(News news, CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;

            news.NewsStatusId = StatusEnumeration.Sent.Id;
            news.SentDate = now;
            news.Histories.Add(new NewsHistory
            {
                NewsStatusId = StatusEnumeration.Sent.Id,
                InsertDate = now
            });

            await _context.SaveChangesAsync(ct);
        }

        public async Task DeferIncompleteNewsAsync(News news, CancellationToken ct)
        {
            // Keep the article queued for retry without blocking other ready news.
            news.Histories.Add(new NewsHistory
            {
                NewsStatusId = StatusEnumeration.InQueue.Id,
                InsertDate = DateTimeOffset.UtcNow,
                Reason = IncompleteBodyReason
            });
            await _context.SaveChangesAsync(ct);
        }

        public async Task PenalizeFailedSendAsync(News news, CancellationToken ct)
        {
            news.Score = news.Score.GetValueOrDefault() - 30;
            news.Histories.Add(new NewsHistory
            {
                NewsStatusId = StatusEnumeration.InQueue.Id,
                InsertDate = DateTimeOffset.UtcNow,
                Reason = "خطا در ارسال؛ امتیاز موقتاً کاهش یافت"
            });
            await _context.SaveChangesAsync(ct);
        }



        public async Task ReceiveRangeAsync(List<NewsItem> newsItems, CancellationToken ct)
        {
            // Re-score unsent links already seen by a previous version; keep sent
            // links idempotent and avoid inserting duplicate records.
            var cleanLinks = newsItems.Select(i => ClearUrl(i.Link)).ToHashSet();
            var existingRows = await _context.News
                .Where(n => cleanLinks.Contains(n.Link))
                .ToListAsync(ct);
            var existingNews = existingRows.GroupBy(n => n.Link)
                .ToDictionary(group => group.Key, group => group
                    .OrderByDescending(n => n.NewsStatusId == StatusEnumeration.Sent.Id)
                    .ThenByDescending(n => n.InsertDate).First());

            var newEntities = new List<(News Entity, NewsItem Item)>();
            var now = DateTimeOffset.UtcNow;

            foreach (var item in newsItems)
            {
                item.Id = null;
                string cleanLink = ClearUrl(item.Link);
                if (existingNews.TryGetValue(cleanLink, out var stored))
                {
                    if (stored.NewsStatusId != StatusEnumeration.Sent.Id)
                        item.Id = stored.Id;
                    continue;
                }
                if (!cleanLinks.Remove(cleanLink))
                    continue;

                int sportSourceId = NewsUrl.GetSourceId(item.Link);
                var news = new News
                {
                    Link = cleanLink,
                    Title = item.Title,
                    ShortDescription = item.ShortDescription,
                    FullDescription = item.FullDescription,
                    InsertDate = now,
                    PubDate = item.PubDate.ToUniversalTime(),
                    SportSourceId = sportSourceId,
                    NewsStatusId = StatusEnumeration.Receive.Id,
                };

                news.Histories.Add(new NewsHistory
                {
                    InsertDate = now,
                    NewsStatusId = StatusEnumeration.Receive.Id,
                });

                _context.News.Add(news);
                newEntities.Add((news, item));
            }

            // Single SaveChanges for all inserts (was N separate saves)
            await _context.SaveChangesAsync(ct);

            // Assign generated IDs back to NewsItems
            foreach (var (entity, item) in newEntities)
                item.Id = entity.Id;
        }


        private string ClearUrl(string url)
        {
            return NewsUrl.Normalize(url);
        }

        public async Task<IReadOnlyList<News>> GetTodayNews(DateTimeOffset iranStartDate, CancellationToken ct)
        {


            var allDate = await GetAll().Include(a => a.SportSource)
                                         .Where(a => a.InsertDate >= iranStartDate)
                                         .AsNoTracking()
                                         .ToListAsync(ct);

            return allDate;

        }

        public async Task<IReadOnlyList<NewsHistory>> GetTodayNewsHistory(DateTimeOffset iranStartDate, CancellationToken ct)
        {

            // 7:00 AM Iran time today


            var allDate = await _context.NewsHistories
                .Include(a => a.News)
                .ThenInclude(n => n.SportSource)
                .Include(a => a.NewsStatus)
                .Where(a => a.InsertDate >= iranStartDate)
                .OrderByDescending(a => a.InsertDate)
                .AsNoTracking()
                .ToListAsync(ct);

            return allDate;
        }



        public async Task<News> GetLastNews(CancellationToken ct)
        {
            var item = await GetAll()
                .Where(n => n.NewsStatusId == StatusEnumeration.Sent.Id)
                .OrderByDescending(n => n.SentDate)
                .FirstOrDefaultAsync(ct);

            return item;
        }

    }
}
