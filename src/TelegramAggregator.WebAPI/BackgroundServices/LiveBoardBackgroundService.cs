using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using TelegramAggregator.WebAPI.Data;
using TelegramAggregator.WebAPI.Models;
using TelegramAggregator.WebAPI.Models.LiveBoard;
using TelegramAggregator.WebAPI.Services.LiveBoard;

namespace TelegramAggregator.WebAPI.BackgroundServices;

public class LiveBoardBackgroundService(
    ILogger<LiveBoardBackgroundService> logger,
    IServiceScopeFactory scopeFactory,
    IOptions<AppSettings> appSettings) : BackgroundService
{
    private readonly Dictionary<DateOnly, DaySnapshot> _days = new();
    private readonly HashSet<DateOnly> _loadedDates = new();
    private readonly Dictionary<DateOnly, DateTimeOffset> _nextRefresh = new();
    private readonly Dictionary<DateOnly, Task<DaySnapshot?>> _calendarTasks = new();
    private readonly Dictionary<string, Task<DetailSnapshot>> _detailTasks = new();
    private DateTimeOffset? _lastSuccessfulDataFetch;
    private DateOnly _lastCycleDay;
    private readonly HashSet<DateOnly> _failedDays = new();
    private readonly Dictionary<int, string> _fingerprints = new();
    private readonly Dictionary<string, DateTimeOffset> _detailAttempted = new();
    private int? _pinnedMessageId;
    private DateTimeOffset _editAllowedAfter;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = appSettings.Value.LiveBoardSettings;
        if (!settings.ChannelId.ToString().StartsWith("-100", StringComparison.Ordinal))
        {
            logger.LogError("Live board requires a Telegram channel ID starting with -100.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            try
            {
                await RunCycleAsync(settings, started, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Varzesh3 live board cycle failed.");
            }
            var now = DateTimeOffset.UtcNow;
            var liveInterval = TimeSpan.FromSeconds(Math.Max(1, settings.LiveRefreshSeconds));
            var delay = HasLiveWork(now) ? liveInterval - (now - started)
                : TimeSpan.FromMinutes(Math.Max(1, settings.OfflineRefreshMinutes));
            var nextKickoff = AllMatches(now).Where(m => m.Status == MatchStatus.Upcoming && m.StartUtc > now)
                .Select(m => (TimeSpan?)(m.StartUtc - now)).Min();
            if (nextKickoff is { } next && next < delay) delay = next;
            var nextRefresh = _nextRefresh.Values.Where(t => t > now)
                .Select(t => (TimeSpan?)(t - now)).Min();
            if (nextRefresh is { } refreshDelay && refreshDelay < delay) delay = refreshDelay;
            if ((_calendarTasks.Count > 0 || _detailTasks.Count > 0) && delay > TimeSpan.FromSeconds(1))
                delay = TimeSpan.FromSeconds(1); // integrate completed results without waiting for slow requests

            var nextDetail = AllMatches(now).Where(m => ShouldPollMatch(m, now) && !_detailTasks.ContainsKey(m.SourceMatchId))
                .Select(m => (TimeSpan?)(_detailAttempted.GetValueOrDefault(m.SourceMatchId) + liveInterval - now)).Min();
            if (nextDetail is { } detailDelay && detailDelay < delay)
                delay = detailDelay;
            var toMidnight = LiveBoardMatchDay.GetCalendarUtcBounds(now).End - now;
            if (toMidnight < delay) delay = toMidnight;
            await Task.Delay(delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay, stoppingToken);
        }
    }

    private async Task RunCycleAsync(LiveBoardSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
        var today = ToDate(now);
        if (_lastCycleDay != today)
        {
            _lastCycleDay = today;
            _lastSuccessfulDataFetch = null;
            _nextRefresh.Clear(); // each calendar is fetched once again on a new Tehran day
        }
        var desired = new[] { -1, 0, 1 }.Select(offset => (Offset: offset, Date: today.AddDays(offset))).ToList();
        foreach (var date in _days.Keys.Concat(_nextRefresh.Keys).Concat(_loadedDates).Distinct().Where(date => !desired.Any(d => d.Date == date)).ToList())
        {
            _days.Remove(date);
            _loadedDates.Remove(date);
            _nextRefresh.Remove(date);
            _failedDays.Remove(date);
        }
        foreach (var date in _calendarTasks.Keys.Where(date => !desired.Any(d => d.Date == date)).ToList())
            _calendarTasks.Remove(date);
        foreach (var (_, date) in desired)
        {
            if (_days.ContainsKey(date) || _loadedDates.Contains(date)) continue;
            var stored = await repo.GetStateAsync(SnapshotKey(date), ct);
            _loadedDates.Add(date);
            if (stored != null && JsonSerializer.Deserialize<DaySnapshot>(stored) is { } snapshot)
                _days[date] = snapshot;
        }

        var previous = AllMatches(now).ToDictionary(m => m.SourceMatchId);
        var changed = new HashSet<DateOnly>();
        var incomplete = new HashSet<int>();

        // Calendar requests own their scopes and run independently. A stalled
        // yesterday/tomorrow request never delays the live board or today's refresh.
        foreach (var (_, date) in desired)
        {
            if (!_calendarTasks.TryGetValue(date, out var task) || !task.IsCompleted) continue;
            _calendarTasks.Remove(date);
            var fresh = await task;
            if (fresh == null)
            {
                _failedDays.Add(date);
                _nextRefresh[date] = now.AddSeconds(20);
                continue;
            }

            var matches = fresh.Matches.Select(match =>
            {
                if (!previous.TryGetValue(match.SourceMatchId, out var prior) || prior.StartUtc != match.StartUtc)
                    return match;
                if (LiveBoardUpdates.IsEarlierMatchState(match, prior) ||
                    match.Status == MatchStatus.Unknown && prior.Status != MatchStatus.Unknown)
                    return prior.Copy();
                LiveBoardUpdates.PreserveMatchDetails(match, prior);
                LiveBoardUpdates.UpdateHighlights(match, prior, fresh.FetchedAt);
                return match;
            }).ToList();
            // The producer validates dated fixtures. Keep a second guard at the cache boundary.
            if (matches.Any(m => ToDate(m.StartUtc) != date))
            {
                _failedDays.Add(date);
                _nextRefresh[date] = now.AddSeconds(20);
                continue;
            }
            _days[date] = new DaySnapshot(fresh.FetchedAt, matches);
            _failedDays.Remove(date);
            _nextRefresh.Remove(date);
            changed.Add(date);
            RecordSuccessfulFetch(fresh.FetchedAt);
        }

        foreach (var (offset, date) in desired.OrderBy(d => d.Offset == 0 ? 0 : 1))
        {
            if (_calendarTasks.ContainsKey(date)) continue;
            // A successful snapshot is fetched only once per Tehran day, including
            // after a worker restart. Only failed/missing calendars are retried.
            if (_days.TryGetValue(date, out var saved) && !ShouldFetchCalendar(saved.FetchedAt, now))
                continue;
            if (_nextRefresh.TryGetValue(date, out var next) && next > now) continue;
            _calendarTasks[date] = FetchCalendarAsync(offset, date, today, ct);
            _nextRefresh[date] = now.AddSeconds(20);
        }
        if (ToDate(DateTimeOffset.UtcNow) != today) return;

        // Detail requests are independent of the daily calendars and of each
        // other. Even a slow detail page never blocks publication of fresh results.
        var current = AllMatches(now).ToDictionary(m => m.SourceMatchId);
        var detailed = new Dictionary<string, MatchDto>();
        foreach (var (id, task) in _detailTasks.Where(x => x.Value.IsCompleted).ToList())
        {
            _detailTasks.Remove(id);
            var result = await task;
            if (!current.TryGetValue(id, out var prior)) continue;
            if (result.Match is { } update && update.StartUtc == prior.StartUtc
                && !LiveBoardUpdates.IsEarlierMatchState(update, prior)
                && !(update.Status == MatchStatus.Unknown && prior.Status != MatchStatus.Unknown))
            {
                LiveBoardUpdates.PreserveMatchDetails(update, prior);
                LiveBoardUpdates.UpdateHighlights(update, prior, result.FetchedAt);
                detailed[id] = update;
                if (update.Status.IsInProgress() || prior.Status.IsInProgress() || update.Status == MatchStatus.Finished)
                    RecordSuccessfulFetch(result.FetchedAt);
            }
            else if (prior.Status.IsInProgress())
            {
                var copy = prior.Copy();
                copy.DetailRefreshFailed = true;
                detailed[id] = copy;
            }
        }
        foreach (var date in _days.Keys.ToList())
        {
            var snapshot = _days[date];
            if (!snapshot.Matches.Any(m => detailed.ContainsKey(m.SourceMatchId))) continue;
            _days[date] = new DaySnapshot(snapshot.FetchedAt,
                snapshot.Matches.Select(m => detailed.GetValueOrDefault(m.SourceMatchId, m)).ToList());
            changed.Add(date);
        }

        // Probe scheduled matches at kickoff until their live state is confirmed.
        // Never poll future fixtures or finished matches as part of the live loop.
        var detailInterval = TimeSpan.FromSeconds(Math.Max(1, settings.LiveRefreshSeconds));
        var candidates = AllMatches(now).Where(m => ShouldPollMatch(m, now))
            .OrderBy(m => _detailAttempted.GetValueOrDefault(m.SourceMatchId)).ToList();
        var activeDetailIds = candidates.Select(m => m.SourceMatchId).ToHashSet();
        foreach (var id in _detailAttempted.Keys.Where(id => !activeDetailIds.Contains(id) && !_detailTasks.ContainsKey(id)).ToList())
            _detailAttempted.Remove(id);
        foreach (var match in candidates)
        {
            if (_detailTasks.Count >= 4) break;
            if (_detailTasks.ContainsKey(match.SourceMatchId)) continue;
            if (_detailAttempted.TryGetValue(match.SourceMatchId, out var lastAttempt) && now - lastAttempt < detailInterval)
                continue;
            _detailAttempted[match.SourceMatchId] = now;
            _detailTasks[match.SourceMatchId] = FetchDetailAsync(match, settings.LiveRefreshSeconds, ct);
        }

        foreach (var date in changed)
            await repo.SetStateAsync(SnapshotKey(date), JsonSerializer.Serialize(_days[date]), ct);

        if (ToDate(DateTimeOffset.UtcNow) != today) return;
        var matchesToShow = AllMatches(now).Select(m =>
        {
            if (m.RecentEventsUntil > now || m.RecentEvents.Count == 0) return m;
            var copy = m.Copy();
            copy.RecentEvents = [];
            copy.RecentEventsUntil = null;
            return copy;
        }).ToList();
        foreach (var (offset, date) in desired)
        {
            if (!_days.TryGetValue(date, out var data) || _failedDays.Contains(date)
                || ShouldFetchCalendar(data.FetchedAt, now)
                || matchesToShow.Any(m => ToDate(m.StartUtc) == date && m.DetailRefreshFailed))
                incomplete.Add(offset);
        }
        var lastFetch = _days.Values.Select(snapshot => (DateTimeOffset?)snapshot.FetchedAt).Max();
        if (_lastSuccessfulDataFetch is { } liveFetch && (lastFetch == null || liveFetch > lastFetch.Value))
            lastFetch = liveFetch;
        // Don't replace a previously published board with blank data during startup.
        if (lastFetch == null && _days.Count == 0) return;
        var content = LiveBoardMessageFormatter.FormatSourceBoard(matchesToShow, now, lastFetch,
            settings.LiveRefreshSeconds, incomplete);
        await PublishBoardAsync(scope.ServiceProvider, repo, settings, content, ct);
    }

    private async Task<DaySnapshot?> FetchCalendarAsync(int offset, DateOnly date, DateOnly startedDay, CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var scraper = scope.ServiceProvider.GetRequiredService<IVarzesh3LiveBoardService>();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(55));
            var matches = await scraper.GetDayAsync(offset, budget.Token);
            var fetchedAt = DateTimeOffset.UtcNow;
            if (ToDate(fetchedAt) != startedDay || matches.Any(m => ToDate(m.StartUtc) != date))
                return null;
            logger.LogInformation("Varzesh3 calendar {Date} returned {Count} football matches.", date, matches.Count);
            return new DaySnapshot(fetchedAt, matches);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read Varzesh3 calendar for {Date}.", date);
            return null;
        }
    }

    private async Task<DetailSnapshot> FetchDetailAsync(MatchDto match, int refreshSeconds, CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var scraper = scope.ServiceProvider.GetRequiredService<IVarzesh3LiveBoardService>();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(Math.Max(8, refreshSeconds)));
            var update = await scraper.GetDetailAsync(match, budget.Token);
            return new DetailSnapshot(update, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new DetailSnapshot(null, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not refresh Varzesh3 match {MatchId}.", match.SourceMatchId);
            return new DetailSnapshot(null, DateTimeOffset.UtcNow);
        }
    }

    private void RecordSuccessfulFetch(DateTimeOffset fetchedAt)
    {
        if (_lastSuccessfulDataFetch == null || fetchedAt > _lastSuccessfulDataFetch.Value)
            _lastSuccessfulDataFetch = fetchedAt;
    }

    internal static bool ShouldFetchCalendar(DateTimeOffset? fetchedAt, DateTimeOffset now) =>
        fetchedAt == null || ToDate(fetchedAt.Value) != ToDate(now);

    private static DateOnly ToDate(DateTimeOffset time) => DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(time).Date);
    private static string SnapshotKey(DateOnly date) => $"varzesh3:snapshot:v3:{date:yyyyMMdd}";
    private IEnumerable<MatchDto> AllMatches(DateTimeOffset now)
    {
        var today = ToDate(now);
        return _days.SelectMany(x => x.Value.Matches.Select(m => (Date: x.Key, x.Value.FetchedAt, Match: m)))
            .Where(x => x.Date == ToDate(x.Match.StartUtc)
                && x.Date >= today.AddDays(-1) && x.Date <= today.AddDays(1))
            .OrderByDescending(x => x.FetchedAt)
            .Select(x => x.Match).DistinctBy(m => m.SourceMatchId);
    }
    internal static bool ShouldPollMatch(MatchDto match, DateTimeOffset now) => match.Status.IsInProgress()
        || match.Status == MatchStatus.Upcoming && match.StartUtc <= now && match.StartUtc >= now.AddHours(-4);

    private bool HasLiveWork(DateTimeOffset now) => AllMatches(now).Any(m => ShouldPollMatch(m, now));

    private async Task PublishBoardAsync(IServiceProvider services, ILiveBoardRepository repo,
        LiveBoardSettings settings, string content, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow < _editAllowedAfter) return;
        var bot = services.GetRequiredService<ITelegramBotClient>();
        // Reuse the current pinned message (including the previous text-format board).
        // The API supports editing its content to a rich message with the same ID.
        var messageId = _pinnedMessageId ??= await EnsureBoardMessagePinnedAsync(services, repo, bot, settings, content, ct);
        await PublishRichBoardAsync(repo, bot, settings, messageId, content, ct);
    }

    private async Task PublishRichBoardAsync(ILiveBoardRepository repo, ITelegramBotClient bot,
        LiveBoardSettings settings, int messageId, string content, CancellationToken ct)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var key = $"published:{settings.ChannelId}:{messageId}";
        if (!_fingerprints.TryGetValue(messageId, out var previous))
            previous = await repo.GetStateAsync(key, ct);
        if (previous == fingerprint || DateTimeOffset.UtcNow < _editAllowedAfter) return;
        try
        {
            await RetryEditAsync(() => bot.EditMessageText(settings.ChannelId, messageId, text: null,
                richMessage: new InputRichMessage { Html = content, IsRtl = true }, cancellationToken: ct), ct);
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 429)
        {
            _editAllowedAfter = DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, ex.Parameters?.RetryAfter ?? 30));
            logger.LogWarning("Telegram rate limited board edits until {RetryAt}.", _editAllowedAfter);
            return;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400 && ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase)) { }
        catch (RequestException ex) when (!ct.IsCancellationRequested && IsTransientEditFailure(ex))
        {
            logger.LogWarning("Could not edit rich board; keeping existing message.");
            return;
        }
        _fingerprints[messageId] = fingerprint;
        await repo.SetStateAsync(key, fingerprint, ct);
    }

    internal static async Task RetryEditAsync(Func<Task> edit, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await edit();
                return;
            }
            catch (RequestException ex) when (attempt < 2 && !ct.IsCancellationRequested && IsTransientEditFailure(ex))
            {
                // Updating a known message is safe to retry even if Telegram already received the edit.
                await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 1 : 3), ct);
            }
        }
    }

    private static bool IsTransientEditFailure(RequestException exception)
    {
        for (var cause = exception.InnerException; cause != null; cause = cause.InnerException)
        {
            if (cause is SocketException { SocketErrorCode: SocketError.ConnectionReset
                or SocketError.NetworkReset or SocketError.ConnectionAborted or SocketError.TimedOut })
                return true;
        }
        return false;
    }

    private async Task<int> EnsureBoardMessagePinnedAsync(
        IServiceProvider services, ILiveBoardRepository repo, ITelegramBotClient bot,
        LiveBoardSettings settings, string content, CancellationToken ct)
    {
        var messageId = await GetMessageIdAsync(settings, repo, ct)
            ?? await GetOrCreateBoardMessageAsync(services, repo, bot, settings, content, ct);
        var pinnedKey = $"pinned:{settings.ChannelId}:{messageId}";
        if (await repo.GetStateAsync(pinnedKey, ct) == "true")
            return messageId;

        try
        {
            await bot.PinChatMessage(settings.ChannelId, messageId, disableNotification: true, cancellationToken: ct);
        }
        catch (ApiRequestException ex)
        {
            throw new InvalidOperationException(
                $"Could not pin live board message {messageId}. Check the bot's channel administrator rights.", ex);
        }

        await repo.SetStateAsync(pinnedKey, "true", ct);
        logger.LogInformation("Pinned live board message {MessageId} in channel {ChannelId}.", messageId, settings.ChannelId);
        return messageId;
    }

    private static async Task<int> GetOrCreateBoardMessageAsync(
        IServiceProvider services, ILiveBoardRepository repo, ITelegramBotClient bot, LiveBoardSettings settings, string content, CancellationToken ct)
    {
        var db = services.GetRequiredService<TelegramAggregatorContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({settings.ChannelId})", ct);
        if (await GetMessageIdAsync(settings, repo, ct) is int existingId)
            return existingId;

        var sent = await bot.SendRichMessage(settings.ChannelId,
            new InputRichMessage { Html = content, IsRtl = true }, disableNotification: true, cancellationToken: ct);
        await repo.SetStateAsync(MessageKey(settings.ChannelId), sent.MessageId.ToString(), CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return sent.MessageId;
    }

    private static async Task<int?> GetMessageIdAsync(LiveBoardSettings settings, ILiveBoardRepository repo, CancellationToken ct)
    {
        if (settings.MessageId > 0)
            return settings.MessageId;

        return int.TryParse(await repo.GetStateAsync(MessageKey(settings.ChannelId), ct), out var id) && id > 0
            ? id : null;
    }

    private static string MessageKey(long channelId) => $"messageId:{channelId}";

    private sealed record DaySnapshot(DateTimeOffset FetchedAt, List<MatchDto> Matches);
    private sealed record DetailSnapshot(MatchDto? Match, DateTimeOffset FetchedAt);
}
