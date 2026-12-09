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
    IOptions<AppSettings> appSettings,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan CalendarRefreshInterval = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MissingTomorrowRetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TodayStatusInterval = TimeSpan.FromSeconds(LiveBoardSettings.TodayStatusRefreshSeconds);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<DateOnly, DaySnapshot> _days = new();
    private readonly HashSet<DateOnly> _loadedDates = new();
    private readonly Dictionary<DateOnly, DateTimeOffset> _nextRefresh = new();
    private readonly Dictionary<DateOnly, (DateOnly StartedDay, Task<DaySnapshot?> Fetch)> _calendarTasks = new();
    private readonly Dictionary<DateOnly, Task<DaySnapshot?>> _snapshotReads = new();
    private readonly Dictionary<DateOnly, Task<bool>> _snapshotWrites = new();
    private readonly HashSet<DateOnly> _dirtyDates = new();
    private readonly Dictionary<string, Task<DetailSnapshot>> _detailTasks = new();
    private readonly Dictionary<string, Task<DetailSnapshot>> _statisticsTasks = new();
    private readonly Dictionary<string, DateTimeOffset> _statisticsAttempted = new();
    private readonly Dictionary<string, DateTimeOffset> _apiSuccess = new();
    private readonly Dictionary<string, DateTimeOffset> _eventApiSuccess = new();
    private Task? _publishTask;
    private Task<ArchiveSnapshot>? _archiveTask;
    private CancellationTokenSource? _archiveCancellation;
    private DateTimeOffset _archiveNextAllowed;
    private readonly Dictionary<string, DateTimeOffset> _archiveRetryAt = new();
    private Task<DaySnapshot?>? _liveScoresTask;
    private readonly Dictionary<DateOnly, Task<DaySnapshot?>> _verificationTasks = new();
    private readonly Dictionary<DateOnly, DateTimeOffset> _verificationDue = new();
    private DateTimeOffset _liveScoresAttempted;
    private bool _scoreFeedNeedsFallback;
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
            var started = _clock.GetUtcNow();
            try
            {
                await RunCycleAsync(settings, started, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Varzesh3 live board cycle failed.");
            }
            var now = _clock.GetUtcNow();
            var liveInterval = TimeSpan.FromSeconds(Math.Max(1, settings.LiveRefreshSeconds));
            var delay = HasLiveWork(now) ? liveInterval - (now - started)
                : TimeSpan.FromMinutes(Math.Max(1, settings.OfflineRefreshMinutes));
            if (AllMatches(now).Any(m => NeedsStatusVerification(m, now)) && delay > TimeSpan.FromSeconds(60)) delay = TimeSpan.FromSeconds(60);
            if (AllMatches(now).Any(m => NeedsArchiveDetails(m, now)) && delay > TimeSpan.FromSeconds(30)) delay = TimeSpan.FromSeconds(30);
            var nextKickoff = AllMatches(now).Where(m => m.Status == MatchStatus.Upcoming && m.StartUtc > now)
                .Select(m => (TimeSpan?)(m.StartUtc - now)).Min();
            if (nextKickoff is { } next && next < delay) delay = next;
            var nextRefresh = _nextRefresh.Values.Select(t => (TimeSpan?)(t - now)).Min();
            if (nextRefresh is { } refreshDelay && refreshDelay < delay) delay = refreshDelay;
            var fetching = _calendarTasks.Count > 0 || _snapshotReads.Count > 0 || _detailTasks.Count > 0
                || _statisticsTasks.Count > 0 || _liveScoresTask != null || _verificationTasks.Count > 0 || _archiveTask != null;
            if (fetching && delay > TimeSpan.FromSeconds(1))
                delay = TimeSpan.FromSeconds(1); // integrate completed results without waiting for slow requests

            if (_liveScoresTask == null && NextTodayStatusRefresh(now) is { } nextStatus)
            {
                var scoreDelay = nextStatus - now;
                if (scoreDelay < delay) delay = scoreDelay;
            }
            var detailInterval = TimeSpan.FromSeconds(Math.Max(30, settings.LiveRefreshSeconds));
            var nextDetail = AllMatches(now).Where(m => ShouldPollMatch(m, now) && !_detailTasks.ContainsKey(m.SourceMatchId))
                .Select(m => (TimeSpan?)(_detailAttempted.GetValueOrDefault(m.SourceMatchId) + detailInterval - now)).Min();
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
        var today = ToDate(now);
        if (_lastCycleDay != today)
        {
            _lastCycleDay = today;
            _liveScoresAttempted = default;
            _scoreFeedNeedsFallback = false;
            _nextRefresh.Clear();
            // Offsets on outstanding requests refer to the old Tehran day.
            _calendarTasks.Clear();
        }
        var desired = new[] { -1, 0, 1 }.Select(offset => (Offset: offset, Date: today.AddDays(offset))).ToList();
        var dates = desired.Select(d => d.Date).ToHashSet();
        foreach (var date in _days.Keys.Concat(_nextRefresh.Keys).Concat(_loadedDates).Where(date => !dates.Contains(date)).Distinct().ToList())
        {
            _days.Remove(date);
            _loadedDates.Remove(date);
            _nextRefresh.Remove(date);
            _failedDays.Remove(date);
        }
        foreach (var date in _calendarTasks.Keys.Where(date => !dates.Contains(date)).ToList())
            _calendarTasks.Remove(date);
        foreach (var date in _snapshotReads.Keys.Where(date => !dates.Contains(date)).ToList())
            _snapshotReads.Remove(date);
        foreach (var (_, date) in desired)
        {
            if (_loadedDates.Contains(date)) continue;
            if (!_snapshotReads.TryGetValue(date, out var read))
            {
                _snapshotReads[date] = LoadSnapshotAsync(date, ct);
                continue;
            }
            if (!read.IsCompleted) continue;

            var stored = await read;
            _snapshotReads.Remove(date);
            _loadedDates.Add(date);
            if (stored != null)
            {
                foreach (var match in stored.Matches.Where(m => m.Status.IsInProgress() && m.LastLiveProgressUtc == null))
                    match.LastLiveProgressUtc = stored.FetchedAt;

                if (_days.TryGetValue(date, out var currentDay))
                {
                    var merged = stored.Matches.ToDictionary(m => m.SourceMatchId);
                    foreach (var match in currentDay.Matches)
                    {
                        if (merged.TryGetValue(match.SourceMatchId, out var prior))
                        {
                            if (LiveBoardUpdates.IsEarlierMatchState(match, prior)) continue;
                            LiveBoardUpdates.PreserveMatchDetails(match, prior);
                        }
                        merged[match.SourceMatchId] = match;
                    }
                    stored = new DaySnapshot(stored.FetchedAt, merged.Values.ToList());
                }
                _days[date] = stored;
            }
        }

        var previous = AllMatches(now).ToDictionary(m => m.SourceMatchId);
        var incomplete = new HashSet<int>();

        // Calendar requests own their scopes and run independently. A stalled
        // yesterday/tomorrow request never delays the live board or today's refresh.
        foreach (var (offset, date) in desired)
        {
            if (!_calendarTasks.TryGetValue(date, out var task) || !task.Fetch.IsCompleted) continue;
            _calendarTasks.Remove(date);
            if (task.StartedDay != today) continue;
            var fresh = await task.Fetch;
            var carriedCalendar = offset <= 0 && _days.TryGetValue(date, out var savedCalendar)
                && ToDate(savedCalendar.FetchedAt) < today && savedCalendar.Matches.Count > 0;
            // A transient empty response during rollover must not erase the calendar
            // that moved from yesterday's Today/Tomorrow tabs to today's Yesterday/Today.
            if (fresh == null || fresh.Matches.Any(m => ToDate(m.StartUtc) != date)
                || (fresh.Matches.Count == 0 && (offset > 0 || carriedCalendar)))
            {
                if (offset > 0 && fresh is { Matches.Count: 0 })
                    logger.LogWarning("Tomorrow calendar {Date} was empty; retaining the saved schedule and retrying in one minute.", date);
                _failedDays.Add(date);
                var retryInterval = TodayStatusInterval;
                if (offset > 0)
                    retryInterval = MissingTomorrowRetryInterval;
                _nextRefresh[date] = now + retryInterval;
                continue;
            }

            var matches = fresh.Matches.Select(match =>
            {
                if (!previous.TryGetValue(match.SourceMatchId, out var prior) || prior.StartUtc != match.StartUtc)
                {
                    match.LastStatusFetchedAt = fresh.FetchedAt;
                    LiveBoardUpdates.ObserveLiveProgress(match, null, fresh.FetchedAt);
                    return match;
                }
                if (prior.LastStatusFetchedAt > fresh.FetchedAt || LiveBoardUpdates.IsEarlierMatchState(match, prior) ||
                    match.Status == MatchStatus.Unknown && prior.Status != MatchStatus.Unknown)
                    return prior.Copy();
                match.LastStatusFetchedAt = fresh.FetchedAt;
                LiveBoardUpdates.ObserveLiveProgress(match, prior, fresh.FetchedAt);
                LiveBoardUpdates.PreserveMatchDetails(match, prior);
                LiveBoardUpdates.UpdateHighlights(match, prior, fresh.FetchedAt);
                return match;
            }).ToList();
            // Keep carried fixtures missing from the first refresh and independently confirmed results.
            var known = matches.Select(m => m.SourceMatchId).ToHashSet();
            matches.AddRange(previous.Values.Where(m => ToDate(m.StartUtc) == date
                && (carriedCalendar || m.Status.IsInProgress() || (offset == 0 && m.Status == MatchStatus.Finished))
                && known.Add(m.SourceMatchId)));
            _days[date] = new DaySnapshot(fresh.FetchedAt, matches, fresh.CompletedAt);
            _failedDays.Remove(date);
            _nextRefresh.Remove(date);
            _dirtyDates.Add(date);
            RecordSuccessfulFetch(fresh.CompletedAt ?? fresh.FetchedAt);
        }

        foreach (var (offset, date) in desired.OrderBy(d => d.Offset == 0 ? 0 : 1))
        {
            if (_calendarTasks.ContainsKey(date) || !_loadedDates.Contains(date)) continue;
            if (!_nextRefresh.TryGetValue(date, out var next))
            {
                var saved = _days.GetValueOrDefault(date);
                var due = NextCalendarRefresh(offset, saved?.FetchedAt, now, saved?.Matches.Count ?? 0);
                if (due == null) continue;
                next = due.Value;
                _nextRefresh[date] = next;
            }
            if (next > now) continue;
            _nextRefresh.Remove(date);
            _calendarTasks[date] = (today, FetchCalendarAsync(offset, date, today, ct));
        }
        if (ToDate(_clock.GetUtcNow()) != today) return;

        var scraper = scope.ServiceProvider.GetRequiredService<IVarzesh3LiveBoardService>();
        var statisticsInterval = TimeSpan.FromSeconds(settings.LiveRefreshSeconds);
        var scoreFreshness = TodayStatusInterval + TodayStatusInterval;
        if (_liveScoresTask is { IsCompleted: true } scoreTask)
        {
            _liveScoresTask = null;
            var scores = await scoreTask;
            _scoreFeedNeedsFallback = true;
            var snapshot = _days.GetValueOrDefault(today) ?? new DaySnapshot(DateTimeOffset.MinValue, []);
            if (scores != null && ToDate(scores.FetchedAt) == today
                && (scores.Matches.Count != 0 || snapshot.Matches.Count == 0))
            {
                RecordSuccessfulFetch(scores.CompletedAt ?? scores.FetchedAt);
                var byId = scores.Matches.Where(m => ToDate(m.StartUtc) == today).ToDictionary(m => m.SourceMatchId);
                var changed = false;
                var merged = snapshot.Matches.Select(prior =>
                {
                    if (!byId.TryGetValue(prior.SourceMatchId, out var observation)) return prior;
                    var update = LiveBoardUpdates.ApplyScoreboardStatus(prior, observation, scores.FetchedAt);
                    if (update == null) return prior;
                    _apiSuccess[prior.SourceMatchId] = scores.FetchedAt;
                    changed = true;
                    return update;
                }).ToList();
                var knownIds = merged.Select(m => m.SourceMatchId).ToHashSet();
                foreach (var fresh in DiscoverLiveMatches(byId.Values, knownIds, today, scores.FetchedAt))
                {
                    merged.Add(fresh);
                    _apiSuccess[fresh.SourceMatchId] = scores.FetchedAt;
                    changed = true;
                }
                // A successful HTTP response can still omit live games or keep showing a kickoff time.
                _scoreFeedNeedsFallback = merged.Any(match => NeedsKickoffConfirmation(match, now)
                        || match.Status.IsInProgress()
                            && (!byId.TryGetValue(match.SourceMatchId, out var observed)
                                || observed.Status is MatchStatus.Upcoming or MatchStatus.Unknown))
                    || byId.Values.Any(match => !knownIds.Contains(match.SourceMatchId) && NeedsKickoffConfirmation(match, now));
                if (changed)
                {
                    _days[today] = new DaySnapshot(snapshot.FetchedAt, merged, scores.CompletedAt);
                    _dirtyDates.Add(today);
                }
            }
        }
        if (_liveScoresTask == null && NextTodayStatusRefresh(now) is { } statusDue && now >= statusDue)
        {
            _liveScoresAttempted = now;
            _liveScoresTask = FetchLiveScoresAsync(scraper, ct);
        }

        // A bounded, independent read of the normal visible calendar reconciles stale
        // live status and overdue kickoffs without replacing the daily schedule.
        foreach (var (date, task) in _verificationTasks.Where(x => x.Value.IsCompleted).ToList())
        {
            _verificationTasks.Remove(date);
            var result = await task;
            if (result == null || ToDate(result.FetchedAt) != today || !dates.Contains(date)) continue;
            RecordSuccessfulFetch(result.CompletedAt ?? result.FetchedAt);
            if (!_days.TryGetValue(date, out var saved))
            {
                if (!result.Matches.Any(m => m.Status.IsInProgress() && ToDate(m.StartUtc) == date)) continue;
                saved = new DaySnapshot(DateTimeOffset.MinValue, []);
            }
            var incoming = result.Matches.Where(m => ToDate(m.StartUtc) == date).ToDictionary(m => m.SourceMatchId);
            var count = 0;
            var merged = saved.Matches.Select(prior =>
            {
                if (date != today && !(NeedsStatusVerification(prior, now) || ShouldPollMatch(prior, now))) return prior;
                if (!incoming.TryGetValue(prior.SourceMatchId, out var observation)) return prior;
                var update = LiveBoardUpdates.ApplyScoreboardStatus(prior, observation, result.FetchedAt);
                if (update == null) return prior;
                count++;
                return update;
            }).ToList();
            var knownIds = merged.Select(m => m.SourceMatchId).ToHashSet();
            foreach (var fresh in DiscoverLiveMatches(result.Matches, knownIds, date, result.FetchedAt))
            {
                merged.Add(fresh);
                count++;
            }
            if (count > 0)
            {
                _days[date] = new DaySnapshot(saved.FetchedAt, merged, result.CompletedAt);
                _dirtyDates.Add(date);
                logger.LogInformation("Visible calendar verified {Count} match statuses for {Date}.", count, date);
            }
        }
        foreach (var date in _verificationDue.Keys.Where(d => d < today.AddDays(-1)).ToList()) _verificationDue.Remove(date);
        // Only one browser calendar verification at a time; it never blocks the live API lane.
        if (_verificationTasks.Count == 0)
        {
            var fallbackDays = _scoreFeedNeedsFallback ? new[] { today } : Array.Empty<DateOnly>();
            var date = AllMatches(now).Where(m => NeedsStatusVerification(m, now))
                .Select(m => ToDate(m.StartUtc)).Concat(fallbackDays).Distinct()
                .Where(d => d >= today.AddDays(-1) && d <= today && _verificationDue.GetValueOrDefault(d) <= now)
                .OrderBy(d => _verificationDue.GetValueOrDefault(d)).ThenByDescending(d => d)
                .Select(d => (DateOnly?)d).FirstOrDefault();
            if (date is { } day)
            {
                _verificationDue[day] = now.AddMinutes(day == today && _scoreFeedNeedsFallback ? 1 : 2);
                _verificationTasks[day] = VerifyVisibleStatusesAsync(scraper, day.DayNumber - today.DayNumber, today, ct);
            }
        }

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
                && update.SourceMatchId == prior.SourceMatchId)
            {
                var canAdvance = !(prior.LastStatusFetchedAt > result.FetchedAt) && !LiveBoardUpdates.IsEarlierMatchState(update, prior)
                    && !(update.Status == MatchStatus.Unknown && prior.Status != MatchStatus.Unknown);
                var scoreFresh = _apiSuccess.TryGetValue(id, out var scoreAt) && now - scoreAt < scoreFreshness;
                var terminalAdvance = update.Status != prior.Status && update.Status is MatchStatus.Halftime or MatchStatus.Finished;
                // Detail endpoints can lag the aggregate minute (or omit it entirely).
                // Never discard score-consistent events just because the state cannot advance.
                var merged = canAdvance && (!scoreFresh || terminalAdvance) ? update : prior.Copy();
                if (ReferenceEquals(merged, update))
                {
                    if (prior.Status != MatchStatus.Finished) merged.LastStatusFetchedAt = result.FetchedAt;
                    LiveBoardUpdates.ObserveLiveProgress(merged, prior, result.FetchedAt);
                    LiveBoardUpdates.PreserveMatchDetails(merged, prior);
                    if (merged.Status.IsInProgress() || prior.Status.IsInProgress()) RecordSuccessfulFetch(result.CompletedAt ?? result.FetchedAt);
                }
                LiveBoardUpdates.EnrichLiveDetails(merged, update);
                LiveBoardUpdates.UpdateHighlights(merged, prior, result.FetchedAt);
                if (update.HasDetailedEvents && update.HomeScore == merged.HomeScore && update.AwayScore == merged.AwayScore)
                    _eventApiSuccess[id] = result.FetchedAt;
                detailed[id] = merged;
            }
            else if (prior.Status.IsInProgress() && (!_apiSuccess.TryGetValue(id, out var recent) || now - recent >= scoreFreshness))
            {
                var copy = prior.Copy();
                copy.DetailRefreshFailed = true;
                detailed[id] = copy;
            }
        }
        // Browser observations never delay or overwrite a fresh API score.
        foreach (var (id, task) in _statisticsTasks.Where(x => x.Value.IsCompleted).ToList())
        {
            _statisticsTasks.Remove(id);
            var result = await task;
            if (!current.TryGetValue(id, out var original) || result.Match is not { } pageMatch) continue;
            var prior = detailed.GetValueOrDefault(id, original);
            if (pageMatch.StartUtc != prior.StartUtc) continue;
            var apiFresh = _apiSuccess.TryGetValue(id, out var apiAt) && now - apiAt < scoreFreshness;
            var merged = prior.Copy();
            if ((!apiFresh || pageMatch.Status is MatchStatus.Finished or MatchStatus.Cancelled or MatchStatus.Postponed
                    || LiveBoardUpdates.IsLiveStatusStale(prior, now))
                && !(prior.LastStatusFetchedAt > result.FetchedAt) && !LiveBoardUpdates.IsEarlierMatchState(pageMatch, prior) && pageMatch.Status != MatchStatus.Unknown)
            {
                merged = pageMatch;
                if (prior.Status != MatchStatus.Finished) merged.LastStatusFetchedAt = result.FetchedAt;
                LiveBoardUpdates.ObserveLiveProgress(merged, prior, result.FetchedAt);
                LiveBoardUpdates.PreserveMatchDetails(merged, prior);
                if (prior.Status.IsInProgress() || merged.Status.IsInProgress()) RecordSuccessfulFetch(result.CompletedAt ?? result.FetchedAt);
            }
            // The page may be a few minutes behind but still supply events and statistics.
            LiveBoardUpdates.EnrichLiveDetails(merged, pageMatch);
            LiveBoardUpdates.UpdateHighlights(merged, prior, result.FetchedAt);
            merged.Statistics ??= prior.Statistics;
            detailed[id] = merged;
        }
        foreach (var date in _days.Keys.ToList())
        {
            var snapshot = _days[date];
            if (!snapshot.Matches.Any(m => detailed.ContainsKey(m.SourceMatchId))) continue;
            _days[date] = new DaySnapshot(snapshot.FetchedAt,
                snapshot.Matches.Select(m => detailed.GetValueOrDefault(m.SourceMatchId, m)).ToList());
            _dirtyDates.Add(date);
        }

        // Probe scheduled matches at kickoff until their live state is confirmed.
        // Never poll future fixtures or finished matches as part of the live loop.
        var detailInterval = TimeSpan.FromSeconds(Math.Max(30, settings.LiveRefreshSeconds));
        var candidates = AllMatches(now).Where(m => ShouldPollMatch(m, now))
            .OrderBy(m => _detailAttempted.GetValueOrDefault(m.SourceMatchId)).ThenBy(m => m.HasDetailedEvents).ToList();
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

        foreach (var id in _statisticsAttempted.Keys.Where(id => !activeDetailIds.Contains(id) && !_statisticsTasks.ContainsKey(id)).ToList())
            _statisticsAttempted.Remove(id);
        foreach (var id in _apiSuccess.Keys.Where(id => !activeDetailIds.Contains(id)).ToList())
            _apiSuccess.Remove(id);
        foreach (var match in candidates.OrderBy(m => _statisticsAttempted.GetValueOrDefault(m.SourceMatchId)).ThenBy(m => m.Statistics != null && m.HasDetailedEvents))
        {
            if (_statisticsTasks.Count >= 4) break;
            if (_statisticsTasks.ContainsKey(match.SourceMatchId)) continue;
            if (_statisticsAttempted.TryGetValue(match.SourceMatchId, out var attempt) && now - attempt < statisticsInterval) continue;
            _statisticsAttempted[match.SourceMatchId] = now;
            _statisticsTasks[match.SourceMatchId] = FetchStatisticsAsync(scraper, match, ct);
        }
        foreach (var id in _eventApiSuccess.Keys.Where(id => !activeDetailIds.Contains(id)).ToList())
            _eventApiSuccess.Remove(id);

        // Historical details are independent of live score and live detail tasks.
        // Consume one completed archive result, then start at most one new archive job.
        var archiveAllowed = CanStartArchive(AllMatches(now), now);
        if (!archiveAllowed && _archiveTask is { IsCompleted: false }) _archiveCancellation?.Cancel();
        if (_archiveTask is { IsCompleted: true } archiveTask)
        {
            _archiveTask = null;
            _archiveCancellation?.Dispose();
            _archiveCancellation = null;
            var archived = await archiveTask;
            if (_days.TryGetValue(archived.Date, out var saved))
            {
                var old = saved.Matches.FirstOrDefault(m => m.SourceMatchId == archived.MatchId);
                if (old?.Status == MatchStatus.Finished)
                {
                    var merged = MergeArchivedDetails(old, archived.Api, archived.Page, archived.FetchedAt);
                    if (merged.ArchivedEventsAt != old.ArchivedEventsAt || merged.ArchivedStatisticsAt != old.ArchivedStatisticsAt)
                    {
                        _days[archived.Date] = new DaySnapshot(saved.FetchedAt,
                            saved.Matches.Select(m => m.SourceMatchId == archived.MatchId ? merged : m).ToList());
                        _dirtyDates.Add(archived.Date);
                    }
                    if (NeedsArchiveDetails(merged, now))
                        _archiveRetryAt[archived.MatchId] = now.AddMinutes(10);
                    else
                        _archiveRetryAt.Remove(archived.MatchId);
                }
            }
        }
        if (_archiveTask == null && archiveAllowed && now >= _archiveNextAllowed)
        {
            var next = AllMatches(now).Where(m => NeedsArchiveDetails(m, now)
                    && !_detailTasks.ContainsKey(m.SourceMatchId) && !_statisticsTasks.ContainsKey(m.SourceMatchId)
                    && _archiveRetryAt.GetValueOrDefault(m.SourceMatchId) <= now)
                .OrderByDescending(m => m.StartUtc).FirstOrDefault();
            if (next != null)
            {
                _archiveNextAllowed = now.AddSeconds(60);
                _archiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _archiveTask = FetchArchiveAsync(next.Copy(), _archiveCancellation.Token);
            }
        }
        foreach (var id in _archiveRetryAt.Keys.Where(id => !AllMatches(now).Any(m => m.SourceMatchId == id)).ToList())
            _archiveRetryAt.Remove(id);

        foreach (var (date, pending) in _snapshotWrites.Where(entry => entry.Value.IsCompleted).ToList())
        {
            _snapshotWrites.Remove(date);
            if (!await pending && dates.Contains(date)) _dirtyDates.Add(date);
        }
        _dirtyDates.RemoveWhere(date => !dates.Contains(date));
        foreach (var date in _dirtyDates.Where(date => _loadedDates.Contains(date) && !_snapshotWrites.ContainsKey(date)).ToList())
        {
            _snapshotWrites[date] = SaveSnapshotAsync(date, JsonSerializer.Serialize(_days[date]), ct);
            _dirtyDates.Remove(date);
        }

        if (ToDate(_clock.GetUtcNow()) != today) return;
        var matchesToShow = AllMatches(now).Select(m =>
        {
            if (m.Status.IsInProgress() && m.LastLiveProgressUtc == null)
            {
                m.LastLiveProgressUtc = _days[ToDate(m.StartUtc)].FetchedAt;
            }
            if (m.RecentEventsUntil > now || m.RecentEvents.Count == 0) return m;
            var copy = m.Copy();
            copy.RecentEvents = [];
            copy.RecentEventsUntil = null;
            return copy;
        }).ToList();
        foreach (var (offset, date) in desired)
        {
            if (!_days.TryGetValue(date, out var data) || _failedDays.Contains(date)
                || ToDate(data.FetchedAt) != today
                || matchesToShow.Any(m => ToDate(m.StartUtc) == date && m.DetailRefreshFailed))
                incomplete.Add(offset);
        }
        var lastFetch = _days.Values.Select(snapshot => (DateTimeOffset?)(snapshot.CompletedAt ?? snapshot.FetchedAt))
            .Concat(matchesToShow.Select(m => m.LastStatusFetchedAt)).Max();
        if (_lastSuccessfulDataFetch is { } liveFetch && (lastFetch == null || liveFetch > lastFetch.Value))
            lastFetch = liveFetch;
        // Keep the published board until there is dated data to display or a confirmed empty day.
        if (matchesToShow.Count == 0 && incomplete.Count == desired.Count) return;
        var content = LiveBoardMessageFormatter.FormatSourceBoard(matchesToShow, now, lastFetch,
            LiveBoardSettings.TodayStatusRefreshSeconds, incomplete, settings.AnimateLiveIndicator);
        // Telegram edits have their own bounded task, so a slow edit cannot stop fetching scores.
        if (_publishTask == null || _publishTask.IsCompleted)
            _publishTask = PublishLatestAsync(settings, content, ct);
    }

    private async Task<DaySnapshot?> LoadSnapshotAsync(DateOnly date, CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
            var state = await repo.GetStateAsync(SnapshotKey(date), ct);
            return state == null ? null : JsonSerializer.Deserialize<DaySnapshot>(state);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not load the saved football calendar for {Date}.", date);
            return null;
        }
    }

    private async Task<bool> SaveSnapshotAsync(DateOnly date, string state, CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
            await repo.SetStateAsync(SnapshotKey(date), state, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not save the football calendar for {Date}.", date);
            return false;
        }
    }

    private async Task<DaySnapshot?> FetchCalendarAsync(int offset, DateOnly date, DateOnly startedDay, CancellationToken ct)
    {
        var observedAt = _clock.GetUtcNow();
        try
        {
            using var scope = scopeFactory.CreateScope();
            var scraper = scope.ServiceProvider.GetRequiredService<IVarzesh3LiveBoardService>();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(55));
            var matches = await scraper.GetDayAsync(offset, budget.Token);
            var fetchedAt = observedAt;
            if (ToDate(_clock.GetUtcNow()) != startedDay || matches.Any(m => ToDate(m.StartUtc) != date))
                return null;
            logger.LogInformation("Varzesh3 calendar {Date} returned {Count} football matches.", date, matches.Count);
            return new DaySnapshot(fetchedAt, matches, _clock.GetUtcNow());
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

    internal static bool CanStartArchive(IEnumerable<MatchDto> matches, DateTimeOffset now) =>
        !matches.Any(m => ShouldPollMatch(m, now) || m.Status == MatchStatus.Upcoming
            && m.StartUtc > now && m.StartUtc <= now.AddMinutes(5));

    internal static IEnumerable<MatchDto> DiscoverLiveMatches(IEnumerable<MatchDto> incoming, HashSet<string> knownIds,
        DateOnly date, DateTimeOffset observed)
    {
        foreach (var match in incoming)
        {
            if (!match.Status.IsInProgress() || ToDate(match.StartUtc) != date || !knownIds.Add(match.SourceMatchId)) continue;
            var fresh = match.Copy();
            fresh.LastStatusFetchedAt = observed;
            LiveBoardUpdates.ObserveLiveProgress(fresh, null, observed);
            yield return fresh;
        }
    }

    internal static bool NeedsArchiveDetails(MatchDto match, DateTimeOffset now) =>
        match.Status == MatchStatus.Finished && ToDate(match.StartUtc) >= ToDate(now).AddDays(-1)
        && ToDate(match.StartUtc) <= ToDate(now)
        && (match.ArchivedEventsAt == null || match.ArchivedStatisticsAt == null);

    internal static MatchDto MergeArchivedDetails(MatchDto prior, MatchDto? api, MatchDto? page, DateTimeOffset fetchedAt)
    {
        var merged = prior.Copy();
        if (prior.Status != MatchStatus.Finished) return merged;
        bool Valid(MatchDto? match) => match?.Status == MatchStatus.Finished && match.SourceMatchId == prior.SourceMatchId
            && match.StartUtc == prior.StartUtc && match.HomeScore == prior.HomeScore && match.AwayScore == prior.AwayScore;
        if (prior.ArchivedEventsAt == null && Valid(api))
        {
            if (api!.HasDetailedEvents)
            {
                merged.Events = LiveBoardUpdates.MergeSupplementaryEvents(api.Events, prior.Events, prior.ArchivedStatisticsAt != null);
                merged.HasDetailedEvents = true;
            }
            merged.ArchivedEventsAt = fetchedAt;
        }
        if (prior.ArchivedStatisticsAt == null && Valid(page))
        {
            if (page!.HasDetailedEvents)
            {
                merged.Events = LiveBoardUpdates.MergeSupplementaryEvents(merged.Events, page.Events, true);
                merged.HasDetailedEvents = true;
            }
            merged.Statistics = page.Statistics ?? merged.Statistics;
            merged.ArchivedStatisticsAt = fetchedAt;
        }
        merged.HasFinalDetails |= merged.ArchivedEventsAt != null && merged.ArchivedStatisticsAt != null;
        return merged;
    }

    private async Task<ArchiveSnapshot> FetchArchiveAsync(MatchDto match, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var scraper = scope.ServiceProvider.GetRequiredService<IVarzesh3LiveBoardService>();
        async Task<MatchDto?> Read(Func<CancellationToken, Task<MatchDto?>> read, string source)
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(25));
                return await read(budget.Token).WaitAsync(budget.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Archive {Source} fetch failed for {MatchId}.", source, match.SourceMatchId);
                return null;
            }
        }
        var api = match.ArchivedEventsAt == null
            ? await Read(token => scraper.GetDetailAsync(match, token), "events") : null;
        var page = match.ArchivedStatisticsAt == null
            ? await Read(token => scraper.GetArchivedStatisticsAsync(match, token), "statistics") : null;
        return new ArchiveSnapshot(match.SourceMatchId, ToDate(match.StartUtc), api, page, _clock.GetUtcNow());
    }

    private async Task<DetailSnapshot> FetchDetailAsync(MatchDto match, int refreshSeconds, CancellationToken ct)
    {
        var observedAt = _clock.GetUtcNow();
        try
        {
            using var scope = scopeFactory.CreateScope();
            var scraper = scope.ServiceProvider.GetRequiredService<IVarzesh3LiveBoardService>();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(Math.Max(8, refreshSeconds)));
            var update = await scraper.GetDetailAsync(match, budget.Token);
            return new DetailSnapshot(update, observedAt, _clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new DetailSnapshot(null, observedAt);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not refresh Varzesh3 match {MatchId}.", match.SourceMatchId);
            return new DetailSnapshot(null, observedAt);
        }
    }

    private async Task<DaySnapshot?> VerifyVisibleStatusesAsync(IVarzesh3LiveBoardService scraper, int offset, DateOnly startedDay, CancellationToken ct)
    {
        var observedAt = _clock.GetUtcNow();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(45));
            var matches = await scraper.GetVisibleScoresAsync(offset, budget.Token).WaitAsync(budget.Token);
            var fetched = observedAt;
            return ToDate(_clock.GetUtcNow()) == startedDay ? new DaySnapshot(fetched, matches, _clock.GetUtcNow()) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Visible calendar status verification failed; keeping last verified scores.");
            return null;
        }
    }

    private async Task<DaySnapshot?> FetchLiveScoresAsync(IVarzesh3LiveBoardService scraper, CancellationToken ct)
    {
        var observedAt = _clock.GetUtcNow();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            var data = await scraper.GetLiveScoresAsync(budget.Token);
            return data == null || ToDate(observedAt) != ToDate(_clock.GetUtcNow())
                ? null : new DaySnapshot(observedAt, data, _clock.GetUtcNow());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Live score API refresh failed.");
            return null;
        }
    }

    private async Task<DetailSnapshot> FetchStatisticsAsync(IVarzesh3LiveBoardService scraper, MatchDto match, CancellationToken ct)
    {
        var observedAt = _clock.GetUtcNow();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(15));
            return new DetailSnapshot(await scraper.GetStatisticsAsync(match, budget.Token), observedAt, _clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new DetailSnapshot(null, observedAt); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read supplementary statistics for {MatchId}.", match.SourceMatchId);
            return new DetailSnapshot(null, observedAt);
        }
    }

    private void RecordSuccessfulFetch(DateTimeOffset fetchedAt)
    {
        if (_lastSuccessfulDataFetch == null || fetchedAt > _lastSuccessfulDataFetch.Value)
            _lastSuccessfulDataFetch = fetchedAt;
    }

    internal static DateTimeOffset? NextCalendarRefresh(int offset, DateTimeOffset? fetchedAt, DateTimeOffset now, int? matchCount = null)
    {
        if (fetchedAt == null || ToDate(fetchedAt.Value) != ToDate(now))
            return now;
        if (offset > 0 && matchCount == 0)
            return fetchedAt.Value + MissingTomorrowRetryInterval;

        return offset <= 0 ? null : fetchedAt.Value + CalendarRefreshInterval;
    }

    private DateTimeOffset? NextTodayStatusRefresh(DateTimeOffset now)
    {
        // Live discovery must work before the full calendar has loaded, including
        // startup and midnight when yesterday's cached schedule is all we have.
        return _liveScoresAttempted == default ? now : _liveScoresAttempted + TodayStatusInterval;
    }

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

    private static bool NeedsKickoffConfirmation(MatchDto match, DateTimeOffset now) =>
        match.Status == MatchStatus.Upcoming && match.StartUtc <= now.AddMinutes(-1) && ShouldPollMatch(match, now);

    internal static bool NeedsStatusVerification(MatchDto match, DateTimeOffset now)
    {
        if (match.StartUtc > now || ToDate(match.StartUtc) < ToDate(now).AddDays(-1)) return false;
        if (match.Status == MatchStatus.Upcoming || match.Status == MatchStatus.Unknown)
            return now - match.StartUtc >= TimeSpan.FromMinutes(15);
        return match.Status.IsInProgress() &&
            (match.LastStatusFetchedAt == null || now - match.LastStatusFetchedAt.Value >= TimeSpan.FromMinutes(2)
                || LiveBoardUpdates.IsLiveStatusStale(match, now));
    }

    private bool HasLiveWork(DateTimeOffset now) => AllMatches(now).Any(m => ShouldPollMatch(m, now));

    private async Task PublishLatestAsync(LiveBoardSettings settings, string content, CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
            await PublishBoardAsync(scope.ServiceProvider, repo, settings, content, budget.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Live board publication failed; will retry the latest snapshot.");
        }
    }

    private async Task PublishBoardAsync(IServiceProvider services, ILiveBoardRepository repo,
        LiveBoardSettings settings, string content, CancellationToken ct)
    {
        if (_clock.GetUtcNow() < _editAllowedAfter) return;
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
        if (previous == fingerprint || _clock.GetUtcNow() < _editAllowedAfter) return;
        try
        {
            await RetryEditAsync(() => bot.EditMessageText(settings.ChannelId, messageId, text: null,
                richMessage: new InputRichMessage { Html = content, IsRtl = true }, cancellationToken: ct), ct);
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 429)
        {
            _editAllowedAfter = _clock.GetUtcNow().AddSeconds(Math.Max(1, ex.Parameters?.RetryAfter ?? 30));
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

    // FetchedAt orders concurrent observations; CompletedAt is the actual successful
    // receipt time shown on the board. Old persisted snapshots remain readable.
    private sealed record DaySnapshot(DateTimeOffset FetchedAt, List<MatchDto> Matches, DateTimeOffset? CompletedAt = null);
    private sealed record ArchiveSnapshot(string MatchId, DateOnly Date, MatchDto? Api, MatchDto? Page, DateTimeOffset FetchedAt);
    private sealed record DetailSnapshot(MatchDto? Match, DateTimeOffset FetchedAt, DateTimeOffset? CompletedAt = null);
}
