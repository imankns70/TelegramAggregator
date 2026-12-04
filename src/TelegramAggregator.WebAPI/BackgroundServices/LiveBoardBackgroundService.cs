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
    private readonly Dictionary<string, Task<DetailSnapshot>> _statisticsTasks = new();
    private readonly Dictionary<string, DateTimeOffset> _statisticsAttempted = new();
    private readonly Dictionary<string, DateTimeOffset> _apiSuccess = new();
    private readonly Dictionary<string, DateTimeOffset> _eventApiSuccess = new();
    private Task? _tabCleanupTask;
    private Task? _publishTask;
    private Task<ArchiveSnapshot>? _archiveTask;
    private CancellationTokenSource? _archiveCancellation;
    private DateTimeOffset _archiveNextAllowed;
    private readonly Dictionary<string, DateTimeOffset> _archiveRetryAt = new();
    private readonly HashSet<DateOnly> _archiveDirtyDates = new();
    private Task<DaySnapshot?>? _liveScoresTask;
    private readonly Dictionary<DateOnly, Task<DaySnapshot?>> _verificationTasks = new();
    private readonly Dictionary<DateOnly, DateTimeOffset> _verificationDue = new();
    private DateTimeOffset _liveScoresAttempted;
    private bool _lastScoreFeedSucceeded;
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
            if (AllMatches(now).Any(m => NeedsStatusVerification(m, now)) && delay > TimeSpan.FromSeconds(60)) delay = TimeSpan.FromSeconds(60);
            if (AllMatches(now).Any(m => NeedsArchiveDetails(m, now)) && delay > TimeSpan.FromSeconds(30)) delay = TimeSpan.FromSeconds(30);
            var nextKickoff = AllMatches(now).Where(m => m.Status == MatchStatus.Upcoming && m.StartUtc > now)
                .Select(m => (TimeSpan?)(m.StartUtc - now)).Min();
            if (nextKickoff is { } next && next < delay) delay = next;
            var nextRefresh = _nextRefresh.Values.Where(t => t > now)
                .Select(t => (TimeSpan?)(t - now)).Min();
            if (nextRefresh is { } refreshDelay && refreshDelay < delay) delay = refreshDelay;
            if ((_calendarTasks.Count > 0 || _detailTasks.Count > 0 || _statisticsTasks.Count > 0 || _liveScoresTask != null || _verificationTasks.Count > 0 || _archiveTask != null) && delay > TimeSpan.FromSeconds(1))
                delay = TimeSpan.FromSeconds(1); // integrate completed results without waiting for slow requests

            if (_liveScoresTask == null)
            {
                var scoreDelay = _liveScoresAttempted + (HasLiveWork(now) ? liveInterval : TimeSpan.FromMinutes(2)) - now;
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
        var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
        var today = ToDate(now);
        if (_lastCycleDay != today)
        {
            _lastCycleDay = today;
            _lastSuccessfulDataFetch = null;
            _liveScoresAttempted = default;
            _lastScoreFeedSucceeded = false;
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
            {
                foreach (var m in snapshot.Matches.Where(m => m.Status.IsInProgress() && m.LastLiveProgressUtc == null))
                    m.LastLiveProgressUtc = snapshot.FetchedAt;
                _days[date] = snapshot;
            }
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
                {
                    match.LastStatusFetchedAt = fresh.FetchedAt;
                    LiveBoardUpdates.ObserveLiveProgress(match, null, fresh.FetchedAt);
                    return match;
                }
                if (LiveBoardUpdates.IsEarlierMatchState(match, prior) ||
                    match.Status == MatchStatus.Unknown && prior.Status != MatchStatus.Unknown)
                    return prior.Copy();
                match.LastStatusFetchedAt = fresh.FetchedAt;
                LiveBoardUpdates.ObserveLiveProgress(match, prior, fresh.FetchedAt);
                LiveBoardUpdates.PreserveMatchDetails(match, prior);
                LiveBoardUpdates.UpdateHighlights(match, prior, fresh.FetchedAt);
                return match;
            }).ToList();
            // Preserve a separately confirmed live fixture if the daily snapshot omitted it.
            var known = matches.Select(m => m.SourceMatchId).ToHashSet();
            matches.AddRange(previous.Values.Where(m => m.Status.IsInProgress() && ToDate(m.StartUtc) == date && known.Add(m.SourceMatchId)));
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

        var scraper = scope.ServiceProvider.GetRequiredService<IVarzesh3LiveBoardService>();
        var interval = TimeSpan.FromSeconds(Math.Max(1, settings.LiveRefreshSeconds));
        if (_liveScoresTask is { IsCompleted: true } scoreTask)
        {
            _liveScoresTask = null;
            var scores = await scoreTask;
            _lastScoreFeedSucceeded = scores != null && ToDate(scores.FetchedAt) == today;
            if (scores != null && ToDate(scores.FetchedAt) == today)
            {
                var byId = scores.Matches.ToDictionary(m => m.SourceMatchId);
                if (!_days.ContainsKey(today) && scores.Matches.Any(m => m.Status.IsInProgress() && ToDate(m.StartUtc) == today))
                    _days[today] = new DaySnapshot(DateTimeOffset.MinValue, []);
                foreach (var date in _days.Keys.ToList())
                {
                    var snapshot = _days[date];
                    var updated = false;
                    var merged = snapshot.Matches.Select(prior =>
                    {
                        if (!(ShouldPollMatch(prior, now) || NeedsStatusVerification(prior, now)) || !byId.TryGetValue(prior.SourceMatchId, out var fresh)
                            || ToDate(fresh.StartUtc) != date || fresh.Status == MatchStatus.Unknown
                            || LiveBoardUpdates.IsEarlierMatchState(fresh, prior)) return prior;
                        // Source match ID and calendar date are authoritative; kickoff can be corrected.
                        fresh.StartUtc = prior.StartUtc;
                        fresh.LastStatusFetchedAt = scores.FetchedAt;
                        LiveBoardUpdates.ObserveLiveProgress(fresh, prior, scores.FetchedAt);
                        LiveBoardUpdates.PreserveMatchDetails(fresh, prior);
                        LiveBoardUpdates.UpdateHighlights(fresh, prior, scores.FetchedAt);
                        RecordSuccessfulFetch(scores.FetchedAt);
                        _apiSuccess[prior.SourceMatchId] = scores.FetchedAt;
                        updated = true;
                        return fresh;
                    }).ToList();
                    if (date == today)
                    {
                        var knownIds = merged.Select(m => m.SourceMatchId).ToHashSet();
                        foreach (var fresh in DiscoverLiveMatches(scores.Matches, knownIds, today, scores.FetchedAt))
                        {
                            merged.Add(fresh);
                            _apiSuccess[fresh.SourceMatchId] = scores.FetchedAt;
                            RecordSuccessfulFetch(scores.FetchedAt);
                            updated = true;
                        }
                    }
                    if (updated)
                    {
                        _days[date] = new DaySnapshot(snapshot.FetchedAt, merged);
                        changed.Add(date);
                    }
                }
            }
        }
        if (_liveScoresTask == null && now - _liveScoresAttempted >= (HasLiveWork(now) ? interval : TimeSpan.FromMinutes(2)))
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
            if (result == null) continue;
            if (!_days.TryGetValue(date, out var saved))
            {
                if (!result.Matches.Any(m => m.Status.IsInProgress() && ToDate(m.StartUtc) == date)) continue;
                saved = new DaySnapshot(DateTimeOffset.MinValue, []);
            }
            var incoming = result.Matches.ToDictionary(m => m.SourceMatchId);
            var count = 0;
            var merged = saved.Matches.Select(prior =>
            {
                if (!(NeedsStatusVerification(prior, now) || ShouldPollMatch(prior, now)) || !incoming.TryGetValue(prior.SourceMatchId, out var fresh)
                    || ToDate(fresh.StartUtc) != date || fresh.Status == MatchStatus.Unknown
                    || LiveBoardUpdates.IsEarlierMatchState(fresh, prior)) return prior;
                fresh.StartUtc = prior.StartUtc;
                fresh.LastStatusFetchedAt = result.FetchedAt;
                fresh.DetailRefreshFailed = false;
                LiveBoardUpdates.ObserveLiveProgress(fresh, prior, result.FetchedAt);
                LiveBoardUpdates.PreserveMatchDetails(fresh, prior);
                LiveBoardUpdates.UpdateHighlights(fresh, prior, result.FetchedAt);
                RecordSuccessfulFetch(result.FetchedAt);
                count++;
                return fresh;
            }).ToList();
            var knownIds = merged.Select(m => m.SourceMatchId).ToHashSet();
            foreach (var fresh in DiscoverLiveMatches(result.Matches, knownIds, date, result.FetchedAt))
            {
                merged.Add(fresh);
                RecordSuccessfulFetch(result.FetchedAt);
                count++;
            }
            if (count > 0)
            {
                _days[date] = new DaySnapshot(saved.FetchedAt, merged);
                changed.Add(date);
                logger.LogInformation("Visible calendar verified {Count} match statuses for {Date}.", count, date);
            }
        }
        foreach (var date in _verificationDue.Keys.Where(d => d < today.AddDays(-1)).ToList()) _verificationDue.Remove(date);
        // Only one browser calendar verification at a time; it never blocks the live API lane.
        if (_verificationTasks.Count == 0)
        {
            var date = AllMatches(now).Where(m => NeedsStatusVerification(m, now))
                .Select(m => ToDate(m.StartUtc)).Concat(!_lastScoreFeedSucceeded ? new[] { today } : Array.Empty<DateOnly>()).Distinct()
                .Where(d => d >= today.AddDays(-1) && d <= today && _verificationDue.GetValueOrDefault(d) <= now)
                .OrderBy(d => _verificationDue.GetValueOrDefault(d)).ThenByDescending(d => d)
                .Select(d => (DateOnly?)d).FirstOrDefault();
            if (date is { } day)
            {
                _verificationDue[day] = now.AddMinutes(2);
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
                && !LiveBoardUpdates.IsEarlierMatchState(update, prior)
                && !(update.Status == MatchStatus.Unknown && prior.Status != MatchStatus.Unknown))
            {
                if (_apiSuccess.TryGetValue(id, out var scoreAt) && now - scoreAt < interval + interval
                    && !(update.Status != prior.Status && update.Status is MatchStatus.Halftime or MatchStatus.Finished))
                {
                    // The aggregate score feed owns the fast scoreboard; details only enrich it.
                    var enriched = prior.Copy();
                    if (update.HasDetailedEvents && update.HomeScore == prior.HomeScore && update.AwayScore == prior.AwayScore)
                    {
                        enriched.Events = prior.Events.Where(e => e.Type == "status")
                            .Concat(update.Events.Where(e => e.Type != "status")).ToList();
                        enriched.HasDetailedEvents = true;
                        enriched.HasFinalDetails = prior.Status == MatchStatus.Finished && update.HasFinalDetails;
                    }
                    update = enriched;
                }
                if (update.HasDetailedEvents && result.Match.HasDetailedEvents &&
                    result.Match.HomeScore == update.HomeScore && result.Match.AwayScore == update.AwayScore)
                    _eventApiSuccess[id] = result.FetchedAt;
                if (prior.Status != MatchStatus.Finished) update.LastStatusFetchedAt = result.FetchedAt;
                LiveBoardUpdates.ObserveLiveProgress(update, prior, result.FetchedAt);
                LiveBoardUpdates.PreserveMatchDetails(update, prior);
                LiveBoardUpdates.UpdateHighlights(update, prior, result.FetchedAt);
                detailed[id] = update;
                if (update.Status.IsInProgress() || prior.Status.IsInProgress())
                    RecordSuccessfulFetch(result.FetchedAt);
            }
            else if (prior.Status.IsInProgress() && (!_apiSuccess.TryGetValue(id, out var recent) || now - recent >= interval + interval))
            {
                var copy = prior.Copy();
                copy.DetailRefreshFailed = true;
                detailed[id] = copy;
            }
        }
        var detailIntervalForEvents = TimeSpan.FromSeconds(Math.Max(30, settings.LiveRefreshSeconds) * 2);
        // Browser observations never delay or overwrite a fresh API score.
        foreach (var (id, task) in _statisticsTasks.Where(x => x.Value.IsCompleted).ToList())
        {
            _statisticsTasks.Remove(id);
            var result = await task;
            if (!current.TryGetValue(id, out var original) || result.Match is not { } pageMatch) continue;
            var prior = detailed.GetValueOrDefault(id, original);
            if (pageMatch.StartUtc != prior.StartUtc) continue;
            var apiFresh = _apiSuccess.TryGetValue(id, out var apiAt) && now - apiAt < interval + interval;
            var merged = prior.Copy();
            if ((!apiFresh || pageMatch.Status is MatchStatus.Finished or MatchStatus.Cancelled or MatchStatus.Postponed
                    || LiveBoardUpdates.IsLiveStatusStale(prior, now))
                && !LiveBoardUpdates.IsEarlierMatchState(pageMatch, prior) && pageMatch.Status != MatchStatus.Unknown)
            {
                merged = pageMatch;
                if (prior.Status != MatchStatus.Finished) merged.LastStatusFetchedAt = result.FetchedAt;
                LiveBoardUpdates.ObserveLiveProgress(merged, prior, result.FetchedAt);
                LiveBoardUpdates.PreserveMatchDetails(merged, prior);
                LiveBoardUpdates.UpdateHighlights(merged, prior, result.FetchedAt);
                if (prior.Status.IsInProgress() || merged.Status.IsInProgress()) RecordSuccessfulFetch(result.FetchedAt);
            }
            else if (pageMatch.HasDetailedEvents && pageMatch.HomeScore == prior.HomeScore && pageMatch.AwayScore == prior.AwayScore)
            {
                // Even when API state is fresher, DOM can supply missing names/assists.
                // Keep API events and only enrich matching events from an older page.
                var allowNew = (!_eventApiSuccess.TryGetValue(id, out var eventAt) || now - eventAt >= detailIntervalForEvents)
                    && !LiveBoardUpdates.IsEarlierMatchState(pageMatch, prior);
                merged.Events = LiveBoardUpdates.MergeSupplementaryEvents(prior.Events, pageMatch.Events, allowNew);
                merged.HasDetailedEvents = true;
                LiveBoardUpdates.UpdateHighlights(merged, prior, result.FetchedAt);
            }
            merged.Statistics = pageMatch.Statistics ?? prior.Statistics;
            detailed[id] = merged;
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
        var detailInterval = TimeSpan.FromSeconds(Math.Max(30, settings.LiveRefreshSeconds));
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

        foreach (var id in _statisticsAttempted.Keys.Where(id => !activeDetailIds.Contains(id) && !_statisticsTasks.ContainsKey(id)).ToList())
            _statisticsAttempted.Remove(id);
        foreach (var id in _apiSuccess.Keys.Where(id => !activeDetailIds.Contains(id)).ToList())
            _apiSuccess.Remove(id);
        foreach (var match in candidates.OrderBy(m => _statisticsAttempted.GetValueOrDefault(m.SourceMatchId)))
        {
            if (_statisticsTasks.Count >= 4) break;
            if (_statisticsTasks.ContainsKey(match.SourceMatchId)) continue;
            if (_statisticsAttempted.TryGetValue(match.SourceMatchId, out var attempt) && now - attempt < interval) continue;
            _statisticsAttempted[match.SourceMatchId] = now;
            _statisticsTasks[match.SourceMatchId] = FetchStatisticsAsync(scraper, match, ct);
        }
        foreach (var id in _eventApiSuccess.Keys.Where(id => !activeDetailIds.Contains(id)).ToList())
            _eventApiSuccess.Remove(id);
        // Browser cleanup also runs independently: no Playwright await on the publishing path.
        if (_tabCleanupTask == null || _tabCleanupTask.IsCompleted)
            _tabCleanupTask = CleanupTabsAsync(scraper, candidates.Select(m => m.SourceMatchId).Concat(_statisticsTasks.Keys).ToHashSet());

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
                        _archiveDirtyDates.Add(archived.Date);
                    }
                    if (NeedsArchiveDetails(merged, now))
                        _archiveRetryAt[archived.MatchId] = now.AddMinutes(10);
                    else
                        _archiveRetryAt.Remove(archived.MatchId);
                }
            }
        }
        foreach (var date in _archiveDirtyDates.Where(date => !_days.ContainsKey(date)).ToList()) _archiveDirtyDates.Remove(date);
        changed.UnionWith(_archiveDirtyDates);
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

        foreach (var date in changed)
        {
            await repo.SetStateAsync(SnapshotKey(date), JsonSerializer.Serialize(_days[date]), ct);
            _archiveDirtyDates.Remove(date);
        }

        if (ToDate(DateTimeOffset.UtcNow) != today) return;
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
                || ShouldFetchCalendar(data.FetchedAt, now)
                || matchesToShow.Any(m => ToDate(m.StartUtc) == date && m.DetailRefreshFailed))
                incomplete.Add(offset);
        }
        var lastFetch = _days.Values.Select(snapshot => (DateTimeOffset?)snapshot.FetchedAt)
            .Concat(matchesToShow.Select(m => m.LastStatusFetchedAt)).Max();
        if (_lastSuccessfulDataFetch is { } liveFetch && (lastFetch == null || liveFetch > lastFetch.Value))
            lastFetch = liveFetch;
        // Don't replace a previously published board with blank data during startup.
        if (lastFetch == null && _days.Count == 0) return;
        var content = LiveBoardMessageFormatter.FormatSourceBoard(matchesToShow, now, lastFetch,
            settings.LiveRefreshSeconds, incomplete);
        // Telegram edits have their own bounded task, so a slow edit cannot stop fetching scores.
        if (_publishTask == null || _publishTask.IsCompleted)
            _publishTask = PublishLatestAsync(settings, content, ct);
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
        return new ArchiveSnapshot(match.SourceMatchId, ToDate(match.StartUtc), api, page, DateTimeOffset.UtcNow);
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

    private async Task CleanupTabsAsync(IVarzesh3LiveBoardService scraper, IReadOnlySet<string> ids)
    {
        try { await scraper.RetainLiveTabsAsync(ids); }
        catch (Exception ex) { logger.LogDebug(ex, "Could not retire inactive match tabs."); }
    }

    private async Task<DaySnapshot?> VerifyVisibleStatusesAsync(IVarzesh3LiveBoardService scraper, int offset, DateOnly startedDay, CancellationToken ct)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(45));
            var matches = await scraper.GetVisibleScoresAsync(offset, budget.Token).WaitAsync(budget.Token);
            var fetched = DateTimeOffset.UtcNow;
            return ToDate(fetched) == startedDay ? new DaySnapshot(fetched, matches) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Visible calendar status verification failed; keeping last verified scores.");
            return null;
        }
    }

    private async Task<DaySnapshot?> FetchLiveScoresAsync(IVarzesh3LiveBoardService scraper, CancellationToken ct)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            var data = await scraper.GetLiveScoresAsync(budget.Token);
            return data == null ? null : new DaySnapshot(DateTimeOffset.UtcNow, data);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Live score API refresh failed.");
            return null;
        }
    }

    private async Task<DetailSnapshot> FetchStatisticsAsync(IVarzesh3LiveBoardService scraper, MatchDto match, CancellationToken ct)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(15));
            return new DetailSnapshot(await scraper.GetStatisticsAsync(match, budget.Token), DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new DetailSnapshot(null, DateTimeOffset.UtcNow); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read supplementary statistics for {MatchId}.", match.SourceMatchId);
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
    private sealed record ArchiveSnapshot(string MatchId, DateOnly Date, MatchDto? Api, MatchDto? Page, DateTimeOffset FetchedAt);
    private sealed record DetailSnapshot(MatchDto? Match, DateTimeOffset FetchedAt);
}
