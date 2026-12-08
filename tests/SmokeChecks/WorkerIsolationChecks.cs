using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Reflection;
using System.Text.Json;
using TelegramAggregator.WebAPI.BackgroundServices;
using TelegramAggregator.WebAPI.Data;
using TelegramAggregator.WebAPI.Models;
using TelegramAggregator.WebAPI.Models.LiveBoard;
using TelegramAggregator.WebAPI.Services.LiveBoard;

internal static class WorkerIsolationChecks
{
    public static async Task RunAsync()
    {
        await CheckLiveWithoutCalendarAsync();
        await CheckPartialScoreboardAsync();
        await CheckTomorrowRecoveryAsync();
        var now = DateTimeOffset.UtcNow;
        var repo = new Repository(now);
        var promotion = new Promotion();
        var scores = new Scores();
        var services = new ServiceCollection();
        services.AddSingleton<ILiveBoardRepository>(repo);
        services.AddSingleton<ILiveBoardPromotionPublisher>(promotion);
        services.AddSingleton<IVarzesh3LiveBoardService>(scores);
        using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var options = Options.Create(new AppSettings { LiveBoardSettings = new LiveBoardSettings
            { ChannelId = -1001234567890, MessageId = 42, Enabled = true } });
        using var worker = new LiveBoardPromotionBackgroundService(scopes, options,
            NullLogger<LiveBoardPromotionBackgroundService>.Instance);
        await worker.StartAsync(CancellationToken.None);
        await promotion.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var board = new LiveBoardBackgroundService(NullLogger<LiveBoardBackgroundService>.Instance, scopes, options);
        var cycle = typeof(LiveBoardBackgroundService).GetMethod("RunCycleAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        // First cycle starts snapshot reads; second integrates them and starts scores.
        for (var i = 0; i < 2; i++)
            await ((Task)cycle.Invoke(board, new object[] { options.Value.LiveBoardSettings, now, CancellationToken.None })!)
                .WaitAsync(TimeSpan.FromSeconds(5));
        await scores.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (promotion.Completed) throw new Exception("Promotion should still be blocked while scores run.");
        // A slow response must retain request ordering, not masquerade as a new observation.
        var fetch = typeof(LiveBoardBackgroundService).GetMethod("FetchLiveScoresAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)fetch.Invoke(board, new object[] { scores, CancellationToken.None })!;
        var newerAt = DateTimeOffset.UtcNow.AddMilliseconds(10);
        await Task.Delay(30);
        scores.Release.TrySetResult([]);
        await task;
        var snapshot = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var observedAt = (DateTimeOffset)snapshot.GetType().GetProperty("FetchedAt")!.GetValue(snapshot)!;
        if (observedAt >= newerAt) throw new Exception("Delayed score response was marked as fresh.");
        var prior = new MatchDto { Status = MatchStatus.Live, Minute = 60, HomeScore = 2, AwayScore = 0, LastStatusFetchedAt = newerAt };
        var stale = prior.Copy(); stale.HomeScore = 1;
        if (LiveBoardUpdates.ApplyScoreboardStatus(prior, stale, observedAt) != null)
            throw new Exception("Older parallel response overwrote a newer score.");
        promotion.Release.TrySetResult();
        await promotion.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        if (promotion.Calls != 1) throw new Exception("Promotion ignored its next daily deadline.");
        await worker.StopAsync(CancellationToken.None);
        Console.WriteLine("PASS: blocked promotion does not block scores; daily deadline and stale-response ordering");
    }

    private static async Task CheckLiveWithoutCalendarAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(now).Date);
        var match = new MatchDto { SourceMatchId = "v3:live-without-calendar", SourceCompetitionId = "v3:6",
            CompetitionName = "Test league", HomeTeam = "Live home", AwayTeam = "Live away",
            StartUtc = new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue), TimeSpan.FromMinutes(210)),
            Status = MatchStatus.Live, Minute = 12, HomeScore = 1, AwayScore = 0 };
        using var cancellation = new CancellationTokenSource();
        var blockedCalendar = new TaskCompletionSource<List<MatchDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scores = new Scores { Calendar = _ => blockedCalendar.Task.WaitAsync(cancellation.Token) };
        var services = new ServiceCollection().AddSingleton<ILiveBoardRepository>(new Repository(now) { NoSnapshots = true })
            .AddSingleton<IVarzesh3LiveBoardService>(scores);
        using var provider = services.BuildServiceProvider();
        var settings = new LiveBoardSettings { ChannelId = -1001234567890, MessageId = 42 };
        using var worker = new LiveBoardBackgroundService(NullLogger<LiveBoardBackgroundService>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new AppSettings { LiveBoardSettings = settings }));
        var cycle = typeof(LiveBoardBackgroundService).GetMethod("RunCycleAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task Tick() => await ((Task)cycle.Invoke(worker, [settings, now, cancellation.Token])!).WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Tick(); await Tick();
            if (!scores.Started.Task.IsCompleted) throw new Exception("Live scores are blocked by missing today's calendar.");
            var receivedAfter = DateTimeOffset.UtcNow;
            await Task.Delay(30);
            scores.Release.TrySetResult([match]);
            var fetch = (Task)typeof(LiveBoardBackgroundService).GetField("_liveScoresTask", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
            await fetch;
            await Tick();
            var days = (System.Collections.IDictionary)typeof(LiveBoardBackgroundService).GetField("_days", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
            var snapshot = days[today]!;
            var matches = (List<MatchDto>)snapshot.GetType().GetProperty("Matches")!.GetValue(snapshot)!;
            var clock = (DateTimeOffset)typeof(LiveBoardBackgroundService).GetField("_lastSuccessfulDataFetch", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
            var html = LiveBoardMessageFormatter.FormatSourceBoard(matches, now, clock, 20, new HashSet<int>());
            if (!html.Contains("Live home") || !matches.Any(m => m.Status.IsInProgress()))
                throw new Exception("Discovered live game was not rendered before the calendar completed.");
            if (clock < receivedAfter) throw new Exception("Board clock reports request start instead of successful receipt.");
            var next = (DateTimeOffset)typeof(LiveBoardBackgroundService).GetMethod("NextTodayStatusRefresh", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(worker, [now])!;
            if (next > now.AddSeconds(21)) throw new Exception("Score refresh lost its twenty-second schedule.");
            scores.FailLive = true;
            typeof(LiveBoardBackgroundService).GetField("_liveScoresAttempted", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(worker, default(DateTimeOffset));
            await Tick(); await Tick();
            var afterFailure = (DateTimeOffset)typeof(LiveBoardBackgroundService)
                .GetField("_lastSuccessfulDataFetch", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
            if (afterFailure != clock) throw new Exception("Failed request falsely advanced the successful receipt clock.");
        }
        finally { cancellation.Cancel(); scores.Release.TrySetResult([]); }
        Console.WriteLine("PASS: live discovery and receipt clock work while today's calendar is blocked");
    }

    private static async Task CheckPartialScoreboardAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(now).Date);
        var scheduled = new MatchDto { SourceMatchId = "v3:late-kickoff", SourceCompetitionId = "v3:6",
            CompetitionName = "Test league", HomeTeam = "Recovered home", AwayTeam = "Recovered away",
            StartUtc = LiveBoardMatchDay.GetCalendarUtcBounds(now).Start,
            Status = MatchStatus.Upcoming };
        // Use the requested Tehran date even if the suite is run just after midnight.
        var checkAt = now < scheduled.StartUtc.AddMinutes(2) ? scheduled.StartUtc.AddMinutes(2) : now;
        scheduled.StartUtc = checkAt.AddMinutes(-2);
        var visibleLive = scheduled.Copy();
        visibleLive.Status = MatchStatus.Live;
        visibleLive.Minute = 2;
        var apiLive = visibleLive.Copy();
        apiLive.SourceMatchId = "v3:healthy-live";
        apiLive.HomeTeam = "API home";
        using var cancellation = new CancellationTokenSource();
        var blockedCalendar = new TaskCompletionSource<List<MatchDto>>();
        var scores = new Scores
        {
            Calendar = _ => blockedCalendar.Task.WaitAsync(cancellation.Token),
            Visible = _ => Task.FromResult(new List<MatchDto> { visibleLive })
        };
        scores.Release.SetResult([apiLive, scheduled]);
        var services = new ServiceCollection().AddSingleton<ILiveBoardRepository>(new Repository(now) { NoSnapshots = true })
            .AddSingleton<IVarzesh3LiveBoardService>(scores);
        using var provider = services.BuildServiceProvider();
        var settings = new LiveBoardSettings { ChannelId = -1001234567890, MessageId = 42 };
        using var worker = new LiveBoardBackgroundService(NullLogger<LiveBoardBackgroundService>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new AppSettings { LiveBoardSettings = settings }));
        var cycle = typeof(LiveBoardBackgroundService).GetMethod("RunCycleAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try
        {
            for (var i = 0; i < 4; i++)
                await ((Task)cycle.Invoke(worker, [settings, checkAt, cancellation.Token])!).WaitAsync(TimeSpan.FromSeconds(5));

            var days = (System.Collections.IDictionary)typeof(LiveBoardBackgroundService)
                .GetField("_days", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
            var snapshot = days[today]!;
            var matches = (List<MatchDto>)snapshot.GetType().GetProperty("Matches")!.GetValue(snapshot)!;
            var html = LiveBoardMessageFormatter.FormatSourceBoard(matches, checkAt, now, 20, new HashSet<int>());
            if (!html.Contains("Recovered home") || !html.Contains("API home") || matches.Count(m => m.Status.IsInProgress()) != 2)
                throw new Exception("A partial JSON scoreboard hid the game available in the visible calendar.");
        }
        finally { cancellation.Cancel(); }
        Console.WriteLine("PASS: visible calendar recovers a live game from a partial successful scoreboard");
    }

    private static async Task CheckTomorrowRecoveryAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tomorrow = DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(now).Date).AddDays(1);
        var fixture = new MatchDto { SourceMatchId = "v3:tomorrow", SourceCompetitionId = "v3:6",
            CompetitionName = "Test league", HomeTeam = "Tomorrow home", AwayTeam = "Tomorrow away",
            StartUtc = new DateTimeOffset(tomorrow.ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromMinutes(210)),
            Status = MatchStatus.Upcoming };
        foreach (var (hasCachedFixture, failFetch) in new[] { (true, false), (false, false), (true, true) })
        {
            var repo = new Repository(now) { Tomorrow = tomorrow, SavedMatches = hasCachedFixture ? [fixture] : [] };
            var scraper = new Scores { Calendar = _ => failFetch
                ? Task.FromException<List<MatchDto>>(new TimeoutException("Calendar unavailable"))
                : Task.FromResult(new List<MatchDto>()) };
            var services = new ServiceCollection().AddSingleton<ILiveBoardRepository>(repo)
                .AddSingleton<IVarzesh3LiveBoardService>(scraper);
            using var provider = services.BuildServiceProvider();
            var settings = new LiveBoardSettings { ChannelId = -1001234567890, MessageId = 42 };
            using var worker = new LiveBoardBackgroundService(NullLogger<LiveBoardBackgroundService>.Instance,
                provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new AppSettings { LiveBoardSettings = settings }));
            var cycle = typeof(LiveBoardBackgroundService).GetMethod("RunCycleAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            async Task Tick() => await ((Task)cycle.Invoke(worker, [settings, now, CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 3; i++) await Tick();
            var days = (System.Collections.IDictionary)typeof(LiveBoardBackgroundService)
                .GetField("_days", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
            var snapshot = days[tomorrow]!;
            var matches = (List<MatchDto>)snapshot.GetType().GetProperty("Matches")!.GetValue(snapshot)!;
            if (hasCachedFixture && matches.Count != 1) throw new Exception("Empty tomorrow response erased saved fixtures.");
            var due = (Dictionary<DateOnly, DateTimeOffset>)typeof(LiveBoardBackgroundService)
                .GetField("_nextRefresh", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
            if (!due.TryGetValue(tomorrow, out var retry) || retry > now.AddMinutes(1))
                throw new Exception("Empty tomorrow schedule waits too long before retrying.");
            // Make the scheduled retry due and verify recovery reaches the rendered board.
            due[tomorrow] = now;
            scraper.Calendar = offset => Task.FromResult(offset == 1 ? new List<MatchDto> { fixture } : []);
            await Tick(); await Tick();
            snapshot = days[tomorrow]!;
            matches = (List<MatchDto>)snapshot.GetType().GetProperty("Matches")!.GetValue(snapshot)!;
            var html = LiveBoardMessageFormatter.FormatSourceBoard(matches, now, now, 20, new HashSet<int>());
            if (matches.Count != 1 || !html.Contains("Tomorrow home") || !html.Contains("Tomorrow away"))
                throw new Exception("Tomorrow's recovered fixtures never reached the board.");
            scraper.Release.TrySetResult([]);
        }
        Console.WriteLine("PASS: empty tomorrow response preserves fixtures, retries within a minute, and recovers after restart");
    }

    private sealed class Promotion : ILiveBoardPromotionPublisher
    {
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Completed;
        public int Calls;
        public async Task<DateTimeOffset> PublishIfDueAsync(long channelId, int id, CancellationToken ct)
        {
            Calls++;
            if (channelId != -1001234567890 || id != 42) throw new Exception("Wrong promotion target");
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            Completed = true;
            Finished.TrySetResult();
            return DateTimeOffset.UtcNow.AddDays(1);
        }
    }
    private sealed class Repository(DateTimeOffset now) : ILiveBoardRepository
    {
        public bool NoSnapshots;
        public DateOnly? Tomorrow;
        public List<MatchDto> SavedMatches = [];
        public Task<string?> GetStateAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(
            NoSnapshots ? null : key.StartsWith("pinned:") ? "true" : key.StartsWith("varzesh3:snapshot:")
                ? JsonSerializer.Serialize(new { FetchedAt = now.AddMinutes(-25), Matches = Tomorrow is { } date && key.EndsWith(date.ToString("yyyyMMdd")) ? SavedMatches : new List<MatchDto>() }) : null);
        public Task SetStateAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
        public Task<List<LiveBoardCompetition>> GetCompetitionsAsync(CancellationToken ct = default) => Task.FromResult(new List<LiveBoardCompetition>());
        public Task<List<MatchDto>> GetMatchesAsync(CancellationToken ct = default) => Task.FromResult(new List<MatchDto>());
        public Task UpsertMatchesAsync(List<MatchDto> matches, CancellationToken ct = default) => Task.CompletedTask;
    }
    private sealed class Scores : IVarzesh3LiveBoardService
    {
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<List<MatchDto>> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<int, Task<List<MatchDto>>> Calendar = _ => Task.FromResult(new List<MatchDto>());
        public Func<int, Task<List<MatchDto>>>? Visible;
        public Task<List<MatchDto>> GetDayAsync(int offset, CancellationToken ct) => Calendar(offset);
        public bool FailLive;
        public async Task<List<MatchDto>?> GetLiveScoresAsync(CancellationToken ct)
        {
            Started.TrySetResult();
            if (FailLive) throw new TimeoutException("Live source unavailable");
            return await Release.Task.WaitAsync(ct);
        }
        public Task<List<MatchDto>> GetVisibleScoresAsync(int offset, CancellationToken ct) => Visible?.Invoke(offset) ?? GetDayAsync(offset, ct);
        public Task<MatchDto?> GetStatisticsAsync(MatchDto match, CancellationToken ct) => Task.FromResult<MatchDto?>(null);
        public Task<MatchDto?> GetArchivedStatisticsAsync(MatchDto match, CancellationToken ct) => GetStatisticsAsync(match, ct);
        public Task<MatchDto?> GetDetailAsync(MatchDto match, CancellationToken ct) => GetStatisticsAsync(match, ct);
    }
}
