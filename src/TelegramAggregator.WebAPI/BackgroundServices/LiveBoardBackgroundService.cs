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
    IOptions<AppSettings> appSettings) : BackgroundService
{
    private readonly Dictionary<DateOnly, DaySnapshot> _days = new();
    private readonly Dictionary<DateOnly, DateTimeOffset> _nextRefresh = new();
    private readonly HashSet<DateOnly> _failedDays = new();
    private readonly Dictionary<int, string> _fingerprints = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _detailAttempted = new();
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
            var toMidnight = LiveBoardMatchDay.GetCalendarUtcBounds(now).End - now;
            if (toMidnight < delay) delay = toMidnight;
            await Task.Delay(delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay, stoppingToken);
        }
    }

    private async Task RunCycleAsync(LiveBoardSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
        var scraper = scope.ServiceProvider.GetRequiredService<IVarzesh3LiveBoardService>();
        var today = ToDate(now);
        var desired = new[] { -1, 0, 1 }.Select(offset => (Offset: offset, Date: today.AddDays(offset))).ToList();
        foreach (var date in _days.Keys.Concat(_nextRefresh.Keys).Distinct().Where(date => !desired.Any(d => d.Date == date)).ToList())
        {
            _days.Remove(date);
            _nextRefresh.Remove(date);
            _failedDays.Remove(date);
        }
        foreach (var (_, date) in desired)
        {
            if (_days.ContainsKey(date)) continue;
            var stored = await repo.GetStateAsync(SnapshotKey(date), ct);
            if (stored != null && JsonSerializer.Deserialize<DaySnapshot>(stored) is { } snapshot)
                _days[date] = snapshot;
        }

        var previous = AllMatches(now).ToDictionary(m => m.SourceMatchId);
        var ongoing = HasLiveWork(now);
        var changed = new HashSet<DateOnly>();
        var incomplete = new HashSet<int>();
        // Fetch each date from the site's own tabs; no league configuration or FotMob fallback.
        var requests = desired.Where(d => !_days.ContainsKey(d.Date)
            || !_nextRefresh.TryGetValue(d.Date, out var next) || next <= now
            || ongoing && (d.Offset == 0 || d.Offset == -1 && previous.Values.Any(m =>
                ToDate(m.StartUtc) == d.Date && m.Status.IsInProgress()))).ToList();
        var fetched = new ConcurrentDictionary<DateOnly, DaySnapshot>();
        var failed = new ConcurrentDictionary<int, byte>();
        await Parallel.ForEachAsync(requests, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (d, token) =>
            {
                try
                {
                    var fixtures = await scraper.GetDayAsync(d.Offset, token);
                    var fetchedAt = DateTimeOffset.UtcNow;
                    if (ToDate(fetchedAt) != today)
                        return; // tabs changed date during the request
                    var matches = fixtures.Select(match =>
                    {
                        if (!previous.TryGetValue(match.SourceMatchId, out var prior) || prior.StartUtc != match.StartUtc)
                            return match;
                        if (LiveBoardUpdates.IsEarlierMatchState(match, prior) ||
                            match.Status == MatchStatus.Unknown && prior.Status != MatchStatus.Unknown)
                            return prior.Copy();
                        LiveBoardUpdates.PreserveMatchDetails(match, prior);
                        LiveBoardUpdates.UpdateHighlights(match, prior, fetchedAt);
                        return match;
                    }).ToList();
                    fetched[d.Date] = new DaySnapshot(fetchedAt, matches);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    failed[d.Offset] = 0;
                    logger.LogWarning(ex, "Could not read Varzesh3 calendar for {Date}.", d.Date);
                }
            });
        if (ToDate(DateTimeOffset.UtcNow) != today) return;

        foreach (var (offset, date) in requests)
        {
            if (fetched.TryGetValue(date, out var fresh))
            {
                _days[date] = fresh;
                _failedDays.Remove(date);
                changed.Add(date);
            }
            if (failed.ContainsKey(offset)) _failedDays.Add(date);
            var minutes = failed.ContainsKey(offset) ? 1 : offset == 0 ? Math.Max(1, settings.OfflineRefreshMinutes) : 15;
            _nextRefresh[date] = now.AddMinutes(minutes);
        }

        // Match detail pages provide events and stats. Limit concurrency and give the
        // live refresh a finite budget, keeping calendar scores if a detail page fails.
        var liveMatches = AllMatches(now).Where(m => m.Status.IsInProgress() ||
            m.Status == MatchStatus.Finished && previous.TryGetValue(m.SourceMatchId, out var prior)
                && (prior.Status.IsInProgress() || prior.DetailRefreshFailed) && !m.HasFinalDetails)
            .OrderBy(m => _detailAttempted.GetValueOrDefault(m.SourceMatchId)).ToList();
        var activeDetailIds = liveMatches.Select(m => m.SourceMatchId).ToHashSet();
        foreach (var id in _detailAttempted.Keys.Where(id => !activeDetailIds.Contains(id)))
            _detailAttempted.TryRemove(id, out _);
        var detailed = new ConcurrentDictionary<string, MatchDto>();
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(Math.Max(8, settings.LiveRefreshSeconds)));
            await Parallel.ForEachAsync(liveMatches, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (match, token) =>
                {
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        _detailAttempted[match.SourceMatchId] = DateTimeOffset.UtcNow;
                        var update = await scraper.GetDetailAsync(match, budget.Token);
                        if (update != null && !LiveBoardUpdates.IsEarlierMatchState(update, match))
                        {
                            LiveBoardUpdates.PreserveMatchDetails(update, match);
                            LiveBoardUpdates.UpdateHighlights(update, previous.GetValueOrDefault(match.SourceMatchId) ?? match, DateTimeOffset.UtcNow);
                            detailed[match.SourceMatchId] = update;
                            return;
                        }
                    }
                    catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested) { }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Could not refresh Varzesh3 match {MatchId}.", match.SourceMatchId);
                    }
                    var copy = match.Copy();
                    copy.DetailRefreshFailed = true;
                    detailed[match.SourceMatchId] = copy;
                });
        }
        foreach (var date in _days.Keys.ToList())
        {
            var snapshot = _days[date];
            if (!snapshot.Matches.Any(m => detailed.ContainsKey(m.SourceMatchId))) continue;
            _days[date] = new DaySnapshot(snapshot.FetchedAt,
                snapshot.Matches.Select(m => detailed.GetValueOrDefault(m.SourceMatchId, m)).ToList());
            changed.Add(date);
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
                || data.FetchedAt < now.AddMinutes(offset == 0 ? -10 : -30)
                || matchesToShow.Any(m => ToDate(m.StartUtc) == date && m.DetailRefreshFailed))
                incomplete.Add(offset);
        }
        var lastFetch = _days.TryGetValue(today, out var todays) ? (DateTimeOffset?)todays.FetchedAt : null;
        var pages = LiveBoardMessageFormatter.FormatSourcePages(matchesToShow, now, lastFetch,
            settings.LiveRefreshSeconds, incomplete);
        await PublishPagesAsync(scope.ServiceProvider, repo, settings, pages, ct);
    }

    private static DateOnly ToDate(DateTimeOffset time) => DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(time).Date);
    private static string SnapshotKey(DateOnly date) => $"varzesh3:snapshot:{date:yyyyMMdd}";
    private IEnumerable<MatchDto> AllMatches(DateTimeOffset now)
    {
        var today = ToDate(now);
        return _days.SelectMany(x => x.Value.Matches.Select(m => (Date: x.Key, x.Value.FetchedAt, Match: m)))
            .Where(x => ToDate(x.Match.StartUtc) >= today.AddDays(-1) && ToDate(x.Match.StartUtc) <= today.AddDays(1))
            .OrderByDescending(x => x.Date == ToDate(x.Match.StartUtc))
            .ThenByDescending(x => x.FetchedAt)
            .Select(x => x.Match).DistinctBy(m => m.SourceMatchId);
    }
    private bool HasLiveWork(DateTimeOffset now) => AllMatches(now).Any(m => m.Status.IsInProgress() ||
        m.Status == MatchStatus.Upcoming && m.StartUtc <= now.AddMinutes(1) && m.StartUtc >= now.AddMinutes(-5));

    private async Task PublishPagesAsync(IServiceProvider services, ILiveBoardRepository repo, LiveBoardSettings settings,
        List<LiveBoardMessageFormatter.BoardPage> pages, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow < _editAllowedAfter) return;
        var bot = services.GetRequiredService<ITelegramBotClient>();
        var primary = _pinnedMessageId ??= await EnsureBoardMessagePinnedAsync(services, repo, bot, settings, ct);
        var ids = new List<int> { primary };
        var countKey = $"varzesh3:pages:{settings.ChannelId}";
        var oldCount = int.TryParse(await repo.GetStateAsync(countKey, ct), out var storedCount) ? storedCount : 1;
        for (var i = 1; i < pages.Count; i++)
            ids.Add(await GetOrCreatePageAsync(services, repo, bot, settings, i, pages[i].Content, ct));
        if (pages.Count > oldCount)
            await repo.SetStateAsync(countKey, pages.Count.ToString(), ct);

        var firstByDay = pages.Select((page, index) => (page.DayOffset, index)).GroupBy(p => p.DayOffset)
            .ToDictionary(g => g.Key, g => g.First().index);
        string Link(int index, string label) =>
            $"<a href=\"https://t.me/c/{settings.ChannelId.ToString()[4..]}/{ids[index]}\">{label}</a>";
        var dayNav = string.Join(" | ", new[] { -1, 0, 1 }.Select(offset =>
            Link(firstByDay[offset], offset == -1 ? "دیروز" : offset == 1 ? "فردا" : "امروز")));

        for (var i = 0; i < pages.Count; i++)
        {
            var nav = dayNav;
            if (i > 0) nav += " | " + Link(i - 1, "قبلی");
            if (i + 1 < pages.Count) nav += " | " + Link(i + 1, "بعدی");
            await PublishPageAsync(repo, bot, settings, ids[i], pages[i].Content + "\n\n" + nav, ct);
            if (DateTimeOffset.UtcNow < _editAllowedAfter) return;
        }
        // Keep old bot-owned page IDs reusable, but never leave stale scores visible.
        for (var i = pages.Count; i < oldCount; i++)
        {
            if (int.TryParse(await repo.GetStateAsync(PageKey(settings.ChannelId, i), ct), out var oldId) && oldId != primary)
                await PublishPageAsync(repo, bot, settings, oldId, "این صفحه فعلاً مورد نیاز نیست.\n" + Link(0, "بورد فوتبال"), ct);
            if (DateTimeOffset.UtcNow < _editAllowedAfter) return;
        }
    }

    private static string PageKey(long channelId, int index) => $"varzesh3:page:{channelId}:{index}";
    private static async Task<int> GetOrCreatePageAsync(IServiceProvider services, ILiveBoardRepository repo,
        ITelegramBotClient bot, LiveBoardSettings settings, int index, string text, CancellationToken ct)
    {
        var key = PageKey(settings.ChannelId, index);
        if (int.TryParse(await repo.GetStateAsync(key, ct), out var id) && id > 0) return id;
        var db = services.GetRequiredService<TelegramAggregatorContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({settings.ChannelId})", ct);
        if (int.TryParse(await repo.GetStateAsync(key, ct), out id) && id > 0) return id;
        var message = await bot.SendMessage(settings.ChannelId, text, ParseMode.Html, disableNotification: true, cancellationToken: ct);
        await repo.SetStateAsync(key, message.MessageId.ToString(), CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        return message.MessageId;
    }

    private async Task PublishPageAsync(ILiveBoardRepository repo, ITelegramBotClient bot,
        LiveBoardSettings settings, int messageId, string content, CancellationToken ct)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var key = $"published:{settings.ChannelId}:{messageId}";
        if (!_fingerprints.TryGetValue(messageId, out var previous))
            previous = await repo.GetStateAsync(key, ct);
        if (previous == fingerprint || DateTimeOffset.UtcNow < _editAllowedAfter) return;
        try
        {
            await RetryEditAsync(() => bot.EditMessageText(settings.ChannelId, messageId, content,
                ParseMode.Html, cancellationToken: ct), ct);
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
            logger.LogWarning("Could not edit board page; keeping existing message.");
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

    private sealed record DaySnapshot(DateTimeOffset FetchedAt, List<MatchDto> Matches);
}
