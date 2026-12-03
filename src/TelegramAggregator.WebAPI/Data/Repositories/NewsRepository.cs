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
        private readonly TelegramAggregatorContext _context;
        private readonly ILogger<NewsRepository> _logger;
        private readonly IConfiguration _configuration;
        public NewsRepository(TelegramAggregatorContext context, ILogger<NewsRepository> logger, IConfiguration configuration)
        {
            _context = context;
            _logger = logger;
            _configuration = configuration;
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

        public async Task InQueueAsync(NewsItem newsItem, FootbalForiSettings footbalForiSettings, CancellationToken ct)
        {
            var news = await GetAll().FirstOrDefaultAsync(a => a.Id == newsItem.Id, ct);
            if (news != null)
            {
                news.Score = ScoreCalculator.Calculate(newsItem, footbalForiSettings);
                news.NewsStatusId = StatusEnumeration.InQueue.Id;
                news.Histories.Add(new NewsHistory
                {
                    NewsStatusId = StatusEnumeration.InQueue.Id,
                    InsertDate = DateTimeOffset.UtcNow
                });
            }
            else
            {
                _logger.LogWarning("خبر با لینک {Link} برای تغییر وضعیت به صف یافت نشد", newsItem.Link);
            }
        }
        public async Task InQueueRangeAsync(List<NewsItem> newsItems, FootbalForiSettings footbalForiSettings, CancellationToken ct)
        {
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
                    news.Score = ScoreCalculator.Calculate(newsItem, footbalForiSettings);
                    news.NewsStatusId = StatusEnumeration.InQueue.Id;
                    news.Histories.Add(new NewsHistory
                    {
                        NewsStatusId = StatusEnumeration.InQueue.Id,
                        InsertDate = DateTimeOffset.UtcNow
                    });
                }
                else
                {
                    _logger.LogWarning("خبر با لینک {Link} برای تغییر وضعیت به صف یافت نشد", newsItem.Link);
                }
            }
            await _context.SaveChangesAsync(ct);
        }
        public async Task DecayAsync(News news, string reason, CancellationToken ct, bool saveNow = false)
        {

            news.NewsStatusId = StatusEnumeration.Decay.Id;
            news.Histories.Add(new NewsHistory

            {
                NewsStatusId = StatusEnumeration.Decay.Id,
                InsertDate = DateTimeOffset.UtcNow,
                Reason = reason
            });


            if (saveNow)
            {
                await _context.SaveChangesAsync(ct);
            }
        }
        public async Task DecayRangeAsync(List<(string Reason, NewsItem Item)> newsItems, CancellationToken ct)
        {
            var ids = newsItems.Select(a => a.Item.Id).ToHashSet();
            var newsInDb = await GetAll()
                .Include(n => n.Histories)
                .Where(a => ids.Contains(a.Id))
                .ToListAsync(ct);

            var dbLookup = newsInDb.ToDictionary(n => n.Id);
            foreach (var item in newsItems)
            {
                if (dbLookup.TryGetValue(item.Item.Id.GetValueOrDefault(), out var news))
                    await DecayAsync(news, item.Reason, ct);
            }
            await _context.SaveChangesAsync(ct);  // was missing CancellationToken
        }


        public async Task ProcessNewsAsync(List<NewsItem> newsItems, FootbalForiSettings footbalForiSettings, CancellationToken ct)
        {

            newsItems = newsItems
                .GroupBy(item => ClearUrl(item.Link))
                .Select(group => group.First())
                .ToList();
            await ReceiveRangeAsync(newsItems, ct);
            newsItems = newsItems.Where(item => item.Id.HasValue).ToList();
            var videoKeywords = footbalForiSettings.VideoKeywords;
            var excludedTopicsKeywords = footbalForiSettings.ExcludedTopicsKeywords;
            var womenKeywords = footbalForiSettings.WomenKeywords;

            // استفاده از List برای نگه داشتن decay با دلیل
            List<(string Reason, NewsItem Item)> decayList = new List<(string, NewsItem)>();
            List<NewsItem> inQueueList = new List<NewsItem>();

            var eightHoursAgo = DateTimeOffset.UtcNow.AddHours(-8);
            var dbCandidates = await GetAll()
                .Where(n => n.InsertDate >= eightHoursAgo)
                .AsNoTracking()
                .ToListAsync(ct);

            foreach (var item in newsItems)
            {
                var text = $"{item.Title} {item.ShortDescription}".ToLowerInvariant();
                bool isDecay = false;

                int sportSourceId = NewsUrl.GetSourceId(item.Link);

                var rejectionReason = NewsEligibility.GetRejectionReason(
                    item.Title, item.ShortDescription, excludedTopicsKeywords,
                    NewsEligibility.IsOtherSport(item.Title, item.ShortDescription,
                        footbalForiSettings.OtherSportsKeywords) ? [] : womenKeywords);
                if (rejectionReason is not null)
                {
                    decayList.Add((rejectionReason, item));
                    continue;
                }

                if (videoKeywords.Any(k => text.Contains(k.ToLowerInvariant())))
                {
                    decayList.Add(("عنوان ویدئو", item));
                    continue;
                }
                else if (text.Contains("ترکیب رسمی")) decayList.Add(("ترکیب رسمی", item));
                else if (text.Contains("برنده های پیش بینی")) decayList.Add(("برنده های پیش بینی", item));
                else if (text.Contains("جدول پخش زنده")) decayList.Add(("جدول پخش زنده", item));
                else if (text.Contains("پخش بازی")) decayList.Add(("پخش بازی", item));
                else if (text.Contains("روزنامه خبرورزشی")) decayList.Add(("روزنامه خبرورزشی", item));

                if (decayList.Any(d => d.Item == item))
                    continue;


                foreach (var dbItem in dbCandidates)
                {
                    if (dbItem.SportSourceId == sportSourceId)
                        continue;

                    var a = $"{item.Title} {item.ShortDescription} {item.FullDescription}".Trim();
                    var b = $"{dbItem.Title} {dbItem.ShortDescription} {dbItem.FullDescription}".Trim();

                    if (!string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
                        TextSimilarity.GetSimilarity(a, b) >= 0.90)
                    {
                        decayList.Add(("خبر منبع دیگر", item));
                        isDecay = true;
                        break;
                    }
                }

                if (!isDecay)
                {
                    inQueueList.Add(item);
                }

            }
            if (decayList.Any())
            {
                await DecayRangeAsync(decayList, ct);
            }

            if (inQueueList.Any())
            {
                await InQueueRangeAsync(inQueueList, footbalForiSettings, ct);
            }
        }
        public async Task<News> GetBestNews(CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            var cutoff = News.GetPublicationCutoff(now);
            var candidates = await GetAll()
                .Include(n => n.Histories)
                .Where(n => n.NewsStatusId == StatusEnumeration.InQueue.Id
                    && n.PubDate >= cutoff && n.InsertDate >= cutoff)
                .OrderByDescending(n => n.Score)
                .ThenByDescending(n => n.PubDate)
                .Take(200)
                .ToListAsync(ct);

            var otherSportsKeywords = _configuration.GetSection("FootbalForiSettings:OtherSportsKeywords")
                .Get<string[]>() ?? [];
            var excludedTopicsKeywords = _configuration.GetSection("FootbalForiSettings:ExcludedTopicsKeywords")
                .Get<string[]>() ?? [];
            var womenKeywords = _configuration.GetSection("FootbalForiSettings:WomenKeywords")
                .Get<string[]>() ?? [];
            candidates = candidates.Where(n => NewsEligibility.GetRejectionReason(
                n.Title, n.ShortDescription, excludedTopicsKeywords,
                NewsEligibility.IsOtherSport(n.Title, n.ShortDescription,
                    otherSportsKeywords) ? [] : womenKeywords) is null).ToList();

            if (candidates.Count == 0)
                return null;

            var recentlySent = await GetAll().AsNoTracking()
                .Where(n => n.NewsStatusId == StatusEnumeration.Sent.Id && n.SentDate >= now.AddHours(-6))
                .OrderByDescending(n => n.SentDate)
                .Take(100)
                .Select(n => new News
                {
                    Id = n.Id,
                    Title = n.Title,
                    ShortDescription = n.ShortDescription
                })
                .ToListAsync(ct);
            var minimumScore = _configuration.GetValue<int?>("Ranking:MinimumPublishScore") ?? 80;
            var minimumFootballStoredScore = _configuration.GetValue<int?>("Ranking:MinimumFootballStoredScore") ?? 80;
            var minimumFootballFallbackScore = _configuration.GetValue<int?>("Ranking:MinimumFootballFallbackScore") ?? 58;
            var minimumOtherSportsScore = _configuration.GetValue<int?>("Ranking:MinimumOtherSportsScore") ?? 90;
            var otherSportRecentlySent = recentlySent.Take(4).Any(n =>
                NewsEligibility.IsOtherSport(n.Title, n.ShortDescription, otherSportsKeywords));
            var scored = candidates
                .Select(n => (News: n, Rank: NewsRanker.Score(n, recentlySent, now),
                    IsOtherSport: NewsEligibility.IsOtherSport(n.Title, n.ShortDescription, otherSportsKeywords)))
                .ToList();
            var football = NewsRanker.PickHighestStoredScore(scored.Where(item => !item.IsOtherSport
                    && NewsEligibility.HasMinimumFootballStoredScore(item.News.Score, minimumFootballStoredScore)
                    && (NewsRanker.IsPublishable(item.Rank, minimumScore)
                        || NewsRanker.IsFootballFallback(item.Rank, minimumFootballFallbackScore)))
                .Select(item => (item.News, item.Rank)));
            var exceptionalOtherSport = NewsRanker.PickHighestStoredScore(scored.Where(item => item.IsOtherSport
                    && !otherSportRecentlySent
                    && NewsEligibility.IsMajorOtherSportEvent(item.News.Title)
                    && NewsRanker.IsPublishable(item.Rank, minimumOtherSportsScore))
                .Select(item => (item.News, item.Rank)));
            var ranked = football.News is not null ? football : exceptionalOtherSport;
            var selection = football.News is not null
                ? NewsRanker.IsPublishable(football.Rank, minimumScore) ? "Football" : "FootballFallback"
                : exceptionalOtherSport.News is not null ? "ExceptionalOtherSport" : "None";
            var legacy = candidates.FirstOrDefault(n => !NewsEligibility.IsOtherSport(
                n.Title, n.ShortDescription, otherSportsKeywords)
                && NewsEligibility.HasMinimumFootballStoredScore(n.Score, minimumFootballStoredScore)) ?? ranked.News;

            var mode = _configuration["Ranking:Mode"] ?? "Shadow";
            if (ranked.News is null && mode.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "No publishable news | CandidateCount={CandidateCount} FootballCount={FootballCount} BestFootballStoredScore={BestFootballStoredScore} BestFootballRankScore={BestFootballRankScore} BestFootballImpact={BestFootballImpact} OtherSportsCount={OtherSportsCount} BestOtherSportsRankScore={BestOtherSportsRankScore} MinimumFootballStoredScore={MinimumFootballStoredScore} MinimumRankScore={MinimumRankScore} FootballFallbackRankScore={FootballFallbackRankScore} OtherSportsRankScore={OtherSportsRankScore}",
                    scored.Count, scored.Count(item => !item.IsOtherSport),
                    scored.Where(item => !item.IsOtherSport).Select(item => (int?)item.News.Score).Max(),
                    scored.Where(item => !item.IsOtherSport).Select(item => (int?)item.Rank.Total).Max(),
                    scored.Where(item => !item.IsOtherSport).Select(item => (int?)item.Rank.Impact).Max(),
                    scored.Count(item => item.IsOtherSport),
                    scored.Where(item => item.IsOtherSport).Select(item => (int?)item.Rank.Total).Max(),
                    minimumFootballStoredScore, minimumScore, minimumFootballFallbackScore, minimumOtherSportsScore);
                return null;
            }

            _logger.LogInformation(
                "Ranking comparison | CandidateCount={CandidateCount} Selection={Selection} LegacyId={LegacyId} LegacyStoredScore={LegacyStoredScore} NewId={NewId} NewStoredScore={NewStoredScore} NewRankScore={NewRankScore} EventType={EventType} Impact={Impact} Novelty={Novelty} Reach={Reach} Timeliness={Timeliness} Detail={Detail}",
                candidates.Count, selection, legacy?.Id, legacy?.Score, ranked.News?.Id, ranked.News?.Score, ranked.Rank?.Total,
                ranked.Rank?.EventType, ranked.Rank?.Impact, ranked.Rank?.Novelty, ranked.Rank?.Reach,
                ranked.Rank?.Timeliness, ranked.Rank?.Detail);

            return mode.Equals("Active", StringComparison.OrdinalIgnoreCase) ? ranked.News : legacy;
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



        public void FilterNews(List<NewsItem> news)
        {
            if (!news.Any())
                return;

            int sportSourceId = NewsUrl.GetSourceId(news.First().Link);

            // 1. Clean incoming links
            var cleanedNews = news
                .Select(n => new
                {
                    Item = n,
                    CleanLink = ClearUrl(n.Link)
                })
                .ToList();

            HashSet<string> links = cleanedNews
                .Select(x => x.CleanLink)
                .ToHashSet();


            HashSet<string> existLinks =
                _context.News
                    .Where(a => a.SportSourceId == sportSourceId &&
                                links.Contains(a.Link))
                    .Select(a => a.Link)
                    .ToHashSet();

            // 3. Keep only NEW news
            news.Clear();
            news.AddRange(
                cleanedNews
                    .Where(x => !existLinks.Contains(x.CleanLink))
                    .Select(x => x.Item)
            );
        }

        public async Task ReceiveRangeAsync(List<NewsItem> newsItems, CancellationToken ct)
        {
            // Skip items whose links are already in the DB (dedup before insert)
            var cleanLinks = newsItems.Select(i => ClearUrl(i.Link)).ToHashSet();
            var existingLinks = await _context.News
                .Where(n => cleanLinks.Contains(n.Link))
                .Select(n => n.Link)
                .ToHashSetAsync(ct);

            var newEntities = new List<(News Entity, NewsItem Item)>();
            var now = DateTimeOffset.UtcNow;

            foreach (var item in newsItems)
            {
                item.Id = null;
                string cleanLink = ClearUrl(item.Link);
                if (!existingLinks.Add(cleanLink))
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


        public async Task ChangeNewsInQueueToExpiredState(CancellationToken ct)
        {
            var cutoff = News.GetPublicationCutoff(DateTimeOffset.UtcNow);
            var inQueueNews = await GetAll()
                .Include(n => n.Histories)
                .Where(n => (n.NewsStatusId == StatusEnumeration.InQueue.Id
                    || n.NewsStatusId == StatusEnumeration.Receive.Id)
                    && (n.PubDate < cutoff || n.InsertDate < cutoff))
                .ToListAsync(ct);
            if (!inQueueNews.Any())
                return;

            foreach (var news in inQueueNews)
            {
                news.NewsStatusId = StatusEnumeration.Expired.Id;
                news.Histories.Add(new NewsHistory
                {
                    NewsStatusId = StatusEnumeration.Expired.Id,
                    InsertDate = DateTimeOffset.UtcNow
                });
            }

            await _context.SaveChangesAsync(ct);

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
