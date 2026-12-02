using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using TelegramAggregator.WebAPI.Data;
using TelegramAggregator.WebAPI.Models;
using TelegramAggregator.WebAPI.Models.LiveBoard;
using TelegramAggregator.WebAPI.Services.LiveBoard;

namespace TelegramAggregator.WebAPI.BackgroundServices;

public sealed class LiveBoardArchiveService(
    IServiceScopeFactory scopeFactory, IOptions<AppSettings> appSettings,
    ILogger<LiveBoardArchiveService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly ConcurrentDictionary<string, List<MatchDto>> _results = new();
    private volatile ArchiveMessage _message;

    internal ArchiveMessage GetBoard(DateTimeOffset now)
    {
        var message = _message;
        return message?.TodayStart == LiveBoardMatchDay.GetUtcBounds(now).Start ? message : null;
    }

    internal Task WaitForChangeAsync(TimeSpan timeout, CancellationToken ct) => _changed.WaitAsync(timeout, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = appSettings.Value.LiveBoardSettings;
        if (settings.ChannelId == 0)
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            var today = LiveBoardMatchDay.GetUtcBounds(started);
            var yesterday = LiveBoardMatchDay.GetUtcBounds(today.Start.AddTicks(-1)).Start;
            if (_message?.TodayStart != today.Start)
                _results.Clear();

            bool complete;
            try
            {
                complete = await RefreshAsync(yesterday, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                complete = false;
                logger.LogWarning(ex, "Could not refresh yesterday's live board results.");
            }

            var matches = _results.Values.SelectMany(list => list).ToList();
            var live = matches.Where(match => match.Status.IsInProgress()).ToList();
            var archived = matches.Where(match => !match.Status.IsInProgress()).ToList();
            var text = archived.Count > 0 || live.Count == 0 || !complete
                ? LiveBoardMessageFormatter.FormatYesterday(yesterday, archived, refreshIncomplete: !complete)
                : null;
            var previous = _message;
            _message = new ArchiveMessage(today.Start, text, live);
            if (previous?.TodayStart != today.Start || previous.Text != text ||
                previous.LiveMatches.Count > 0 || live.Count > 0)
            {
                if (_changed.CurrentCount == 0)
                    _changed.Release();
            }

            var now = DateTimeOffset.UtcNow;
            var delay = live.Count > 0
                ? TimeSpan.FromSeconds(Math.Max(1, settings.LiveRefreshSeconds - (now - started).TotalSeconds))
                : TimeSpan.FromMinutes(complete ? 15 : 1);
            var untilMidnight = today.End - now;
            if (untilMidnight > TimeSpan.Zero)
                await Task.Delay(untilMidnight < delay ? untilMidnight : delay, stoppingToken);
        }
    }

    private async Task<bool> RefreshAsync(DateTimeOffset yesterday, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
        var scraper = scope.ServiceProvider.GetRequiredService<IFotMobScraperService>();
        var competitions = await repo.GetCompetitionsAsync(ct);
        var activeIds = competitions.Select(competition => competition.SourceCompetitionId).ToHashSet();
        foreach (var id in _results.Keys.Where(id => !activeIds.Contains(id)))
            _results.TryRemove(id, out _);

        var failures = 0;
        await Parallel.ForEachAsync(competitions,
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (competition, token) =>
            {
                try
                {
                    _results.TryGetValue(competition.SourceCompetitionId, out var previous);
                    var previousMatches = previous?.ToDictionary(match => match.SourceMatchId);
                    var matches = await scraper.GetMatchesForDayAsync(competition, yesterday, token, previousMatches);
                    foreach (var match in matches)
                    {
                        match.CompetitionDisplayOrder = competition.DisplayOrder;
                        if (previousMatches != null && previousMatches.TryGetValue(match.SourceMatchId, out var priorMatch))
                        {
                            LiveBoardUpdates.PreserveMatchDetails(match, priorMatch);
                            LiveBoardUpdates.UpdateHighlights(match, priorMatch, DateTimeOffset.UtcNow);
                        }
                    }

                    if (matches.Any(match => match.DetailRefreshFailed))
                        Interlocked.Increment(ref failures);

                    _results[competition.SourceCompetitionId] = matches;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failures);
                    logger.LogWarning(ex, "Could not read yesterday's results for {Competition}.", competition.Name);
                }
            });

        return failures == 0;
    }

    internal sealed record ArchiveMessage(DateTimeOffset TodayStart, string Text, IReadOnlyList<MatchDto> LiveMatches);
}
