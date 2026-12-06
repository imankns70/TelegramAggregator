namespace TelegramAggregator.WebAPI.Models.LiveBoard;

internal static class LiveBoardUpdates
{
    private static readonly TimeSpan HighlightDuration = TimeSpan.FromMinutes(2);

    internal static void ObserveLiveProgress(MatchDto current, MatchDto? previous, DateTimeOffset observedAt)
    {
        if (!current.Status.IsInProgress()) return;
        var changed = previous == null || current.Status != previous.Status || current.Minute != previous.Minute
            || current.HomeScore != previous.HomeScore || current.AwayScore != previous.AwayScore
            || current.Events.FirstOrDefault(e => e.Type == "status")?.ExtraMinute != previous.Events.FirstOrDefault(e => e.Type == "status")?.ExtraMinute;
        current.LastLiveProgressUtc = changed ? observedAt : previous!.LastLiveProgressUtc ?? observedAt;
    }

    internal static bool IsLiveStatusStale(MatchDto match, DateTimeOffset now) =>
        match.Status.IsInProgress() && match.LastLiveProgressUtc is { } last
        && now - last > TimeSpan.FromMinutes(match.Status == MatchStatus.Halftime ? 25 : 5);

    internal static bool ShouldDisplayLive(MatchDto match, DateTimeOffset now) =>
        match.Status.IsInProgress() && (!IsLiveStatusStale(match, now)
            || (match.LastStatusFetchedAt is { } confirmed && now - confirmed < TimeSpan.FromMinutes(2)
                && match.StartUtc <= now && now - match.StartUtc < TimeSpan.FromHours(3)));

    internal static MatchDto? ApplyScoreboardStatus(MatchDto prior, MatchDto observation, DateTimeOffset fetchedAt)
    {
        // A live heartbeat may omit the minute. This is still a fresh status/score
        // confirmation, not evidence that the game went backwards.
        if (observation.Status.IsInProgress() && observation.Status == prior.Status
            && observation.Minute == null && prior.Minute != null)
        {
            observation = observation.Copy();
            observation.Minute = prior.Minute;
            observation.Events = observation.Events.Where(e => e.Type != "status")
                .Concat(prior.Events.Where(e => e.Type == "status")).ToList();
        }
        if (observation.Status == MatchStatus.Unknown || prior.LastStatusFetchedAt > fetchedAt
            || (prior.Status == MatchStatus.Finished && observation.Status != MatchStatus.Finished)
            || IsEarlierMatchState(observation, prior))
            return null;

        var home = observation.HomeScore ?? prior.HomeScore;
        var away = observation.AwayScore ?? prior.AwayScore;
        var homePenalties = observation.HomeScorePen ?? prior.HomeScorePen;
        var awayPenalties = observation.AwayScorePen ?? prior.AwayScorePen;
        if (prior.Status == observation.Status && !observation.Status.IsInProgress()
            && home == prior.HomeScore && away == prior.AwayScore
            && homePenalties == prior.HomeScorePen && awayPenalties == prior.AwayScorePen)
            return null;

        var update = prior.Copy();
        update.Status = observation.Status;
        update.Minute = observation.Minute;
        update.HomeScore = home;
        update.AwayScore = away;
        update.HomeScorePen = homePenalties;
        update.AwayScorePen = awayPenalties;
        update.LastStatusFetchedAt = fetchedAt;
        update.Events = observation.Events.Where(e => e.Type == "status").ToList();
        update.HasDetailedEvents = false;
        update.DetailRefreshFailed = false;
        update.RecentEvents = [];
        update.RecentEventsUntil = null;
        ObserveLiveProgress(update, prior, fetchedAt);
        PreserveMatchDetails(update, prior);
        UpdateHighlights(update, prior, fetchedAt);
        return update;
    }

    public static bool IsEarlierMatchState(MatchDto current, MatchDto previous)
    {
        if (previous == null)
            return false;

        if (previous.Status == MatchStatus.Finished)
            return current.Status == MatchStatus.Upcoming || current.Status.IsInProgress();
        if (!previous.Status.IsInProgress())
            return false;
        if (current.Status == MatchStatus.Upcoming)
            return true;
        if (!current.Status.IsInProgress())
            return false;

        var currentPhase = Phase(current);
        var previousPhase = Phase(previous);
        if (currentPhase != previousPhase)
            return currentPhase < previousPhase;
        return previous.Minute.HasValue && (!current.Minute.HasValue || current.Minute < previous.Minute ||
            (current.Minute == previous.Minute && AddedMinute(current) < AddedMinute(previous)));

        static int Phase(MatchDto match) => match.Status switch
        {
            MatchStatus.PenaltyShootout => 4,
            MatchStatus.ExtraTime => 3,
            MatchStatus.Live when match.Minute > 45 => 2,
            MatchStatus.Halftime => 1,
            _ => 0
        };

        static int AddedMinute(MatchDto match) => int.TryParse(
            match.Events.FirstOrDefault(e => e.Type == "status")?.ExtraMinute, out var minute) ? minute : 0;
    }

    internal static List<MatchEvent> MergeSupplementaryEvents(IEnumerable<MatchEvent> primary, IEnumerable<MatchEvent> supplementary, bool allowNew)
    {
        var result = primary.ToList();
        foreach (var e in supplementary.Where(e => e.Type != "status"))
        {
            var candidates = result.Select((item, index) => (item, index))
                .Where(x => x.item.Type == e.Type && x.item.Team == e.Team && x.item.Minute == e.Minute
                    && (x.item.ExtraMinute ?? "") == (e.ExtraMinute ?? "")
                    && (x.item.Player == e.Player || string.IsNullOrWhiteSpace(x.item.Player) || string.IsNullOrWhiteSpace(e.Player)))
                .ToList();
            if (candidates.Count == 1)
            {
                var (item, index) = candidates[0];
                result[index] = new MatchEvent
                {
                    Type = item.Type, Team = item.Team, Minute = item.Minute, ExtraMinute = item.ExtraMinute,
                    Player = string.IsNullOrWhiteSpace(item.Player) ? e.Player : item.Player,
                    OtherPlayer = string.IsNullOrWhiteSpace(item.OtherPlayer) ? e.OtherPlayer : item.OtherPlayer
                };
            }
            else if (candidates.Count == 0 && allowNew) result.Add(e);
        }
        return result;
    }

    internal static void EnrichLiveDetails(MatchDto target, MatchDto observation)
    {
        if (target.SourceMatchId != observation.SourceMatchId || target.StartUtc != observation.StartUtc
            || !(target.Status.IsInProgress() || target.Status == MatchStatus.Finished)) return;
        if (observation.Statistics != null && (observation.Status.IsInProgress() || observation.Status == MatchStatus.Finished))
            target.Statistics = observation.Statistics;
        if (!observation.HasDetailedEvents || observation.HomeScore != target.HomeScore || observation.AwayScore != target.AwayScore)
            return;
        target.Events = MergeSupplementaryEvents(target.Events, observation.Events, true);
        target.HasDetailedEvents = true;
        target.HasFinalDetails |= target.Status == MatchStatus.Finished && observation.HasFinalDetails;
    }

    public static void PreserveMatchDetails(MatchDto current, MatchDto previous)
    {
        if (previous == null || current.StartUtc != previous.StartUtc ||
            !(current.Status.IsInProgress() || current.Status == MatchStatus.Finished))
            return;

        current.Statistics ??= previous.Statistics;
        if (current.Status == MatchStatus.Finished)
        {
            current.HasFinalDetails |= previous.HasFinalDetails;
            current.ArchivedEventsAt ??= previous.ArchivedEventsAt;
            current.ArchivedStatisticsAt ??= previous.ArchivedStatisticsAt;
        }
        if (current.HasDetailedEvents)
        {
            // Retain names/assists supplied by the other source, not stale or removed events.
            current.Events = MergeSupplementaryEvents(current.Events, previous.Events,
                current.HomeScore == previous.HomeScore && current.AwayScore == previous.AwayScore);
            return;
        }

        var knownEvents = current.Events.Select(Key).ToHashSet();
        var scoreCorrected = current.HomeScore < previous.HomeScore || current.AwayScore < previous.AwayScore;
        foreach (var previousEvent in previous.Events)
        {
            if (previousEvent.Type == "status" || (scoreCorrected && previousEvent.Type == "goal"))
                continue;
            if (knownEvents.Add(Key(previousEvent)))
                current.Events.Add(previousEvent);
        }

        current.HasDetailedEvents = previous.HasDetailedEvents;
    }

    public static void UpdateHighlights(MatchDto current, MatchDto? previous, DateTimeOffset now)
    {
        if (previous == null || !current.Status.IsInProgress())
            return;

        var previousEvents = previous.Events;
        var newEvents = current.Events.Where(e => e.Type != "status" &&
            (previous.HasDetailedEvents || previous.Status == MatchStatus.Upcoming || e.Type is "goal" or "redcard") &&
            !previousEvents.Any(p => p.Type == e.Type && p.Team == e.Team && p.Minute == e.Minute && (p.ExtraMinute ?? "") == (e.ExtraMinute ?? "")
                && (p.Player == e.Player || string.IsNullOrWhiteSpace(p.Player) || string.IsNullOrWhiteSpace(e.Player)))).ToList();

        if (current.Status != previous.Status && previous.Status != MatchStatus.Unknown)
            newEvents.Add(new MatchEvent { Type = "phase" });

        if (previous.Status.IsInProgress() && previous.HomeScore.HasValue && previous.AwayScore.HasValue
            && current.HomeScore.HasValue && current.AwayScore.HasValue
            && (current.HomeScore != previous.HomeScore || current.AwayScore != previous.AwayScore)
            && !newEvents.Any(e => e.Type == "goal"))
            newEvents.Add(new MatchEvent { Type = "score" });

        if (newEvents.Count > 0)
        {
            current.RecentEvents = newEvents.DistinctBy(Key).ToList();
            current.RecentEventsUntil = now + HighlightDuration;
        }
        else if (previous.RecentEventsUntil > now)
        {
            current.RecentEvents = previous.RecentEvents;
            current.RecentEventsUntil = previous.RecentEventsUntil;
        }
    }

    private static (string Type, string Team, string Player, string OtherPlayer, int Minute, string Extra) Key(MatchEvent e) =>
        (e.Type, e.Team, e.Player, e.OtherPlayer, e.Minute, e.ExtraMinute ?? "");
}
