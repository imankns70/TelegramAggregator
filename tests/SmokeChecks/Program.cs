using System.Net;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramAggregator.WebAPI.BackgroundServices;
using TelegramAggregator.WebAPI.Infrastructure;
using TelegramAggregator.WebAPI.Models;
using TelegramAggregator.WebAPI.Models.Entities;
using TelegramAggregator.WebAPI.Models.FootbalSettings;
using TelegramAggregator.WebAPI.Models.LiveBoard;
using TelegramAggregator.WebAPI.Services;
using TelegramAggregator.WebAPI.Services.LiveBoard;

public class Program
{
    public static async Task Main(string[] args)
    {
        Check(NewsUrl.GetSourceId("https://www.tarafdari.com/node/123") == 2, "Source identity uses article host");
        Check(NewsUrl.GetSourceId("https://football360.ir/post/123") == 4, "Football360 identity");
        Check(NewsUrl.GetSourceId("https://www.varzesh3.ir/news/123") == 1, "New Varzesh3 domain uses the existing source ID");
        Check(NewsUrl.GetSourceId("https://www.varzesh3.com/news/123") == 1, "Legacy Varzesh3 links still use the same ID");
        Check(NewsUrl.GetSourceId("https://www.khabaronline.ir/news/123") == 5, "KhabarOnline identity");
        Check(NewsUrl.GetSourceId("https://www.tasnimnews.ir/fa/news/123") == 6, "Tasnim identity");
        Check(NewsUrl.GetSourceId("https://www.mehrnews.com/news/123") == 7, "Mehr identity");

        var rankingTime = DateTimeOffset.UtcNow;
        var scoring = new FootbalForiSettings
        {
            OtherSportsKeywords = ["والیبال"],
            WomenKeywords = ["بانوان"],
            ExcludedTopicsKeywords = ["کمیته المپیک"],
            VideoKeywords = ["ویدیو"],
            Teams = new Dictionary<string, List<ScoredItem>>
            {
                ["clubs"] = [new ScoredItem { Name = "پرسپولیس", Score = 70 }]
            }
        };
        var football = new NewsItem
        {
            Title = "خبر تازه پرسپولیس",
            ShortDescription = "جزئیات تازه باشگاه منتشر شد",
            PubDate = rankingTime
        };
        var footballScore = ScoreCalculator.Calculate(football, scoring);
        Check(footballScore > 0, "Every valid article receives a score");
        Check(ScoreCalculator.Calculate(new NewsItem
        {
            Title = "شایعه انتقال پرسپولیس",
            ShortDescription = football.ShortDescription,
            PubDate = rankingTime
        }, scoring) < footballScore, "An unconfirmed story stays queued with a lower score");
        Check(ScoreCalculator.Calculate(new NewsItem
        {
            Title = "ویدیو خبر تازه پرسپولیس",
            PubDate = rankingTime
        }, scoring) < footballScore, "Video headlines receive a soft penalty");
        Check(ScoreCalculator.Calculate(new NewsItem
        {
            Title = "خبر تازه پرسپولیس بانوان",
            PubDate = rankingTime
        }, scoring) < footballScore, "Previously excluded topics receive a soft penalty");
        Check(ScoreCalculator.Calculate(football, scoring, nearDuplicate: true) < footballScore,
            "Near duplicates receive a soft penalty");
        Check(ScoreCalculator.Calculate(new NewsItem
        {
            Title = "دیدار والیبال امروز برگزار شد",
            PubDate = rankingTime
        }, scoring) < footballScore, "Routine other sports have lower priority than football");
        var majorOtherSportScore = ScoreCalculator.Calculate(new NewsItem
        {
            Title = "تیم والیبال ایران قهرمان جهان شد",
            PubDate = rankingTime
        }, scoring);
        var routineFootballScore = ScoreCalculator.Calculate(new NewsItem
        {
            Title = "نتیجه مسابقه فوتبال اعلام شد",
            PubDate = rankingTime
        }, scoring);
        Check(majorOtherSportScore > routineFootballScore,
            "A major other-sport achievement can outrank routine football");
        scoring.Teams["clubs"][0].Score = 250;
        Check(ScoreCalculator.Calculate(football, scoring, nearDuplicate: true) <
            ScoreCalculator.Calculate(football, scoring),
            "The score cap cannot hide a duplicate penalty");
        Check(ScoreCalculator.Calculate(new NewsItem
        {
            Title = "خبر قدیمی والیبال",
            PubDate = rankingTime.AddDays(-2)
        }, scoring) > 0, "Old low-priority news still receives a score");
        var queue = new[]
        {
            new News { Id = 1, Score = 40, PubDate = rankingTime, NewsStatusId = StatusEnumeration.InQueue.Id },
            new News { Id = 2, Score = 50, PubDate = rankingTime.AddMinutes(-30), NewsStatusId = StatusEnumeration.InQueue.Id },
            new News { Id = 3, Score = 1, PubDate = rankingTime, NewsStatusId = StatusEnumeration.InQueue.Id },
            new News { Id = 4, Score = 200, PubDate = rankingTime, NewsStatusId = StatusEnumeration.Sent.Id },
            new News { Id = 5, Score = null, PubDate = rankingTime, NewsStatusId = StatusEnumeration.InQueue.Id },
            new News { Id = 6, Score = 200, PubDate = rankingTime.AddHours(-4).AddSeconds(-1),
                NewsStatusId = StatusEnumeration.InQueue.Id }
        }.AsQueryable();
        Check(NewsQueueOrder.ByPriority(queue, rankingTime).First().Id == 2,
            "The highest fresh queued score wins even when it is only 50");
        Check(!NewsQueueOrder.ByPriority(queue, rankingTime).Any(n => n.Id == 6),
            "An article over four hours old is excluded even with score 200");
        Check(NewsQueueOrder.ByPriority(queue.Where(n => n.Id != 2 && n.Id != 1), rankingTime).First().Id == 3,
            "A score of one outranks an unscored legacy item");
        Check(NewsQueueOrder.ByPriority(queue.Where(n => n.Id == 3), rankingTime).First().Id == 3,
            "A score of one remains selectable when the queue has nothing higher");
        Check(NewsEligibility.IsOtherSport("تیم والیبال بانوان ایران قهرمان جهان شد", "",
            scoring.OtherSportsKeywords), "Women's volleyball is recognized as another sport");
        Check(!NewsEligibility.IsOtherSport("صعود تیم فوتبال به المپیک", "",
            ["المپیک"]), "Explicit football retains football priority");
        const string feedUrl = "https://www.varzesh3.ir/rss/all";
        var publishedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds());
        var rss = $"""
            <rss version="2.0"><channel><title>Varzesh3</title><item>
            <title>Match result</title><link>https://www.varzesh3.ir/news/123</link>
            <pubDate>{publishedAt:yyyy-MM-dd'T'HH:mm:ss}</pubDate>
            </item></channel></rss>
            """;
        var parser = new RssParserService(NullLogger<RssParserService>.Instance);
        Check(parser.Parse(rss, feedUrl).Single().PubDate == publishedAt, "Varzesh3 ISO dates without an offset are UTC");
        Check(parser.Parse("\uFEFF" + rss, feedUrl).Single().PubDate == publishedAt,
            "RSS feeds with a UTF-8 BOM are parsed");

        Check(NewsEligibility.IsVideoNews(new NewsItem { Type = "VIDEO" }), "Explicit video type is rejected");
        Check(NewsEligibility.IsVideoNews(new NewsItem { VideoUrl = "https://example.com/clip.mp4" }), "Video attachment is rejected");
        Check(NewsEligibility.IsVideoNews(new NewsItem { Title = "ویدئو خلاصه بازی" }), "Video headline is rejected");
        Check(!NewsEligibility.IsVideoNews(new NewsItem { Title = "گالری تصاویر مسابقه" }), "Photo gallery is not a video");
        Check(!NewsEligibility.IsVideoNews(football), "Regular news remains eligible");
        Check(NewsEligibility.IsMatchHighlight("خلاصهٔ بازی استقلال و پرسپولیس"), "Match highlights are rejected");
        Check(NewsEligibility.IsMatchHighlight("تماشا کنید | خلاصه‌ی دیدار دو تیم"), "Persian ezafe variants are recognized");
        Check(NewsEligibility.IsMatchHighlight("های‌لایت مسابقهٔ دو تیم"), "Highlights with a zero-width joiner are recognized");
        Check(!NewsEligibility.IsMatchHighlight("گزارش بازی استقلال و پرسپولیس"), "Match reports remain eligible");
        Check(!NewsEligibility.IsMatchHighlight("خلاصه نشست خبری بعد از مسابقه"), "Other summaries remain eligible");
        var videoRss = rss.Replace("</item>", "<enclosure url=\"https://example.com/clip.mp4\" length=\"100\" type=\"video/mp4\" /></item>");
        Check(NewsEligibility.IsVideoNews(parser.Parse(videoRss, feedUrl).Single()), "RSS video enclosure is rejected");

        if (args.Contains("--live-varzesh3", StringComparer.Ordinal))
        {
            using var liveClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var liveHttp = new HttpHelperService(liveClient, NullLogger<HttpHelperService>.Instance);
            var liveFeed = await liveHttp.GetStringAsync(feedUrl);
            var liveItems = parser.Parse(liveFeed, feedUrl).ToList();
            Check(liveItems.Count > 0, "The live Varzesh3 feed returned recent news");
            Check(liveItems.All(item => NewsUrl.GetSourceId(item.Link) == 1), $"Mapped all {liveItems.Count} live items to Varzesh3");
        }

        if (args.Contains("--live-news-sources", StringComparer.Ordinal))
        {
            using var liveClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var liveHttp = new HttpHelperService(liveClient, NullLogger<HttpHelperService>.Instance);
            var feeds = new (string Url, int SourceId)[]
            {
                ("https://www.khabaronline.ir/rss/tp/64", 5),
                ("https://www.khabaronline.ir/rss/tp/71", 5),
                ("https://www.khabaronline.ir/rss/tp/65", 5),
                ("https://www.tasnimnews.ir/fa/rss/feeds/3/0/0/0", 6),
                ("https://www.mehrnews.com/rss/tp/9", 7)
            };
            foreach (var (feedAddress, sourceId) in feeds)
            {
                var liveFeed = await liveHttp.GetStringAsync(feedAddress);
                var liveItems = parser.Parse(liveFeed, feedAddress).ToList();
                Check(liveItems.Count > 0, $"The live feed returned news: {feedAddress}");
                Check(liveItems.All(item => NewsUrl.GetSourceId(item.Link) == sourceId),
                    $"Mapped all live items to source {sourceId}: {feedAddress}");
            }
        }

        var url = NewsUrl.Normalize("https://WWW.TARAFDARI.COM/News/ABC?id=1&utm_source=test#section");
        Check(url == "https://www.tarafdari.com/News/ABC?id=1", "Preserve case and identity query, strip tracking");
        Check(NewsUrl.Normalize("https://tarafdari.com/news?id=1")
            != NewsUrl.Normalize("https://tarafdari.com/news?id=2"), "Distinct query-based articles stay distinct");
        try
        {
            NewsUrl.GetSourceId("https://tarafdari.com.example.org/post/1");
            throw new Exception("Unrecognized host was accepted.");
        }
        catch (ArgumentException)
        {
            Console.WriteLine("PASS: Reject unrelated source host");
        }

        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var helper = new HttpHelperService(client, NullLogger<HttpHelperService>.Instance);
        var content = await helper.GetStringAsync("https://tarafdari.com/rss?category=football");
        Check(content == "<rss />", "HTTP response decoding");
        Check(handler.RequestedUri.Query == "?category=football", "Feed query stays intact");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await helper.GetStringAsync("https://tarafdari.com/rss", cancellation.Token);
            throw new Exception("Cancellation was swallowed.");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("PASS: HTTP cancellation propagates");
        }

        var sendTime = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var queuedNews = new News
        {
            PubDate = sendTime.AddHours(-4),
            InsertDate = sendTime.AddMinutes(-5),
            Score = 500
        };
        Check(queuedNews.CanPublishAt(sendTime), "A news item exactly four hours old can be sent");
        Check(NewsQueueOrder.ByPriority(queue.Append(new News { Id = 7, Score = 300, PubDate = rankingTime.AddMinutes(-210), NewsStatusId = StatusEnumeration.InQueue.Id }).AsQueryable(), rankingTime).First().Id == 7,
            "A three-and-a-half-hour-old queued article remains eligible");
        Check(!queuedNews.CanPublishAt(sendTime.AddSeconds(1)), "A news item four hours and one second old cannot be sent");
        queuedNews.InsertDate = sendTime.AddDays(-1);
        queuedNews.PubDate = sendTime.AddMinutes(-58);
        Check(queuedNews.CanPublishAt(sendTime), "Only publication time determines the four-hour limit");

        var article = new News
        {
            Title = "قرعه‌کشی لیگ قهرمانان",
            ShortDescription = "به گزارش \"خبر فوری\"، به گزارش \"ورزش سه\"، به گزارش «طرفداری»، هفته پنجم آغاز شد.",
            FullDescription = "<p>به گزارش «ورزش سه»، به‌گزارش &quot;خبر فوری&quot;، مسابقات ادامه دارد. "
                + new string('م', 240) + "</p><p>خبر فوری، خبر فوری؛ نتایج اعلام شد.</p>"
                + "<p>به گزارش خبرگزاری «تسنیم» و خبرگزاری فارس، ورزشگاه آماده است.</p>"
                + "<p>به نقل از «رسانه محلی»، تیم استان فارس در مهر ماه میزبان است.</p>"
                + "<p>به گزارش رسانه ورزشی محله، بلیت‌ها عرضه شد.</p>"
                + "<p>طرفداری</p>",
            Link = "https://www.varzesh3.ir/news/123?first=1&second=2"
        };
        var tarafdariArticle = new News
        {
            Title = "نتیجه مسابقه",
            ShortDescription = "جزئیات خبر https://www.tarafdari.com/node/123",
            FullDescription = "<p>به گزارش طرفداری، تیم پیروز شد.</p><p>https://www.tarafdari.com/node/123</p>",
            Link = "https://www.tarafdari.com/node/123",
            Score = 150
        };
        var tarafdariRich = WebUtility.HtmlDecode(CaptionMakerExtension.GetRichHtml(tarafdariArticle));
        var tarafdariPlain = CaptionMakerExtension.GetPlainText(tarafdariArticle);
        Check(tarafdariRich.StartsWith("<p><b>⚡ نتیجه مسابقه</b></p>")
            && tarafdariRich.Contains("تیم پیروز شد") && !tarafdariRich.Contains("tarafdari.com"),
            "Tarafdari rich posts follow the shared format without source links");
        Check(tarafdariPlain.StartsWith("⚡ نتیجه مسابقه") && tarafdariPlain.Contains("تیم پیروز شد")
            && !tarafdariPlain.Contains("tarafdari.com") && !tarafdariPlain.Contains("<p>") && !tarafdariPlain.Contains("<blockquote>"),
            "Plain fallback uses the same cleaned text without source links");
        var caption = CaptionMakerExtension.GetRichHtml(article);
        var decodedCaption = WebUtility.HtmlDecode(caption);
        Check(decodedCaption.Contains("به گزارش \"خبر فوری\"، هفته پنجم آغاز شد."),
            "The original source policy still applies to the summary");
        var details = decodedCaption[decodedCaption.IndexOf("<details>", StringComparison.Ordinal)..];
        Check(details.Contains("مسابقات ادامه دارد.")
            && details.Contains("<br><br>نتایج اعلام شد.")
            && details.Contains("<br><br>ورزشگاه آماده است.")
            && details.Contains("<br><br>تیم استان فارس در مهر ماه میزبان است.")
            && details.EndsWith("بلیت‌ها عرضه شد.</p></blockquote></details>", StringComparison.Ordinal)
            && !details.Contains("خبر فوری") && !details.Contains("به گزارش") && !details.Contains("ورزش سه")
            && !details.Contains("تسنیم") && !details.Contains("رسانه محلی")
            && !details.Contains("طرفداری") && !details.Contains("رسانه ورزشی محله"),
            "The full text removes feed and external attributions while preserving article content");
        var shortBody = CaptionMakerExtension.GetRichHtml(new News
        {
            Title = "نتیجهٔ بازی",
            FullDescription = "به گزارش ایرنا، سپاهان پیروز شد."
        });
        Check(WebUtility.HtmlDecode(shortBody).Contains("<details><summary>🔹 متن کامل خبر</summary><blockquote><p>سپاهان پیروز شد.</p></blockquote></details>"),
            "Even a short full article is shown in the expandable full-text section");
        var excerptOnly = new News
        {
            Title = "نتیجه مسابقه",
            ShortDescription = "تیم سپاهان در مسابقه امروز به پیروزی رسید.",
            FullDescription = "<p>به گزارش طرفداری، تیم سپاهان در مسابقه امروز به پیروزی رسید.</p>"
        };
        Check(!CaptionMakerExtension.HasFullBody(excerptOnly), "A repeated RSS excerpt is not a full article");
        excerptOnly.FullDescription = "";
        Check(!CaptionMakerExtension.HasFullBody(excerptOnly), "Missing extraction cannot be published");
        excerptOnly.FullDescription = "[خطا در دریافت محتوا]";
        Check(!CaptionMakerExtension.HasFullBody(excerptOnly), "Extraction failures are not news bodies");
        excerptOnly.FullDescription = "تیم سپاهان در مسابقه امروز به پیروزی رسید.\n\nگل تعیین‌کننده در نیمه دوم به ثمر رسید و سرمربی تیم از عملکرد بازیکنان رضایت داشت.";
        Check(CaptionMakerExtension.HasFullBody(excerptOnly)
            && WebUtility.HtmlDecode(CaptionMakerExtension.GetRichHtml(excerptOnly)).Contains("گل تعیین‌کننده"), 
            "A complete article with independent detail is accepted and rendered");
        Check(decodedCaption.StartsWith("<p><b>⚽ قرعه‌کشی لیگ قهرمانان</b></p>"), "Headline uses bold body-size text");
        foreach (var (score, emoji) in new[] { (99, "⚽"), (100, "⭐"), (149, "⭐"), (150, "⚡"), (199, "⚡"), (200, "🔥"), (201, "🔥") })
        {
            article.Score = score;
            var scoredCaption = WebUtility.HtmlDecode(CaptionMakerExtension.GetRichHtml(article));
            Check(scoredCaption.StartsWith($"<p><b>{emoji} {article.Title}</b></p>", StringComparison.Ordinal),
                $"Headline uses {emoji} for score {score}");
        }

        Check(details.StartsWith("<details><summary>🔹 متن کامل خبر</summary><blockquote><p>", StringComparison.Ordinal)
            && !decodedCaption[..(decodedCaption.Length - details.Length)].Contains("<blockquote>")
            && !caption.Contains("href=", StringComparison.OrdinalIgnoreCase),
            "The native quote background applies only to the expanded news body");

        var root = Path.GetFullPath(GetRepositoryRoot());
        var files = Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .ToList();
        foreach (var file in files)
        {
            var tree = CSharpSyntaxTree.ParseText(await File.ReadAllTextAsync(file));
            var errors = tree.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToList();
            Check(errors.Count == 0, "C# syntax: " + Path.GetRelativePath(root, file));
        }

        Console.WriteLine($"Passed URL, HTTP, and caption regressions and syntax checks for {files.Count} C# files.");

        // Live board tests
        var formatter = new LiveBoardMessageFormatter();
        Check(formatter.Format(new List<MatchDto>(), null).Contains("هر ۱۵ ثانیه")
            && formatter.Format(new List<MatchDto>(), null, liveRefreshSeconds: 45).Contains("هر ۴۵ ثانیه"),
            "Board header shows the configured live refresh interval in Persian");

        var liveMatch = new MatchDto
        {
            CompetitionName = "لیگ برتر ایران",
            HomeTeam = "پرسپولیس",
            AwayTeam = "سپاهان",
            HomeTeamFa = "پرسپولیس",
            AwayTeamFa = "سپاهان",
            StartUtc = DateTimeOffset.UtcNow.AddHours(-3),
            Status = MatchStatus.Live,
            Minute = 72,
            HomeScore = 2,
            AwayScore = 1,
            HasDetailedEvents = true,
            Statistics = new MatchStatistics(new(58, 42), new(9, 5), new(4, 2), new(3, 0)),
            Events = new List<MatchEvent>
            {
                new() { Type = "goal", Team = "پرسپولیس", Player = "آلان", Minute = 18 },
                new() { Type = "goal", Team = "پرسپولیس", Player = "رضا", Minute = 64 },
                new() { Type = "goal", Team = "سپاهان", Player = "علی", Minute = 43 },
                new() { Type = "redcard", Team = "سپاهان", Player = "سعيد", Minute = 68 }
            }
        };
        var liveText = formatter.Format(new List<MatchDto> { liveMatch }, DateTimeOffset.Parse("2026-11-26T18:42:00Z").ToOffset(TimeSpan.FromHours(3)));
        Check(liveText.Contains("دقیقهٔ ۷۲"), "Live match shows minute");
        Check(liveText.Contains("<b>پرسپولیس ۲–۱ سپاهان</b>") && liveText.Contains("⏱️ دقیقهٔ ۷۲"),
            "Live match starts with a bold matchup and a separate status line");
        Check(liveText.Contains("⚽ ۱۸′ گل · آلان"), "Goal events follow the bold team label");
        Check(liveText.Contains("🟥 ۶۸′ اخراج · سعيد"), "Goals and red cards share the same team row");
        Check(liveText.Contains("۱۸"), "Goal minute displayed");
        Check(liveText.Contains("۶۸"), "Red card minute displayed");
        var secondLiveMatch = new MatchDto
        {
            CompetitionName = liveMatch.CompetitionName,
            HomeTeam = "استقلال",
            AwayTeam = "تراکتور",
            StartUtc = liveMatch.StartUtc.AddMinutes(10),
            Status = MatchStatus.Live,
            Minute = 58,
            HomeScore = 0,
            AwayScore = 1,
            Events = [new MatchEvent { Type = "goal", Team = "تراکتور", Minute = 37 }]
        };
        var separated = formatter.Format([secondLiveMatch, liveMatch], null);
        var cards = separated.ReplaceLineEndings("\n").Split("</blockquote>\n\n<blockquote>");
        Check(cards.Length == 2 && cards[0].Contains("<blockquote>") && cards[0].Contains("🟥 ۶۸′ اخراج · سعيد")
            && !cards[0].Contains("تراکتور") && cards[1].Contains("<b>استقلال ۰–۱ تراکتور</b>")
            && cards[1].Contains("⚽ ۳۷′ گل") && cards[1].EndsWith("</blockquote>")
            && !cards[1].Contains("سپاهان") && !separated.Contains("━━━━━━━━━━━━"), "Telegram quotes separate live matches without a drawn line");
        var fallbackMatch = new MatchDto
        {
            StartUtc = liveMatch.StartUtc,
            HomeScore = 3,
            AwayScore = 1,
            Status = MatchStatus.Live
        };
        LiveBoardUpdates.PreserveMatchDetails(fallbackMatch, liveMatch);
        Check(fallbackMatch.HomeScore == 3 && fallbackMatch.Events.SequenceEqual(liveMatch.Events)
            && fallbackMatch.Statistics == liveMatch.Statistics && fallbackMatch.HasDetailedEvents,
            "A calendar-only refresh preserves known details and uses the fresh score");
        var correctedMatch = new MatchDto
        {
            StartUtc = liveMatch.StartUtc,
            HomeScore = 1,
            AwayScore = 1,
            Status = MatchStatus.Live
        };
        LiveBoardUpdates.PreserveMatchDetails(correctedMatch, liveMatch);
        Check(correctedMatch.Events.All(e => e.Type != "goal"), "A corrected score does not restore old goals from the cache");

        await WorkerIsolationChecks.RunAsync();
        CheckMatchDetailParsing();
        await CheckBoardDayRetrievalAsync();
        CheckVarzesh3Source();
        var promotionText = LiveBoardPromotionPublisher.FormatMessage(-1001234567890, 42);
        Check(promotionText.Contains("<b>بورد زندهٔ فوتبال</b>", StringComparison.Ordinal)
            && promotionText.Contains("<a href=\"https://t.me/c/1234567890/42\">📌 مشاهدهٔ بورد زنده</a>", StringComparison.Ordinal),
            "The daily promotion links directly to the pinned message of its own channel");


        var liveBeforeEvent = new MatchDto
        {
            Status = MatchStatus.Live, HomeScore = 1, AwayScore = 1, HasDetailedEvents = true,
            Events = liveMatch.Events.Where(e => e.Minute != 64).ToList()
        };
        var changedMatch = new MatchDto
        {
            CompetitionName = liveMatch.CompetitionName, HomeTeam = liveMatch.HomeTeam, AwayTeam = liveMatch.AwayTeam,
            Status = MatchStatus.Live, HomeScore = 2, AwayScore = 1, Minute = 72, HasDetailedEvents = true,
            Events = new List<MatchEvent>(liveMatch.Events)
            {
                new() { Type = "substitution", Team = "سپاهان", Player = "رضا", OtherPlayer = "علی", Minute = 71 }
            }
        };
        var checkedAt = DateTimeOffset.Parse("2026-11-27T12:30:00Z");
        LiveBoardUpdates.UpdateHighlights(changedMatch, liveBeforeEvent, checkedAt);
        var changeText = formatter.Format(new List<MatchDto> { changedMatch }, null);
        Check(changedMatch.RecentEvents.Count == 2 && changeText.Contains("✨ ⚽ ۶۴′ گل")
            && changeText.Contains("✨ 🔄 ۷۱′ تعویض") && changeText.Contains("↑ رضا / ↓ علی")
            && !changeText.Contains("✨ 🟥"), "Only newly observed events are highlighted under the match");
        var unchangedMatch = new MatchDto
        {
            Status = MatchStatus.Live, HomeScore = 2, AwayScore = 1, HasDetailedEvents = true,
            Events = changedMatch.Events
        };
        LiveBoardUpdates.UpdateHighlights(unchangedMatch, changedMatch, checkedAt.AddMinutes(1));
        Check(unchangedMatch.RecentEventsUntil == changedMatch.RecentEventsUntil,
            "Repeated snapshots do not restart the event highlight window");
        var laterMatch = new MatchDto
        {
            Status = MatchStatus.Live, HomeScore = 2, AwayScore = 1, HasDetailedEvents = true,
            Events = changedMatch.Events
        };
        LiveBoardUpdates.UpdateHighlights(laterMatch, changedMatch, checkedAt.AddMinutes(2));
        Check(laterMatch.RecentEvents.Count == 0, "Fresh marker expires after two minutes");
        Check(liveText.Contains("مالکیت توپ: ۵۸٪ | ۴۲٪"),
            "Live statistics use Persian labels and preserve real zero values");
        var denseBoard = Enumerable.Range(1, 40).Select(count =>
            formatter.Format(Enumerable.Repeat(liveMatch, count).ToList(), null))
            .First(text => !text.Contains("📊") && !text.Contains("بازی دیگر در این پیام جا نشد"));
        Check(denseBoard.Contains("⚽ ۱۸′ گل · آلان"), "Long boards drop statistics before match events");
        Check(!denseBoard.Contains("━━━━━━━━━━━━") && denseBoard.Contains("</blockquote>"),
            "The compact live board retains Telegram quotes without drawn separators");

        var halftimeMatch = new MatchDto
        {
            CompetitionName = "لیگ نخبگان آسیا",
            HomeTeam = "استقلال",
            AwayTeam = "العین",
            HomeTeamFa = "استقلال",
            AwayTeamFa = "العین",
            StartUtc = DateTimeOffset.UtcNow.AddHours(-2),
            Status = MatchStatus.Halftime,
            HomeScore = 0,
            AwayScore = 0
        };
        var htText = formatter.Format(new List<MatchDto> { halftimeMatch }, DateTimeOffset.UtcNow);
        Check(htText.Contains("بین دو نیمه"), "Halftime status shown");
        Check(!htText.Contains("📊"), "Unavailable statistics are omitted");

        var extraTimeMatch = new MatchDto
        {
            CompetitionName = "لیگ قهرمانان اروپا",
            HomeTeam = "آاِک آتن",
            AwayTeam = "رئال مادرید",
            HomeTeamFa = "آأيك أثينا",
            AwayTeamFa = "رئال مدريد",
            StartUtc = DateTimeOffset.UtcNow.AddHours(-1),
            Status = MatchStatus.ExtraTime,
            HomeScore = 1,
            AwayScore = 1,
            HomeScoreEt = 2,
            AwayScoreEt = 1
        };
        var etText = formatter.Format(new List<MatchDto> { extraTimeMatch }, DateTimeOffset.UtcNow);
        Check(etText.Contains("وقت اضافه"), "Extra time status shown");
        Check(etText.Contains("۱–۱ (۲–۱)"), "Extra time score shown");

        var penaltyMatch = new MatchDto
        {
            CompetitionName = "لیگ قهرمانان آسیا ۲",
            HomeTeam = "الاهلی",
            AwayTeam = "سپاهان",
            HomeTeamFa = "الأهلي",
            AwayTeamFa = "سپاهان",
            StartUtc = DateTimeOffset.UtcNow,
            Status = MatchStatus.PenaltyShootout,
            HomeScore = 1,
            AwayScore = 1,
            HomeScorePen = 3,
            AwayScorePen = 4
        };
        var penText = formatter.Format(new List<MatchDto> { penaltyMatch }, DateTimeOffset.UtcNow);
        Check(penText.Contains("ضربات پنالتی"), "Penalty status shown");
        Check(penText.Contains("پنالتی ۳–۴"), "Penalty score shown");

        var upcomingMatch = new MatchDto
        {
            CompetitionName = "لیگ برتر انگلیس",
            HomeTeam = "Nottingham Forest",
            AwayTeam = "Chelsea",
            HomeTeamFa = "",
            AwayTeamFa = "",
            SourceCompetitionId = "47",
            StartUtc = DateTimeOffset.Parse("2026-11-27T12:45:00Z"),
            Status = MatchStatus.Upcoming
        };
        var upText = formatter.Format(new List<MatchDto> { upcomingMatch }, DateTimeOffset.UtcNow);
        Check(upText.Contains("Nottingham Forest – Chelsea"), "Upcoming match displays the provided team names unchanged");
        Check(upText.Contains("۱۶:۱۵") && upText.Contains("📅 <b>برنامهٔ بازی‌های امروز</b>")
            && upText.Contains("🇬🇧 <b>لیگ برتر انگلیس</b>"), "Upcoming view uses Persian time and styled sections");
        Check(PersianTeamNames.Translate("Borussia Mönchengladbach") == "بوروسیا مونشن‌گلادباخ"
            && PersianTeamNames.Translate("Aluminium Arak") == "آلومینیوم اراک"
            && !System.Text.RegularExpressions.Regex.IsMatch(PersianTeamNames.Translate("Futbol Žilina"), "[A-Za-z]"),
            "Recognized names are localized and new Latin names are transliterated");
        var knownTeamsMatch = new MatchDto
        {
            HomeTeam = "FC Bayern München",
            AwayTeam = "Al‑Gharafa SC",
            Status = MatchStatus.Upcoming
        };
        var localizedTeams = formatter.Format([knownTeamsMatch], null);
        Check(localizedTeams.Contains("FC Bayern München – Al‑Gharafa SC"), "Board leaves provider team names unchanged");
        knownTeamsMatch.AwayTeam = "Futbol Žilina";
        var unknownTeam = formatter.Format([knownTeamsMatch], null);
        Check(unknownTeam.Contains("FC Bayern München – Futbol Žilina"), "Board preserves unknown team spellings");

        var asianMatch = new MatchDto
        {
            CompetitionName = "لیگ نخبگان آسیا", HomeTeam = "Jeonbuk Hyundai Motors FC", AwayTeam = "Gamba Osaka",
            Status = MatchStatus.Live, HomeScore = 1, AwayScore = 0,
            Events = [new MatchEvent { Type = "goal", Team = "Jeonbuk Hyundai Motors FC", Minute = 49 }]
        };
        var asianText = formatter.Format([asianMatch], null);
        Check(asianText.Contains("<b>Jeonbuk Hyundai Motors FC ۱–۰ Gamba Osaka</b>")
            && asianText.Contains("⚽ ۴۹′ گل"),
            "Provider names remain unchanged in score and event lines");
        var namesFromOtherCompetitions = new Dictionary<string, string>
        {
            ["Bodø/Glimt"] = "بودو گلیمت", ["FK Qarabağ"] = "قره‌باغ", ["Club Brugge KV"] = "کلوب بروژ",
            ["Kyoto Sanga F.C."] = "کیوتو سانگا", ["Johor Darul Ta’zim FC"] = "جوهور دارالتعظیم",
            ["Côte d’Ivoire"] = "ساحل عاج", ["Curaçao"] = "کوراسائو", ["Türkiye"] = "ترکیه",
            ["ＦＣ Ｓｅｏｕｌ"] = "اف‌سی سئول"
        };
        Check(namesFromOtherCompetitions.All(team => PersianTeamNames.Translate(team.Key) == team.Value),
            "Asian and European clubs and World Cup teams use canonical Persian names across provider variants");
        asianMatch.HomeTeamFa = "جونبوک Hyundai";
        asianMatch.AwayTeam = "Łódź ＦＣ";
        asianMatch.Events[0].Team = "Łódź FC";
        var normalized = WebUtility.HtmlDecode(formatter.Format([asianMatch], null)
            .Replace("<b>", "").Replace("</b>", "").Replace("<blockquote>", "").Replace("</blockquote>", ""));
        Check(normalized.Contains("Jeonbuk Hyundai Motors FC") && normalized.Contains("Łódź FC")
            && normalized.Contains("Łódź ＦＣ"), "Original team and event names are not transliterated or replaced");
        var midnightUtc = DateTimeOffset.Parse("2026-11-27T20:30:00Z");
        var beforeMidnight = LiveBoardMatchDay.GetUtcBounds(midnightUtc.AddSeconds(-1));
        var afterMidnight = LiveBoardMatchDay.GetUtcBounds(midnightUtc);
        var oneAmUtc = midnightUtc.AddHours(1);
        var afterOneAm = LiveBoardMatchDay.GetUtcBounds(oneAmUtc);
        Check(beforeMidnight.Start == afterMidnight.Start && afterMidnight.End == oneAmUtc
            && afterOneAm.Start == oneAmUtc && afterOneAm.End == oneAmUtc.AddDays(1),
            "Live board day resets at 01:00 Tehran time");
        var staleFetch = midnightUtc.AddSeconds(-1);
        Check(formatter.Format(new List<MatchDto>(), staleFetch, boardTime: staleFetch).Contains("جمعه ۶ آذر ۱۴۰۵")
            && formatter.Format(new List<MatchDto>(), staleFetch, boardTime: midnightUtc).Contains("جمعه ۶ آذر ۱۴۰۵")
            && formatter.Format(new List<MatchDto>(), staleFetch, boardTime: oneAmUtc).Contains("شنبه ۷ آذر ۱۴۰۵"),
            "The Persian board date changes at 01:00 Tehran time");
        Check(formatter.Format(new List<MatchDto>(), midnightUtc).Contains("فعلاً بازی‌ای برای امروز در دسترس نیست."),
            "Empty live board refers to today's fixtures");

        var finishedMatch = new MatchDto
        {
            CompetitionName = "بوندس‌لیگا",
            HomeTeam = "بایرن",
            AwayTeam = "دورتموند",
            HomeTeamFa = "بائرن ميونخ",
            AwayTeamFa = "بوروسيا دورتموند",
            StartUtc = DateTimeOffset.UtcNow.AddHours(-5),
            Status = MatchStatus.Finished,
            HomeScore = 3,
            AwayScore = 2
        };
        var finText = formatter.Format(new List<MatchDto> { finishedMatch }, DateTimeOffset.UtcNow);
        Check(finText.Contains("پایان"), "Finished status shown");
        Check(finText.Contains("بایرن <b>۳–۲</b> دورتموند"),
            "The board preserves the source spelling in persisted results");
        upcomingMatch.StartUtc = DateTimeOffset.Parse("2026-11-27T20:00:00Z");
        var mixed = formatter.Format([liveMatch, finishedMatch, upcomingMatch], null, boardTime: checkedAt);
        Check(mixed.Contains("برنامهٔ بازی‌های امروز") && mixed.Contains("دقیقهٔ ۷۲")
            && mixed.Contains("پایان") && mixed.Contains("۲۳:۳۰") && mixed.Contains("Nottingham Forest – Chelsea"),
            "Today's schedule displays a 23:30 fixture and a final result alongside a live match");
        var refreshed = formatter.Format([upcomingMatch], checkedAt.AddMinutes(5), boardTime: checkedAt);
        Check(refreshed.Contains("آخرین به‌روزرسانی ۱۶:۰۵") && !refreshed.Contains("به وقت تهران") && refreshed.Contains("۲۳:۳۰")
            && !refreshed.Contains("FotMob", StringComparison.OrdinalIgnoreCase)
            && !refreshed.Contains("واکشی") && !refreshed.Contains("ناموفق"), "Board only shows match and update information");
        finishedMatch.Statistics = new MatchStatistics(new(58, 42), null, null, null);
        finishedMatch.Events.Add(new MatchEvent { Type = "goal", Team = finishedMatch.HomeTeam, Minute = 72 });
        finishedMatch.RecentEvents = [new MatchEvent { Type = "redcard", Minute = 90 }];
        var archive = LiveBoardMessageFormatter.FormatYesterday(staleFetch.AddDays(-1), [finishedMatch]);
        var combined = formatter.Format([liveMatch], staleFetch, boardTime: staleFetch, yesterday: archive);
        var quote = combined.IndexOf("<blockquote expandable>", StringComparison.Ordinal);
        Check(quote > 0 && combined[..quote].Contains("بازی‌های زنده")
            && combined[quote..].Contains("پنجشنبه ۵ آذر ۱۴۰۵")
            && combined[quote..].Contains("بایرن <b>۳–۲</b> دورتموند")
            && !combined[quote..].Contains("⚽ گل")
            && !combined[quote..].Contains("مالکیت توپ")
            && combined.EndsWith("</blockquote>", StringComparison.Ordinal),
            "Yesterday's local date and final score render without details inside Telegram's expandable quote");
        var finishedToday = formatter.Format([finishedMatch], null);
        Check(finishedToday.Contains("پایان") && !finishedToday.Contains("مالکیت توپ") && !finishedToday.Contains("⚽ گل")
            && !finishedToday.Contains("تازه") && !finishedToday.Contains("<video"), "Today's finished match also displays only its result");

        var ongoing = formatter.Format([upcomingMatch, asianMatch, liveMatch], null);
        Check(ongoing.Contains("بورد زندهٔ فوتبال") && ongoing.Contains("برنامهٔ بازی‌های امروز")
            && !ongoing.Contains("<video"), "Live matches render as Telegram HTML text");
        var highlighted = formatter.Format([changedMatch], staleFetch, boardTime: staleFetch,
            yesterday: archive);
        var archiveDetails = highlighted.IndexOf("<blockquote expandable>", StringComparison.Ordinal);
        Check(highlighted.Contains("✨ ⚽ ۶۴′ گل", StringComparison.Ordinal) && archiveDetails > 0
            && !highlighted.Contains("<video") && highlighted.EndsWith("</blockquote>", StringComparison.Ordinal),
            "Recent events and yesterday's results remain in the text board");
        var redCardMatch = new MatchDto
        {
            Status = MatchStatus.Live,
            RecentEvents = [new MatchEvent { Type = "redcard", Minute = 80 }]
        };
        var redCardBoard = formatter.Format([redCardMatch], null);
        Check(redCardBoard.Contains("تازه · اخراج") && !redCardBoard.Contains("<video"),
            "A newly detected red card appears as text");

        // HTML encoding
        var encodedMatch = new MatchDto
        {
            CompetitionName = "تست &amp; <tag>",
            HomeTeam = "t<e>st",
            AwayTeam = "a&m",
            StartUtc = DateTimeOffset.UtcNow,
            Status = MatchStatus.Upcoming
        };
        var encText = formatter.Format(new List<MatchDto> { encodedMatch }, DateTimeOffset.UtcNow);
        Check(encText.Contains("&lt;"), "HTML encoded less-than");
        Check(encText.Contains("&amp;"), "HTML encoded ampersand");

        // 4096 char limit
        var manyMatches = new List<MatchDto>();
        for (int i = 0; i < 500; i++)
        {
            manyMatches.Add(new MatchDto
            {
                CompetitionName = "لیگ برتر ایران",
                HomeTeam = $"تیم{i}",
                AwayTeam = $"تیم{i + 1}",
                StartUtc = DateTimeOffset.UtcNow,
                Status = MatchStatus.Upcoming,
                HomeScore = 0,
                AwayScore = 0
            });
        }
        var longText = formatter.Format(manyMatches, DateTimeOffset.UtcNow);
        Check(longText.Length <= 4096, $"Long message truncated to {longText.Length} chars");
        Check(longText.Contains("بازی دیگر در این پیام جا نشد"), "Missed matches count shown");
        var longArchive = LiveBoardMessageFormatter.FormatYesterday(staleFetch.AddDays(-1),
            Enumerable.Repeat(finishedMatch, 500).ToList());
        var longCombined = formatter.Format(manyMatches, staleFetch, boardTime: staleFetch, yesterday: longArchive);
        Check(longCombined.Length <= 4096 && longCombined.EndsWith("</blockquote>", StringComparison.Ordinal)
            && longArchive.Contains("بازی دیگر در این پیام جا نشد"),
            "Today's fixtures and yesterday's expandable results share Telegram's message limit");

        var emptyArchive = LiveBoardMessageFormatter.FormatYesterday(staleFetch.AddDays(-1), []);
        Check(emptyArchive.Contains("فعلاً بازی‌ای برای دیروز در دسترس نیست.") && !emptyArchive.Contains("⚠️"),
            "Empty archive uses a neutral message");

        liveMatch.SourceUrl = "https://www.fotmob.com/matches/example";
        liveMatch.DetailUrl = liveMatch.SourceUrl;
        var archivedFailure = LiveBoardMessageFormatter.FormatYesterday(staleFetch.AddDays(-1), [], refreshIncomplete: true);
        var failedRefresh = formatter.Format([], null, yesterday: archivedFailure, refreshIncomplete: true);
        Check(failedRefresh.Contains("به‌روزرسانی بازی‌های امروز فعلاً ممکن نیست.")
            && failedRefresh.Contains("به‌روزرسانی بازی‌های دیروز فعلاً ممکن نیست.")
            && !failedRefresh.Contains("فعلاً بازی‌ای"), "A failed refresh is distinguishable from an empty fixture list");
        var partialRefresh = formatter.Format([liveMatch], staleFetch, refreshIncomplete: true);
        Check(partialRefresh.Contains("اطلاعات بعضی بازی‌ها ممکن است به‌روز نباشد.")
            && partialRefresh.Contains("پرسپولیس")
            && !partialRefresh.Contains("fotmob", StringComparison.OrdinalIgnoreCase)
            && !partialRefresh.Contains("https://"), "The board retains match data and never displays the source links during an outage");

        Console.WriteLine("PASS: Live board formatter tests");
    }

    private static string GetRepositoryRoot()
    {
        return Path.Combine(AppContext.BaseDirectory, "../../../../../");
    }

    private static void CheckMatchDetailParsing()
    {
        using var detail = JsonDocument.Parse("""
            {
                "general": { "matchId": 123, "parentLeagueId": 523 },
                "header": {
                    "status": { "utcTime": "2026-11-27T16:00:00Z", "started": true, "liveTime": { "short": "65′" } },
                    "teams": [{ "name": "Persepolis", "score": 1 }, { "name": "Sepahan", "score": 0 }],
                    "events": {
                        "homeTeamGoals": { "Scorer": [{ "time": 25, "player": { "name": "Scorer" } }] }
                    }
                },
                "content": {
                    "matchFacts": {
                        "events": {
                            "events": [
                                { "type": "Goal", "time": 25, "isHome": true, "player": { "name": "Scorer" } },
                                { "type": "Card", "card": "Red", "time": 40, "isHome": false },
                                { "type": "Card", "card": "Yellow", "time": 62, "isHome": true },
                                { "type": "Substitution", "time": 64, "isHome": false,
                                    "swap": [{ "name": "Player 1" }, { "name": "Player 2" }] }
                            ]
                        }
                    }
                }
            }
            """);
        var match = FotMobScraperService.ParseMatchDetail(detail.RootElement, "https://example.com/matches/123", "123", "523");
        Check(match.Events.Count(e => e.Type == "goal") == 1
            && match.Events.Any(e => e.Type == "redcard" && e.Minute == 40 && e.Team == "Sepahan"),
            "The timeline fills missing events without duplicating goals from the match summary");
        var known = new MatchDto { Status = MatchStatus.Live, Minute = 60 };
        var board = new LiveBoardMessageFormatter().Format([match], null);
        var row = board.IndexOf("دقیقهٔ ۶۵", StringComparison.Ordinal);
        Check(row >= 0 && !LiveBoardUpdates.IsEarlierMatchState(match, known) && LiveBoardUpdates.IsEarlierMatchState(known, match)
            && LiveBoardUpdates.IsEarlierMatchState(new MatchDto { Status = MatchStatus.Halftime }, match)
            && board.IndexOf("🟨 ۶۲′ کارت زرد", StringComparison.Ordinal) > row
            && board.IndexOf("🔄 ۶۴′ تعویض", StringComparison.Ordinal) > row,
            "Minute 65 supersedes minute 60 and shows reported cards and substitutions under the match immediately");
    }

    private static void CheckVarzesh3Source()
    {
        // Fixtures use the visible Varzesh3 calendar structure and actual Persian dates.
        const string calendar = """
            [
              {"id":"477534","leagueId":"64","league":"جی لیگ ژاپن - هفته 18","order":21,"date":"1405/09/13","time":"13:00",
               "home":"اف سی توکیو","away":"کاوازاکی","homeScore":"0","awayScore":"0","status":"41'","url":"/football/match/477534/test"},
              {"id":"477535","leagueId":"64","league":"جی لیگ ژاپن - هفته 18","order":21,"date":"1405/09/14","time":"07:30",
               "home":"چیبا","away":"کاشیما آنتلرز","homeScore":"","awayScore":"","status":"","url":"/football/match/477535/test"},
              {"id":"486217","leagueId":"6","league":"لیگ برتر ایران - هفته 15","order":1,"date":"1405/09/12","time":"16:15",
               "home":"ذوب آهن","away":"استقلال","homeScore":"1","awayScore":"2","status":"نتیجه نهایی","url":"/football/match/486217/test"}
            ]
            """;
        using var sampleRows = JsonDocument.Parse(calendar);
        var rows = sampleRows.RootElement.EnumerateArray().ToArray();
        string Observation(string active, JsonElement[] fixtures, string[] headers, bool empty = false) =>
            JsonSerializer.Serialize(new { active, rows = fixtures, dateHeaders = headers,
                sportsMatchCount = fixtures.Length, empty });
        const string apiCalendar = """
            [
              {"id":6,"title":"لیگ برتر ایران - هفته 15","sport":1,"link":"/football/league/6/test","dates":[
                {"date":"1405/09/12","matches":[{"id":486217,"startOnUtc":"2026-12-03T12:45:00Z","time":"16:15",
                  "status":7,"statusTitle":"نتیجه نهایی","host":{"name":"ذوب آهن"},"guest":{"name":"استقلال"},
                  "goals":{"host":1,"guest":2},"link":"/football/match/486217/test"}]},
                {"date":"1405/09/14","matches":[{"id":486216,"startOnUtc":"2026-12-05T12:45:00Z","time":"16:15",
                  "status":1,"host":{"name":"ملوان"},"guest":{"name":"شمس آذر قزوین"},"link":"/football/match/486216/test"}]}]},
              {"id":209,"title":"بسکتبال","sport":4,"link":"/basketball/league/209/test","dates":[
                {"date":"1405/09/14","matches":[{"id":9}]}]}
            ]
            """;
        Check(Varzesh3LiveBoardService.TryParseApiCalendar(apiCalendar, new DateOnly(2026, 12, 3), out var apiYesterday)
            && apiYesterday.Count == 1 && apiYesterday[0].Status == MatchStatus.Finished
            && apiYesterday[0].HomeScore == 1 && apiYesterday[0].AwayScore == 2,
            "The public JSON calendar supplies the previous day's verified football results");
        Check(Varzesh3LiveBoardService.TryParseApiCalendar(apiCalendar, new DateOnly(2026, 12, 5), out var apiTomorrow)
            && apiTomorrow.Count == 1 && apiTomorrow[0].Status == MatchStatus.Upcoming
            && apiTomorrow[0].HomeTeam == "ملوان", "The JSON calendar supplies tomorrow without mixing other sports");
        Check(!Varzesh3LiveBoardService.TryParseApiCalendar(apiCalendar, new DateOnly(2026, 12, 4), out _),
            "An API response without the requested date is not a successful calendar");
        var refreshNow = DateTimeOffset.Parse("2026-12-04T10:00:07Z");
        var previousFetch = refreshNow.AddMinutes(-5);
        Check(LiveBoardBackgroundService.NextCalendarRefresh(-1, null, refreshNow) == refreshNow
            && LiveBoardBackgroundService.NextCalendarRefresh(-1, previousFetch, refreshNow) == null
            && LiveBoardBackgroundService.NextCalendarRefresh(-1, refreshNow.AddDays(-1), refreshNow) == refreshNow,
            "Yesterday is fetched once successfully per Tehran day");
        Check(LiveBoardBackgroundService.NextCalendarRefresh(0, null, refreshNow) == refreshNow
            && LiveBoardBackgroundService.NextCalendarRefresh(0, previousFetch, refreshNow.AddHours(1)) == null,
            "Today's calendar is loaded once successfully and then reused");
        Check(LiveBoardBackgroundService.NextCalendarRefresh(1, previousFetch, refreshNow) == previousFetch.AddMinutes(20),
            "Tomorrow's saved calendar is checked after twenty minutes");
        Check(LiveBoardBackgroundService.ShouldPollMatch(new MatchDto { Status = MatchStatus.Live }, refreshNow)
            && LiveBoardBackgroundService.ShouldPollMatch(new MatchDto { Status = MatchStatus.Upcoming, StartUtc = refreshNow }, refreshNow)
            && !LiveBoardBackgroundService.ShouldPollMatch(new MatchDto { Status = MatchStatus.Upcoming, StartUtc = refreshNow.AddMinutes(1) }, refreshNow)
            && !LiveBoardBackgroundService.ShouldPollMatch(new MatchDto { Status = MatchStatus.Finished }, refreshNow),
            "Only live games and due kickoff probes use the live polling loop");
        var todayDate = new DateOnly(2026, 12, 4);
        var tomorrowDate = todayDate.AddDays(1);
        var yesterdayDate = todayDate.AddDays(-1);
        var todayObservation = Observation("امروز", [rows[0], rows[1]], ["1405/09/13", "1405/09/14"]);
        Check(Varzesh3LiveBoardService.TryReadSelectedDay(todayObservation, "امروز", todayDate, out var todayRows, out _)
            && todayRows.Count == 1 && todayRows[0].SourceMatchId == "v3:477534",
            "The today tab cannot contaminate the tomorrow snapshot with its next-day fixtures");
        var staleTomorrow = Observation("فردا", [rows[0], rows[1]], ["1405/09/13", "1405/09/14"]);
        Check(!Varzesh3LiveBoardService.TryReadSelectedDay(staleTomorrow, "فردا", tomorrowDate, out _, out _),
            "An active tomorrow label with stale today fixtures must not be accepted");
        Check(!Varzesh3LiveBoardService.TryReadSelectedDay(Observation("فردا", [], [], empty: true),
            "فردا", tomorrowDate, out _, out _), "An undated empty marker cannot confirm tomorrow's calendar");
        Check(LiveBoardBackgroundService.NextCalendarRefresh(1, previousFetch, refreshNow, 0) <= refreshNow,
            "An empty saved tomorrow calendar is retried promptly after restart");
        var loadedTomorrow = Observation("فردا", [rows[1]], ["1405/09/14"]);
        Check(Varzesh3LiveBoardService.TryReadSelectedDay(loadedTomorrow, "فردا", tomorrowDate, out var tomorrowRows, out _)
            && tomorrowRows.Count == 1 && tomorrowRows[0].SourceMatchId == "v3:477535",
            "Tomorrow is read only from its independently confirmed date tab");
        var loadedYesterday = Observation("دیروز", [rows[2]], ["1405/09/12"]);
        Check(Varzesh3LiveBoardService.TryReadSelectedDay(loadedYesterday, "دیروز", yesterdayDate, out var yesterdayRows, out _)
            && yesterdayRows.Count == 1 && yesterdayRows[0].Status == MatchStatus.Finished,
            "Yesterday retains the confirmed final result");
        Check(!Varzesh3LiveBoardService.TryReadSelectedDay(Observation("دیروز", [], []), "دیروز", yesterdayDate, out _, out _),
            "An active but still loading blank tab is not an empty calendar");
        Check(!Varzesh3LiveBoardService.TryReadSelectedDay(loadedTomorrow, "دیروز", yesterdayDate, out _, out _),
            "A different active tab cannot be stored for the requested date");
        var matches = Varzesh3LiveBoardService.ParseCalendar(calendar);
        var live = matches[0];
        Check(matches.Count == 3 && live.SourceMatchId == "v3:477534" && live.SourceCompetitionId == "v3:64"
            && live.Status == MatchStatus.Live && live.Minute == 41 && live.HomeScore == 0,
            "Varzesh3 calendar identifies live matches and uses source-scoped IDs");
        Check(live.StartUtc == DateTimeOffset.Parse("2026-12-04T09:30:00Z")
            && matches[1].StartUtc == DateTimeOffset.Parse("2026-12-05T04:00:00Z")
            && matches[2].Status == MatchStatus.Finished, "Persian calendar dates map to the actual Tehran day");
        Check(Varzesh3LiveBoardService.ParseStatus("پایان نیمه", true) == MatchStatus.Halftime,
            "Varzesh3 halftime is not mistaken for full time");
        const string detail = """
            {"home":"اف سی توکیو","away":"کاوازاکی","homeScore":"1","awayScore":"0","status":"پایان نیمه","live":true,
             "hasEvents":true,"events":[
               {"type":"کارت زرد","side":"home","minute":"6'","player":"اینامورا","otherPlayer":""},
               {"type":"کارت زرد","side":"away","minute":"25'","player":"تانیگوچی","otherPlayer":""},
               {"type":"گل به خودی","side":"home","minute":"45+2'","player":"ناگاکورا","otherPlayer":"مارسلو ریان"}],
             "stats":{"مالکیت توپ":["%50","%50"],"مجموع شوت ها":["7","5"],"شوت در چارچوب":["3","2"],"کرنر":["4","2"]}}
            """;
        var apiPrior = live.Copy();
        apiPrior.SourceMatchId = "v3:497496";
        const string apiDetail = """
            {"id":497496,"status":2,"statusTitle":"زنده","liveTime":"45+2",
             "host":{"name":"میزبان"},"guest":{"name":"میهمان"},"goals":{"host":1,"guest":0},
             "events":[{"side":0,"description":"گل دقیقه 45","time":"45+2","strickerName":"بازیکن الف","assisterName":"پاسور"},
             {"side":1,"description":"کارت زرد","time":"20","offendingPlayerName":"بازیکن ب"},
             {"side":1,"description":"تعویض","time":"30","incomingPlayerName":"ورودی","outgoingPlayerName":"خروجی"}]}
            """;
        var apiMatch = Varzesh3LiveBoardService.ParseApiDetail(apiDetail, apiPrior);
        Check(apiMatch is { Status: MatchStatus.Live, HomeScore: 1, Minute: 45, HasDetailedEvents: true }
            && apiMatch.Events.Any(e => e.Type == "goal" && e.Team == apiPrior.HomeTeam && e.DisplayMinute == "45+2" && e.OtherPlayer == "پاسور")
            && apiMatch.Events.Any(e => e.Type == "yellowcard" && e.Team == apiPrior.AwayTeam)
            && apiMatch.Events.Any(e => e.Type == "substitution" && e.Player == "ورودی" && e.OtherPlayer == "خروجی"),
            "Hybrid match API reads real event structure");
        Check(Varzesh3LiveBoardService.ParseApiDetail(apiDetail.Replace("زنده", "پایان نیمه اول"), apiPrior)?.Status == MatchStatus.Halftime
            && Varzesh3LiveBoardService.ParseApiDetail(apiDetail.Replace("زنده", "پایان نیمه دوم"), apiPrior)?.Status == MatchStatus.Finished,
            "API promptly recognizes halftime and full time");
        Check(Varzesh3LiveBoardService.ParseApiDetail(apiDetail.Replace("497496", "497497"), apiPrior) == null
            && Varzesh3LiveBoardService.ParseApiDetail("invalid", apiPrior) == null,
            "Hybrid match API rejects invalid or mismatched match payloads");
        var current = Varzesh3LiveBoardService.ParseDetail(detail, live);
        Check(current is { Status: MatchStatus.Halftime, HomeScore: 1, HasDetailedEvents: true }
            && current.Events.Any(e => e.Type == "goal" && e.Team == live.HomeTeam && e.DisplayMinute == "45+2")
            && current.Events.Any(e => e.Type == "yellowcard" && e.Team == live.AwayTeam)
            && current.Statistics?.Possession == new MatchStatistic(50, 50)
            && current.Statistics.ShotsOnTarget == new MatchStatistic(3, 2), "Varzesh3 details carry events and real stats");
        Check(Varzesh3LiveBoardService.ParseApiStatus("2", "نتیجه نهایی", true) == MatchStatus.Finished
            && Varzesh3LiveBoardService.ParseApiStatus("7", "زنده", true) == MatchStatus.Finished,
            "Explicit final result overrides stale live marker");
        var overdue = new MatchDto { Status = MatchStatus.Upcoming, StartUtc = DateTimeOffset.Parse("2026-12-04T12:00:00Z") };
        var recoveryTime = overdue.StartUtc.AddHours(6);
        Check(LiveBoardBackgroundService.NeedsStatusVerification(overdue, recoveryTime) &&
            !LiveBoardBackgroundService.ShouldPollMatch(overdue, recoveryTime),
            "An old missed kickoff remains eligible for low-frequency status reconciliation");
        overdue.Status = MatchStatus.Finished;
        Check(!LiveBoardBackgroundService.NeedsStatusVerification(overdue, recoveryTime),
            "Verified finished matches do not need periodic status reconciliation");
        var laterScore = apiPrior.Copy();
        laterScore.Status = MatchStatus.Live;
        laterScore.Minute = 50;
        laterScore.HomeScore = 1;
        laterScore.AwayScore = 0;
        laterScore.Events = [];
        LiveBoardUpdates.EnrichLiveDetails(laterScore, apiMatch!);
        Check(laterScore.Minute == 50 && laterScore.Events.Any(e => e.Type == "goal" && e.Player == "بازیکن الف"),
            "A slower detail response enriches the newer score without rolling the minute back");
        Check(LiveBoardMessageFormatter.CountRichTextCharacters("<p>گل</p>") < System.Text.Encoding.UTF8.GetByteCount("<p>گل</p>"),
            "Rich text limit counts visible characters rather than HTML bytes");
        var archiveTime = DateTimeOffset.Parse("2026-12-04T16:30:00Z");
        var archiveMatch = apiPrior.Copy();
        archiveMatch.Status = MatchStatus.Finished;
        archiveMatch.StartUtc = archiveTime.AddHours(-2);
        archiveMatch.HomeScore = 1;
        archiveMatch.AwayScore = 0;
        var archiveApi = archiveMatch.Copy();
        archiveApi.HasDetailedEvents = true;
        archiveApi.Events = apiMatch!.Events;
        var archivePage = archiveMatch.Copy();
        archivePage.Statistics = new MatchStatistics(new(55, 45), new(6, 4), null, null);
        Check(LiveBoardBackgroundService.NeedsArchiveDetails(archiveMatch, archiveTime)
            && !LiveBoardBackgroundService.ShouldPollMatch(archiveMatch, archiveTime),
            "Final matches belong exclusively to the archive lane");
        var partialArchive = LiveBoardBackgroundService.MergeArchivedDetails(archiveMatch, archiveApi, null, archiveTime);
        Check(partialArchive.ArchivedEventsAt != null && partialArchive.ArchivedStatisticsAt == null
            && LiveBoardBackgroundService.NeedsArchiveDetails(partialArchive, archiveTime),
            "A successful archive source is not discarded when the other source fails");
        var fullArchive = LiveBoardBackgroundService.MergeArchivedDetails(partialArchive, null, archivePage, archiveTime);
        var persistedArchive = JsonSerializer.Deserialize<MatchDto>(JsonSerializer.Serialize(fullArchive))!;
        Check(!LiveBoardBackgroundService.NeedsArchiveDetails(persistedArchive, archiveTime)
            && persistedArchive.Events.Count > 0 && persistedArchive.Statistics?.Possession == new MatchStatistic(55, 45),
            "Final archive details and completion markers survive a restart");
        var staleTime = DateTimeOffset.Parse("2026-12-04T16:50:00Z");
        var stalled = live.Copy();
        stalled.LastLiveProgressUtc = staleTime.AddMinutes(-10);
        var unchanged = stalled.Copy();
        LiveBoardUpdates.ObserveLiveProgress(unchanged, stalled, staleTime);
        Check(LiveBoardUpdates.IsLiveStatusStale(unchanged, staleTime), "Repeated stale minute is not a new live observation");
        var staleBoard = LiveBoardMessageFormatter.FormatSourceBoard([unchanged], staleTime, staleTime, 15, new HashSet<int>());
        Check(!staleBoard.Split("<hr/>", 2)[0].Contains(unchanged.HomeTeam) && staleBoard.Contains("وضعیت نهایی تأیید نشده"),
            "A stalled match is removed from live presentation without inventing full time");
        var freshlyConfirmed = unchanged.Copy();
        freshlyConfirmed.StartUtc = staleTime.AddHours(-1);
        freshlyConfirmed.LastStatusFetchedAt = staleTime;
        Check(LiveBoardUpdates.ShouldDisplayLive(freshlyConfirmed, staleTime),
            "A recently confirmed live match is not hidden merely because its minute is temporarily unchanged");
        var discovered = LiveBoardBackgroundService.DiscoverLiveMatches([freshlyConfirmed], new HashSet<string>(),
            DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(staleTime).Date), staleTime).ToList();
        Check(discovered.Count == 1 && discovered[0].LastStatusFetchedAt == staleTime,
            "The live source can discover a match missing from a cached calendar");
        var upcoming = freshlyConfirmed.Copy();
        upcoming.Status = MatchStatus.Upcoming;
        upcoming.StartUtc = staleTime.AddHours(1);
        var statusObservation = freshlyConfirmed.Copy();
        statusObservation.Status = MatchStatus.Postponed;
        statusObservation.HomeTeam = "Different feed name";
        var updatedStatus = LiveBoardUpdates.ApplyScoreboardStatus(upcoming, statusObservation, staleTime);
        Check(updatedStatus?.Status == MatchStatus.Postponed && updatedStatus.StartUtc == upcoming.StartUtc
            && updatedStatus.HomeTeam == upcoming.HomeTeam,
            "A status check can postpone an upcoming match while preserving its cached kickoff and team name");
        Check(LiveBoardUpdates.ApplyScoreboardStatus(upcoming, upcoming, staleTime) == null,
            "An unchanged upcoming status does not rewrite the saved board");
        var heartbeat = freshlyConfirmed.Copy();
        heartbeat.Minute = null;
        heartbeat.Events = [];
        var confirmedWithoutMinute = LiveBoardUpdates.ApplyScoreboardStatus(freshlyConfirmed, heartbeat, staleTime.AddSeconds(20));
        Check(confirmedWithoutMinute != null && confirmedWithoutMinute.Minute == freshlyConfirmed.Minute
            && confirmedWithoutMinute.LastStatusFetchedAt == staleTime.AddSeconds(20)
            && LiveBoardUpdates.ShouldDisplayLive(confirmedWithoutMinute, staleTime.AddSeconds(20)),
            "A fresh live heartbeat without a minute keeps the game visible and preserves its last known minute");
        var liveBoard = LiveBoardMessageFormatter.FormatSourceBoard([freshlyConfirmed], staleTime, staleTime, 15, new HashSet<int>());
        var todaySection = liveBoard.Split("<details><summary>📅 بازی‌های امروز", 2)[1].Split("</details>", 2)[0];
        Check(liveBoard.Contains("بازی‌های زنده") && todaySection.Contains("<b>در جریان</b>")
            && todaySection.Contains(freshlyConfirmed.HomeTeam), "A live game stays in today's fixtures with its running status");
        var liveSection = liveBoard.Split("<hr/>", 2)[0];
        const string centeredMatch = """<blockquote><table compact><tr><td align="center">""";
        Check(liveSection.Contains(centeredMatch)
            && !liveSection.Contains("<aside>")
            && liveSection.Contains(freshlyConfirmed.HomeTeam)
            && liveSection.Contains(freshlyConfirmed.AwayTeam)
            && !liveSection.Contains("<tg-emoji"), "Live matches center text inside a full-width native quote without team logos");
        var animatedBoard = LiveBoardMessageFormatter.FormatSourceBoard([freshlyConfirmed], staleTime, staleTime,
            15, new HashSet<int>(), animateLiveIndicator: true);
        const string staticLiveHeading = "<p>🟢 <b>بازی‌های زنده</b></p>";
        const string animatedLiveHeading = """<p><tg-emoji emoji-id="5927051870592835051">📝</tg-emoji> <b>بازی‌های زنده</b></p>""";
        Check(animatedBoard == liveBoard.Replace(staticLiveHeading, animatedLiveHeading, StringComparison.Ordinal)
            && animatedBoard.Contains(animatedLiveHeading, StringComparison.Ordinal),
            "The animated green dot uses Telegram's matching alternative emoji and changes only the live section heading");
        Check(!LiveBoardBackgroundService.CanStartArchive([freshlyConfirmed], staleTime)
            && LiveBoardBackgroundService.CanStartArchive([archiveMatch], staleTime),
            "Archive jobs yield to live work");
        var finished = unchanged.Copy();
        finished.Status = MatchStatus.Finished;
        var finishedBoard = LiveBoardMessageFormatter.FormatSourceBoard([finished], staleTime, staleTime, 15, new HashSet<int>());
        Check(LiveBoardMessageFormatter.FormatSourceBoard([finished], staleTime, staleTime,
                15, new HashSet<int>(), animateLiveIndicator: true) == finishedBoard,
            "The green indicator does not animate when no match is live");
        todaySection = finishedBoard.Split("<details><summary>📅 بازی‌های امروز", 2)[1].Split("</details>", 2)[0];
        Check(todaySection.Contains($"""{finished.HomeTeam} <b>""")
            && todaySection.Contains(finished.AwayTeam)
            && !todaySection.Contains("پایان بازی")
            && !todaySection.Contains("در جریان"),
            "The same row in today's fixtures shows only the teams and result after full time");
        Check(!LiveBoardUpdates.IsEarlierMatchState(finished, unchanged) &&
            LiveBoardUpdates.IsEarlierMatchState(unchanged, finished), "Confirmed full time wins over stale live responses");
        var now = DateTimeOffset.Parse("2026-12-04T10:00:00Z");
        static string PersianDigits(int n) => string.Concat(n.ToString().Select(c => (char)('۰' + c - '0')));
        var tomorrow = Enumerable.Range(1, 108).Select(i => new MatchDto
        {
            SourceMatchId = $"v3:test-{i}", SourceCompetitionId = "v3:3", CompetitionName = "لیگ آزمایشی",
            HomeTeam = $"تیم میزبان {PersianDigits(i)} الف", AwayTeam = $"تیم مهمان {PersianDigits(i)} ب", Status = MatchStatus.Upcoming,
            StartUtc = matches[1].StartUtc.AddMinutes(i)
        }).ToList();
        var todaysSchedule = Enumerable.Range(1, 39).Select(i => new MatchDto
        {
            SourceMatchId = $"v3:today-{i}", SourceCompetitionId = "v3:6", CompetitionName = "لیگ امروز",
            HomeTeam = $"میزبان امروز {PersianDigits(i)} الف", AwayTeam = $"مهمان امروز {PersianDigits(i)} ب",
            Status = MatchStatus.Upcoming, StartUtc = now.AddHours(3).AddMinutes(i)
        }).ToList();
        var yesterdaysResults = Enumerable.Range(1, 32).Select(i => new MatchDto
        {
            SourceMatchId = $"v3:yesterday-{i}", SourceCompetitionId = "v3:6", CompetitionName = "لیگ دیروز",
            HomeTeam = $"میزبان دیروز {PersianDigits(i)} الف", AwayTeam = $"مهمان دیروز {PersianDigits(i)} ب",
            Status = MatchStatus.Finished, HomeScore = 1, AwayScore = 0, StartUtc = now.AddDays(-1).AddMinutes(i)
        }).ToList();
        List<MatchDto> allFixtures = [current!, matches[2], ..tomorrow, ..todaysSchedule, ..yesterdaysResults];
        var board = LiveBoardMessageFormatter.FormatSourceBoard(allFixtures, now, now, 10, new HashSet<int> { -1, 0, 1 });
        var preciseTime = LiveBoardMessageFormatter.FormatSourceBoard(allFixtures, now, now.AddSeconds(7), 10, new HashSet<int>());
        Check(preciseTime.Contains("آخرین به‌روزرسانی ۱۳:۳۰:۰۷"), "The board shows the actual data-fetch seconds in Tehran time");
        Check(!board.Contains("ورزش سه") && !board.Contains("━━━━━━━━━━━━")
            && board.Contains("اف سی توکیو"), "Single rich board preserves source names");
        Check(board.Contains("<details><summary>📅 بازی‌های امروز") && board.Contains("<details><summary>📅 بازی‌های دیروز")
            && board.Contains("<details><summary>📅 بازی‌های فردا"), "Today, yesterday and tomorrow are collapsible sections of one message");
        Check(board.Split("<hr/>").Length == 4 && !board.Contains("<aside>")
            && !board.Contains("<table bordered") && !board.Contains("<table striped")
            && board.Split("<hr/>").All(section => section.Contains("""<td align="center">""")),
            "All four sections use native dividers and centered rows without table borders or stripes");
        var anotherLive = freshlyConfirmed.Copy();
        anotherLive.SourceMatchId = "v3:second-live";
        anotherLive.HomeTeam = "میزبان زندهٔ دوم";
        var groupedBoard = LiveBoardMessageFormatter.FormatSourceBoard(
            [freshlyConfirmed, anotherLive], staleTime, staleTime, 15, new HashSet<int>());
        var sections = groupedBoard.Split("<hr/>");
        Check(sections.Length == 4 && sections[0].Split(centeredMatch).Length == 3
            && sections[1].Split(centeredMatch).Length == 3
            && sections[0].Contains(freshlyConfirmed.HomeTeam) && sections[0].Contains(anotherLive.HomeTeam)
            && sections.All(section => !section.Contains("<blockquote><details>") && !section.Contains("<aside>"))
            && sections.Skip(1).All(section => section.Contains("<details><summary>"))
            && finishedBoard.Contains("<p>🟢 <b>بازی‌های زنده</b></p>"),
            "Each match has one centered block while league headings and daily sections stay unboxed");
        Check(allFixtures.All(m => board.Contains(m.HomeTeam) && board.Contains(m.AwayTeam))
            && LiveBoardMessageFormatter.CountRichTextCharacters(board) <= 32768
            && !board.Contains("بازی دیگر در این پیام جا نشد"), "All 181 fixtures fit in the single rich board");
        var packedFixtures = Enumerable.Range(1, 510).Select(i =>
        {
            var fixture = tomorrow[0].Copy();
            fixture.SourceMatchId = $"v3:packed-{i}";
            fixture.HomeTeam = $"میزبان {PersianDigits(i)} الف";
            return fixture;
        }).ToList();
        var packedBoard = LiveBoardMessageFormatter.FormatSourceBoard(packedFixtures, now, now, 10, new HashSet<int>());
        Check(packedBoard.Split("""<td align="center">""").Length == 2 && !packedBoard.Contains("<blockquote>")
            && packedFixtures.All(m => packedBoard.Contains(m.HomeTeam)),
            "An oversized board keeps all fixtures centered in a compact list");
        Check(!board.Contains("اطلاعات این روز ممکن است") && !board.Contains("اطلاعات قابل تأیید")
            && !board.Contains("بازی‌ای برای این روز ثبت نشده است"), "Incomplete fetches do not show unwanted warnings or false empty results");
    }

    private static async Task CheckBoardDayRetrievalAsync()
    {
        const string calendar = """
            {
                "details": { "id": 523 },
                "fixtures": {
                    "allMatches": [
                        {
                            "id": 123, "pageUrl": "/matches/123",
                            "home": { "name": "Persepolis" }, "away": { "name": "Sepahan" },
                            "status": {
                                "utcTime": "2026-11-30T20:30:00Z", "started": true, "finished": true, "scoreStr": "2 - 1"
                            }
                        },
                        {
                            "id": 456, "pageUrl": "/matches/456",
                            "home": { "name": "Persepolis" }, "away": { "name": "Sepahan" },
                            "status": {
                                "utcTime": "2026-11-30T21:30:00Z", "started": true, "scoreStr": "1 - 0",
                                "liveTime": { "short": "39\u200e’\u200e" }
                            }
                        }
                    ]
                }
            }
            """;
        const string final = """
            {
                "general": { "matchId": 123, "parentLeagueId": 523 },
                "header": {
                    "status": { "utcTime": "2026-11-30T20:30:00Z", "started": true, "finished": true },
                    "teams": [{ "name": "Persepolis", "score": 2 }, { "name": "Sepahan", "score": 1 }]
                }
            }
            """;
        const string live = """
            {
                "general": { "matchId": 456, "parentLeagueId": 523 },
                "header": {
                    "status": {
                        "utcTime": "2026-11-30T21:30:00Z", "started": true,
                        "liveTime": { "short": "90\u200e+\u200e3\u200e’\u200e" }
                    },
                    "teams": [{ "name": "Persepolis", "score": 5 }, { "name": "Sepahan", "score": 0 }]
                }
            }
            """;
        var responses = new Dictionary<string, string>
        {
            ["/fixtures"] = calendar.Insert(1, "\"padding\":\"" + new string('x', 2_000_000) + "\","),
            ["/matches/123"] = final,
            ["/matches/456"] = live
        };
        using var http = new HttpClient(new BoardPageHandler(responses));
        var scraper = new FotMobScraperService(http, NullLogger<FotMobScraperService>.Instance);
        var competition = new LiveBoardCompetition
        {
            SourceCompetitionId = "523", Name = "لیگ برتر ایران", SourceUrl = "https://example.com/fixtures"
        };
        var today = DateTimeOffset.Parse("2026-12-01T10:00:00Z");
        var yesterday = today.AddDays(-1);
        var previousDay = (await scraper.GetMatchesForDayAsync(competition, yesterday, CancellationToken.None)).Single();
        var currentDay = (await scraper.GetMatchesForDayAsync(competition, today, CancellationToken.None)).Single();
        Check(previousDay.SourceMatchId == "123" && previousDay.HasFinalDetails && previousDay.HomeScore == 2
            && currentDay.SourceMatchId == "456",
            "A 00:00-01:00 Tehran fixture stays on the preceding board day");
        var display = new LiveBoardMessageFormatter().Format([currentDay], null, boardTime: today);
        Check(currentDay.HomeScore == 5 && currentDay.Minute == 90 && display.Contains("دقیقهٔ ۹۰+۳"),
            "A newer match page supplies the score and minute, even with bidirectional formatting");

        responses.Remove("/matches/123");
        responses.Remove("/matches/456");
        var cachedFinal = new Dictionary<string, MatchDto> { [previousDay.SourceMatchId] = previousDay };
        var cachedLive = new Dictionary<string, MatchDto> { [currentDay.SourceMatchId] = currentDay };
        var preservedFinal = (await scraper.GetMatchesForDayAsync(
            competition, yesterday, CancellationToken.None, cachedFinal)).Single();
        var preservedLive = (await scraper.GetMatchesForDayAsync(
            competition, today, CancellationToken.None, cachedLive)).Single();
        Check(preservedFinal.HasFinalDetails && !preservedFinal.DetailRefreshFailed,
            "Unchanged finished results reuse confirmed detail data");
        Check(preservedLive.HomeScore == 5 && preservedLive.Minute == 90 && preservedLive.DetailRefreshFailed &&
            !currentDay.DetailRefreshFailed,
            "A stale calendar cannot roll back the latest known live score or minute when details fail");

        responses["/fixtures"] = calendar.Replace(
            "\"started\": true, \"finished\": true, \"scoreStr\": \"1 - 0\"",
            "\"started\": false, \"finished\": false",
            StringComparison.Ordinal);
        var stalePreviousDay = (await scraper.GetMatchesForDayAsync(
            competition, yesterday, CancellationToken.None, cachedFinal)).Single();
        Check(stalePreviousDay.Status == MatchStatus.Finished && stalePreviousDay.HomeScore == 2,
            "Yesterday's confirmed result survives a calendar that still lists the game as upcoming");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }

        Console.WriteLine("PASS: " + message);
    }

    private class CapturingHandler : HttpMessageHandler
    {
        public Uri RequestedUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestedUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<rss />")
            });
        }
    }

    private sealed class BoardPageHandler(IReadOnlyDictionary<string, string> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Headers.CacheControl?.NoCache != true)
                throw new InvalidOperationException("FotMob requests must revalidate cached responses.");
            if (!responses.TryGetValue(request.RequestUri.AbsolutePath, out var page))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            var html = "<script id=\"__NEXT_DATA__\">{\"props\":{\"pageProps\":" + page + "}}</script>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html) });
        }
    }
}
