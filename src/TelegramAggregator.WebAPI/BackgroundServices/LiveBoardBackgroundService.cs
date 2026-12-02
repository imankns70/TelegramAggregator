using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using TelegramAggregator.WebAPI.Data;
using TelegramAggregator.WebAPI.Models;
using TelegramAggregator.WebAPI.Models.LiveBoard;
using TelegramAggregator.WebAPI.Services.LiveBoard;

namespace TelegramAggregator.WebAPI.BackgroundServices;

public class LiveBoardBackgroundService(
    ILogger<LiveBoardBackgroundService> logger,
    IServiceScopeFactory scopeFactory,
    IOptions<AppSettings> appSettings,
    LiveBoardArchiveService archive) : BackgroundService
{
    private readonly Dictionary<string, CompetitionSnapshot> _snapshots = new();
    private int? _pinnedMessageId;
    private string? _lastPublishedFingerprint;
    private DateTimeOffset _editAllowedAfter;
    private DateTimeOffset _calendarDay;
    private DateTimeOffset _nextCalendarRefresh;
    private Task<Dictionary<string, CompetitionSnapshot>> _calendarRefresh;
    private bool _calendarIncomplete;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = appSettings.Value.LiveBoardSettings;
        if (settings.ChannelId == 0)
        {
            logger.LogError("Live board requires a channel ID.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            var day = LiveBoardMatchDay.GetUtcBounds(started);
            try
            {
                await RunCycleAsync(settings, day, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Live board cycle failed.");
            }

            var now = DateTimeOffset.UtcNow;
            if (now >= day.End)
                continue;

            var delay = GetNextDelay(settings, now, now - started);
            await archive.WaitForChangeAsync(delay, stoppingToken);
        }
    }

    private async Task RunCycleAsync(
        LiveBoardSettings settings, (DateTimeOffset Start, DateTimeOffset End) day, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
        var scraper = scope.ServiceProvider.GetRequiredService<IFotMobScraperService>();
        var formatter = scope.ServiceProvider.GetRequiredService<ILiveBoardMessageFormatter>();

        var competitions = await repo.GetCompetitionsAsync(ct);
        var configuredIds = competitions.Select(competition => competition.SourceCompetitionId).ToHashSet();
        foreach (var removedId in _snapshots.Keys.Where(id => !configuredIds.Contains(id)).ToList())
            _snapshots.Remove(removedId);

        foreach (var competition in competitions)
        {
            var id = competition.SourceCompetitionId;
            if (_snapshots.ContainsKey(id))
                continue;
            var stored = await repo.GetStateAsync($"snapshot:{id}", ct);
            if (stored != null && JsonSerializer.Deserialize<CompetitionSnapshot>(stored) is { } snapshot)
                _snapshots[id] = snapshot;
        }

        var now = DateTimeOffset.UtcNow;
        if (_calendarDay != day.Start)
        {
            // A batch started before Tehran midnight contains the previous day's fixtures.
            _calendarRefresh = null;
            _nextCalendarRefresh = now;
            _calendarDay = day.Start;
            _calendarIncomplete = false;
        }
        if (_calendarRefresh == null && now >= _nextCalendarRefresh)
        {
            _calendarRefresh = RefreshCalendarAsync(competitions, day.Start, ct);
            _nextCalendarRefresh = now.AddMinutes(Math.Max(1, settings.OfflineRefreshMinutes));
        }

        var changed = new HashSet<string>();
        var hasLiveWork = GetTodayMatches(day).Any(match => ShouldRefreshLive(match, now.AddMinutes(1))) ||
            archive.GetBoard(now)?.LiveMatches.Count > 0;
        if (_calendarRefresh is { } calendar && (calendar.IsCompleted || !hasLiveWork))
        {
            _calendarRefresh = null;
            var fresh = await calendar;
            _calendarIncomplete = competitions.Any(competition => !fresh.ContainsKey(competition.SourceCompetitionId));
            foreach (var (id, snapshot) in fresh.Where(entry => configuredIds.Contains(entry.Key)))
            {
                MergeCalendar(id, snapshot);
                changed.Add(id);
            }
        }

        foreach (var id in await RefreshLiveMatchesAsync(scraper, day, settings.LiveRefreshSeconds, ct))
            changed.Add(id);

        foreach (var competition in competitions)
        {
            if (!_snapshots.TryGetValue(competition.SourceCompetitionId, out var snapshot))
                continue;
            foreach (var match in snapshot.Matches)
            {
                match.CompetitionName = competition.Name;
                match.CompetitionDisplayOrder = competition.DisplayOrder;
            }
        }
        var boardTime = DateTimeOffset.UtcNow;
        if (boardTime >= day.End)
            return;

        var lastFetch = _snapshots.Values.Where(snapshot => snapshot.FetchedAt >= day.Start)
            .Select(snapshot => (DateTimeOffset?)snapshot.FetchedAt).Max();
        var archiveBoard = archive.GetBoard(boardTime);
        var yesterday = archiveBoard?.Text;
        var matchesToShow = SelectMatches(boardTime, archiveBoard?.LiveMatches ?? []);
        var refreshIncomplete = _calendarIncomplete || matchesToShow.Any(match => match.DetailRefreshFailed);
        var animate = matchesToShow.Any(match => match.Status.IsInProgress());
        var content = formatter.Format(
            matchesToShow, lastFetch, settings.LiveRefreshSeconds, boardTime, yesterday, animate, refreshIncomplete);
        try
        {
            await PublishAsync(scope.ServiceProvider, repo, formatter, settings, matchesToShow, lastFetch, boardTime,
                yesterday, refreshIncomplete, animate, content, ct);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                foreach (var id in changed)
                    await repo.SetStateAsync($"snapshot:{id}", JsonSerializer.Serialize(_snapshots[id]), ct);
            }
        }
    }

    private async Task PublishAsync(IServiceProvider services, ILiveBoardRepository repo, ILiveBoardMessageFormatter formatter,
        LiveBoardSettings settings, List<MatchDto> matchesToShow, DateTimeOffset? lastFetch, DateTimeOffset boardTime,
        string yesterday, bool refreshIncomplete, bool animate, string content, CancellationToken ct)
    {
        var bot = services.GetRequiredService<ITelegramBotClient>();
        var messageId = _pinnedMessageId ??= await EnsureBoardMessagePinnedAsync(services, repo, bot, settings, ct);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var fingerprintKey = $"published:{settings.ChannelId}:{messageId}";
        _lastPublishedFingerprint ??= await repo.GetStateAsync(fingerprintKey, ct);
        if (fingerprint == _lastPublishedFingerprint || DateTimeOffset.UtcNow < _editAllowedAfter)
            return;

        try
        {
            var published = false;
            if (animate)
            {
                var rich = content;
                if (EditAnimatedBoardRequest.HasAnimation(rich))
                {
                    try
                    {
                        await RetryEditAsync(
                            () => bot.SendRequest(new EditAnimatedBoardRequest(settings.ChannelId, messageId, rich), ct), ct);
                        published = true;
                    }
                    catch (ApiRequestException ex) when ((ex.ErrorCode is 400 or 403) &&
                        !ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogWarning("Telegram declined the live board animation. Using the text update. {Reason}", ex.Message);
                    }
                }
            }
            if (!published)
            {
                var plain = animate
                    ? formatter.Format(matchesToShow, lastFetch, settings.LiveRefreshSeconds, boardTime, yesterday,
                        refreshIncomplete: refreshIncomplete)
                    : content;
                await RetryEditAsync(() => bot.EditMessageText(settings.ChannelId, messageId, plain,
                    ParseMode.Html, cancellationToken: ct), ct);
            }
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 429)
        {
            _editAllowedAfter = DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, ex.Parameters?.RetryAfter ?? 30));
            logger.LogWarning("Telegram rate limited live board edits until {RetryAt}.", _editAllowedAfter);
            return;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400 &&
            ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
        {
            // The pinned message already contains this text, for example after a restart.
        }
        catch (RequestException ex) when (!ct.IsCancellationRequested && IsTransientEditFailure(ex))
        {
            logger.LogWarning("Telegram connection interrupted during live board edit. The existing message remains published.");
            return;
        }
        _lastPublishedFingerprint = fingerprint;
        await repo.SetStateAsync(fingerprintKey, fingerprint, ct);
    }

    private async Task<Dictionary<string, CompetitionSnapshot>> RefreshCalendarAsync(
        IReadOnlyList<LiveBoardCompetition> competitions, DateTimeOffset day, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var scraper = scope.ServiceProvider.GetRequiredService<IFotMobScraperService>();
        var previous = _snapshots.ToDictionary(entry => entry.Key,
            entry => entry.Value.Matches.ToDictionary(match => match.SourceMatchId));
        var fresh = new ConcurrentDictionary<string, CompetitionSnapshot>();
        await Parallel.ForEachAsync(competitions, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (competition, token) =>
            {
                try
                {
                    previous.TryGetValue(competition.SourceCompetitionId, out var cachedMatches);
                    var matches = await scraper.GetMatchesForDayAsync(competition, day, token, cachedMatches);
                    fresh[competition.SourceCompetitionId] = new CompetitionSnapshot(DateTimeOffset.UtcNow, matches);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not refresh {Competition}.", competition.Name);
                }
            });
        return fresh.ToDictionary();
    }

    private void MergeCalendar(string id, CompetitionSnapshot incoming)
    {
        if (!_snapshots.TryGetValue(id, out var current))
        {
            _snapshots[id] = incoming;
            return;
        }

        var currentMatches = current.Matches.ToDictionary(match => match.SourceMatchId);
        var matches = incoming.Matches.Select(match =>
        {
            if (!currentMatches.TryGetValue(match.SourceMatchId, out var previous) || previous.StartUtc != match.StartUtc)
                return match;

            if (LiveBoardUpdates.IsEarlierMatchState(match, previous) ||
                (previous.Status.IsInProgress() && (match.Status is MatchStatus.Upcoming or MatchStatus.Unknown ||
                    match.Status.IsInProgress() && current.FetchedAt >= incoming.FetchedAt)))
                return previous;

            LiveBoardUpdates.PreserveMatchDetails(match, previous);
            LiveBoardUpdates.UpdateHighlights(match, previous, incoming.FetchedAt);
            return match;
        }).ToList();
        _snapshots[id] = new CompetitionSnapshot(incoming.FetchedAt > current.FetchedAt ? incoming.FetchedAt : current.FetchedAt, matches);
    }

    private async Task<IEnumerable<string>> RefreshLiveMatchesAsync(IFotMobScraperService scraper,
        (DateTimeOffset Start, DateTimeOffset End) day, int refreshSeconds, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var candidates = GetTodayMatches(day)
            .Where(match => ShouldRefreshLive(match, now) && !string.IsNullOrEmpty(match.DetailUrl))
            .OrderByDescending(match => match.Status.IsInProgress()).ToList();
        if (candidates.Count == 0)
            return [];

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(refreshSeconds * 0.6, 1, 6)));
        var refreshed = new ConcurrentDictionary<(string Competition, string Match), MatchDto>();
        await Parallel.ForEachAsync(candidates,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (previous, token) =>
            {
                var match = previous;
                try
                {
                    await RefreshAsync();
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    // This cycle is over. Keep the last confirmed state and retry on the next cycle.
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not refresh live match {MatchId}.", previous.SourceMatchId);
                }
                if (ReferenceEquals(match, previous))
                {
                    if (!previous.Status.IsInProgress())
                        return;
                    match = previous.Copy();
                    match.DetailRefreshFailed = true;
                }
                refreshed[(previous.SourceCompetitionId, previous.SourceMatchId)] = match;

                async Task RefreshAsync()
                {
                    if (budget.IsCancellationRequested)
                        return;
                    var updated = await scraper.GetMatchDetailAsync(previous.DetailUrl, previous.SourceMatchId,
                        previous.SourceCompetitionId, budget.Token);
                    if (updated == null || updated.StartUtc != previous.StartUtc || updated.Status == MatchStatus.Unknown ||
                        LiveBoardUpdates.IsEarlierMatchState(updated, previous))
                        return;

                    updated.HomeScore ??= previous.HomeScore;
                    updated.AwayScore ??= previous.AwayScore;
                    updated.CompetitionName = previous.CompetitionName;
                    updated.CompetitionDisplayOrder = previous.CompetitionDisplayOrder;
                    updated.HasFinalDetails = updated.Status == MatchStatus.Finished;
                    LiveBoardUpdates.PreserveMatchDetails(updated, previous);
                    LiveBoardUpdates.UpdateHighlights(updated, previous, DateTimeOffset.UtcNow);
                    match = updated;
                }
            });

        var changed = new List<string>();
        foreach (var group in refreshed.GroupBy(entry => entry.Key.Competition))
        {
            var snapshot = _snapshots[group.Key];
            var byId = group.ToDictionary(entry => entry.Key.Match, entry => entry.Value);
            var matches = snapshot.Matches.Select(match => byId.GetValueOrDefault(match.SourceMatchId, match)).ToList();
            var hasUpdate = group.Any(entry => !entry.Value.DetailRefreshFailed);
            _snapshots[group.Key] = new CompetitionSnapshot(hasUpdate ? DateTimeOffset.UtcNow : snapshot.FetchedAt, matches);
            if (hasUpdate)
                changed.Add(group.Key);
        }
        return changed;
    }

    private static bool ShouldRefreshLive(MatchDto match, DateTimeOffset now) => match.Status.IsInProgress() ||
        match.Status == MatchStatus.Upcoming && match.StartUtc <= now && match.StartUtc >= now.AddMinutes(-5);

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

    private List<MatchDto> SelectMatches(DateTimeOffset now, IReadOnlyList<MatchDto> overnightMatches)
    {
        return GetTodayMatches(LiveBoardMatchDay.GetUtcBounds(now)).Concat(overnightMatches).Select(match =>
        {
            if (match.RecentEventsUntil > now || match.RecentEvents.Count == 0)
                return match;

            var copy = match.Copy();
            copy.RecentEvents = [];
            copy.RecentEventsUntil = null;
            return copy;
        }).ToList();
    }

    private TimeSpan GetNextDelay(LiveBoardSettings settings, DateTimeOffset now, TimeSpan elapsed)
    {
        var day = LiveBoardMatchDay.GetUtcBounds(now);
        var matches = GetTodayMatches(day).ToList();
        var liveInterval = TimeSpan.FromSeconds(Math.Max(1, settings.LiveRefreshSeconds));
        var nearKickoff = matches.Any(match => match.Status == MatchStatus.Upcoming &&
            match.StartUtc >= now.AddMinutes(-5) && match.StartUtc <= now.AddMinutes(1));
        var interval = matches.Any(match => match.Status.IsInProgress()) || nearKickoff
            ? liveInterval - elapsed
            : TimeSpan.FromMinutes(Math.Max(1, settings.OfflineRefreshMinutes));
        var nextStart = matches.Where(match => match.Status == MatchStatus.Upcoming && match.StartUtc > now.AddMinutes(1))
            .Select(match => (TimeSpan?)(match.StartUtc - now - TimeSpan.FromMinutes(1))).Min();
        if (nextStart is { } untilStart && untilStart < interval)
            interval = untilStart;
        var untilMidnight = day.End - now;
        if (untilMidnight < interval)
            interval = untilMidnight;
        return interval < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : interval;
    }

    private IEnumerable<MatchDto> GetTodayMatches((DateTimeOffset Start, DateTimeOffset End) day) =>
        _snapshots.Values.SelectMany(snapshot => snapshot.Matches)
            .Where(match => match.StartUtc >= day.Start && match.StartUtc < day.End);

    private async Task<int> EnsureBoardMessagePinnedAsync(
        IServiceProvider services, ILiveBoardRepository repo, ITelegramBotClient bot,
        LiveBoardSettings settings, CancellationToken ct)
    {
        var messageId = await GetMessageIdAsync(settings, repo, ct)
            ?? await GetOrCreateBoardMessageAsync(services, repo, bot, settings, ct);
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
        IServiceProvider services, ILiveBoardRepository repo, ITelegramBotClient bot, LiveBoardSettings settings, CancellationToken ct)
    {
        var db = services.GetRequiredService<TelegramAggregatorContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({settings.ChannelId})", ct);
        if (await GetMessageIdAsync(settings, repo, ct) is int existingId)
            return existingId;

        var sent = await bot.SendMessage(settings.ChannelId,
            LiveBoardMessageFormatter.FormatHeading(DateTimeOffset.UtcNow, settings.LiveRefreshSeconds),
            ParseMode.Html, cancellationToken: ct);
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

    private sealed class CompetitionSnapshot(DateTimeOffset fetchedAt, List<MatchDto> matches)
    {
        public DateTimeOffset FetchedAt { get; } = fetchedAt;
        public List<MatchDto> Matches { get; } = matches;
    }
}
