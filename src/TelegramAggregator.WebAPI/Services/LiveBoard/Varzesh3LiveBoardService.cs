using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using TelegramAggregator.WebAPI.Models.LiveBoard;

namespace TelegramAggregator.WebAPI.Services.LiveBoard;

public interface IVarzesh3LiveBoardService
{
    Task<List<MatchDto>> GetDayAsync(int offset, CancellationToken ct);
    Task<List<MatchDto>?> GetLiveScoresAsync(CancellationToken ct);
    Task<List<MatchDto>> GetVisibleScoresAsync(int offset, CancellationToken ct);
    Task<MatchDto?> GetStatisticsAsync(MatchDto match, CancellationToken ct);
    Task<MatchDto?> GetArchivedStatisticsAsync(MatchDto match, CancellationToken ct);
    Task<MatchDto?> GetDetailAsync(MatchDto match, CancellationToken ct);
}

public sealed class Varzesh3LiveBoardService(IPlaywrightService playwright, IHttpClientFactory clients,
    ILogger<Varzesh3LiveBoardService> logger) : IVarzesh3LiveBoardService, IAsyncDisposable
{
    private readonly object _liveContextGate = new();
    private Task<IBrowserContext>? _liveContextTask;
    private readonly object _apiCooldownGate = new();
    private readonly Dictionary<string, (DateTimeOffset Until, bool RateLimited)> _apiRetryAfter = new();
    private DateTimeOffset _visibleRetryAfter;
    private bool ApiCoolingDown(string endpoint, bool rateLimitsOnly = false)
    {
        lock (_apiCooldownGate)
            return _apiRetryAfter.TryGetValue(endpoint, out var pause) && DateTimeOffset.UtcNow < pause.Until
                && (!rateLimitsOnly || pause.RateLimited);
    }

    private void PauseApi(string endpoint, TimeSpan delay, int status)
    {
        lock (_apiCooldownGate)
        {
            var until = DateTimeOffset.UtcNow + delay;
            if (until <= _apiRetryAfter.GetValueOrDefault(endpoint).Until) return;
            _apiRetryAfter[endpoint] = (until, status is 403 or 429);
            logger.LogWarning("Varzesh3 API HTTP {Status}; suspending {Endpoint} until {RetryAt:O}.", status, endpoint, until);
        }
    }
    private const string MatchApi = "https://web-api.varzesh3.com/v2.0/football/matches/";
    private const string LiveScoreUrl = "https://www.varzesh3.ir/livescore";
    private const string PublicCalendarApi = "https://web-api.varzesh3.com/v2.0/livescore/";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<List<MatchDto>> GetDayAsync(int offset, CancellationToken ct)
    {
        var label = offset switch { -1 => "دیروز", 0 => "امروز", 1 => "فردا", _ => throw new ArgumentOutOfRangeException(nameof(offset)) };
        var requested = DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(DateTimeOffset.UtcNow).Date.AddDays(offset));
        var endpoint = offset == 0 ? "today" : offset.ToString(CultureInfo.InvariantCulture);
        var url = PublicCalendarApi + endpoint;
        var json = await GetJsonAsync(url, ct);
        if (json != null && TryParseApiCalendar(json, requested, out var direct) && direct.Count > 0)
            return direct;
        if (ApiCoolingDown(url, rateLimitsOnly: true))
            throw new InvalidOperationException("Varzesh3 API is temporarily unavailable; calendar refresh deferred.");
        logger.LogWarning("Varzesh3 JSON calendar {Date} did not return a validated day.", requested);
        return await GetDayViaPageAsync(label, endpoint, requested, ct);
    }

    // The visible calendar is an independent, low-frequency source of status confirmation.
    public Task<List<MatchDto>> GetVisibleScoresAsync(int offset, CancellationToken ct)
    {
        var label = offset switch { -1 => "دیروز", 0 => "امروز", _ => throw new ArgumentOutOfRangeException(nameof(offset)) };
        var requested = DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(DateTimeOffset.UtcNow).Date.AddDays(offset));
        return GetDayViaPageAsync(label, offset == 0 ? "today" : "-1", requested, ct, statusOnly: true);
    }

    private async Task<List<MatchDto>> GetDayViaPageAsync(string label, string endpoint, DateOnly requested, CancellationToken ct, bool statusOnly = false)
    {
        lock (_apiCooldownGate)
            if (DateTimeOffset.UtcNow < _visibleRetryAfter) throw new InvalidOperationException("Visible calendar requests are cooling down.");
        await using var context = await playwright.CreateContextAsync(ct).WaitAsync(ct);
        var page = await context.NewPageAsync().WaitAsync(ct);
        var navigation = await page.GotoAsync(LiveScoreUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15000 }).WaitAsync(ct);
        if (navigation is { Status: 403 or 429 })
        {
            var retry = TimeSpan.FromMinutes(5);
            if (navigation.Headers.TryGetValue("retry-after", out var header))
            {
                if (int.TryParse(header, out var seconds) && seconds > 300) retry = TimeSpan.FromSeconds(seconds);
                else if (DateTimeOffset.TryParse(header, out var until) && until - DateTimeOffset.UtcNow > retry)
                    retry = until - DateTimeOffset.UtcNow;
            }
            lock (_apiCooldownGate) _visibleRetryAfter = DateTimeOffset.UtcNow + retry;
            throw new InvalidOperationException($"Visible calendar unavailable (HTTP {navigation.Status}).");
        }

        // Restrict selection to the actual calendar control, not a news title or other text.
        var tab = page.Locator($"span[data-active]:text-is(\"{label}\")");
        await tab.WaitForAsync(new() { Timeout = 10000 }).WaitAsync(ct);
        // Next.js serves the initial page before the date control is hydrated. If the
        // click has no effect, wait for the active attribute and retry once.
        for (var attempt = 0; attempt < 2 && await tab.GetAttributeAsync("data-active").WaitAsync(ct) != "true"; attempt++)
        {
            try
            {
                // Capture the JSON naturally requested by the site's date switch;
                // fall back to DOM extraction when the response is not available.
                if (statusOnly)
                {
                    await tab.ClickAsync(new() { Timeout = 5000 }).WaitAsync(ct);
                    await Task.Delay(1000, ct);
                    continue;
                }
                var response = await page.RunAndWaitForResponseAsync(
                    () => tab.ClickAsync(new() { Timeout = 5000 }),
                    r => r.Ok && Uri.TryCreate(r.Url, UriKind.Absolute, out var uri)
                        && (uri.IdnHost.EndsWith(".varzesh3.ir", StringComparison.OrdinalIgnoreCase)
                            || uri.IdnHost.EndsWith(".varzesh3.com", StringComparison.OrdinalIgnoreCase))
                        && uri.AbsolutePath.EndsWith("/livescore/" + endpoint, StringComparison.OrdinalIgnoreCase),
                    new PageRunAndWaitForResponseOptions { Timeout = 7000 }).WaitAsync(ct);
                if (TryParseApiCalendar(await response.TextAsync().WaitAsync(ct), requested, out var captured) && captured.Count > 0)
                    return captured;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Calendar tab {Label} will be read from its displayed fixtures.", label);
            }
            for (var poll = 0; poll < 12; poll++)
            {
                if (await tab.GetAttributeAsync("data-active").WaitAsync(ct) == "true") break;
                await Task.Delay(250, ct);
            }
        }
        if (await tab.GetAttributeAsync("data-active").WaitAsync(ct) != "true")
            throw new InvalidDataException($"Varzesh3 did not activate calendar tab {label}.");

        // The active tab changes before its fixtures arrive. Read the selected tab
        // and dated fixtures atomically, require the requested date, and wait for
        // two matching fixture lists rather than trusting a date anywhere on the page.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        string? previousSignature = null;
        try
        {
            while (true)
            {
                budget.Token.ThrowIfCancellationRequested();
                var json = await page.EvaluateAsync<string>(CalendarScript).WaitAsync(budget.Token);
                if (TryReadSelectedDay(json, label, requested, out var matches, out var signature, statusOnly))
                {
                    if (signature == previousSignature)
                        return matches;
                    previousSignature = signature;
                }
                else
                    previousSignature = null;
                await Task.Delay(500, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new System.TimeoutException($"Varzesh3 calendar {label} did not finish loading for {requested:yyyy-MM-dd}.");
        }
    }

    internal static bool TryParseApiCalendar(string json, DateOnly requested, out List<MatchDto> matches, bool liveOnly = false)
    {
        matches = [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            var hasDay = false;
            var order = 0;
            foreach (var league in document.RootElement.EnumerateArray())
            {
                order++;
                if (league.ValueKind != JsonValueKind.Object || !league.TryGetProperty("dates", out var dates) || dates.ValueKind != JsonValueKind.Array) continue;
                var leagueLink = Value(league, "link");
                var football = leagueLink.StartsWith("/football/", StringComparison.OrdinalIgnoreCase)
                    || Value(league, "sport") == "1";
                foreach (var dateGroup in dates.EnumerateArray())
                {
                    if (!TryStart(Value(dateGroup, "date"), "00:00", out var groupUtc)) continue;
                    if (DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(groupUtc).Date) != requested) continue;
                    hasDay = true;
                    if (!football) continue;
                    if (!dateGroup.TryGetProperty("matches", out var fixtures) || fixtures.ValueKind != JsonValueKind.Array)
                    {
                        if (liveOnly) continue;
                        return false;
                    }
                    foreach (var fixture in fixtures.EnumerateArray())
                    {
                        var id = Value(fixture, "id");
                        var leagueId = Value(league, "id");
                        var name = Value(league, "title");
                        var home = Value(Child(fixture, "host"), "name");
                        var away = Value(Child(fixture, "guest"), "name");
                        if (id.Length == 0 || leagueId.Length == 0 || name.Length == 0 || home.Length == 0 || away.Length == 0)
                        {
                            if (liveOnly) continue;
                            return false;
                        }
                        var statusText = Value(fixture, "statusTitle");
                        var minute = Value(fixture, "liveTime");
                        var status = ParseApiStatus(Value(fixture, "status"), statusText, string.Equals(Value(fixture, "isLive"), "true", StringComparison.OrdinalIgnoreCase));
                        if (!DateTimeOffset.TryParse(Value(fixture, "startOnUtc"), CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal, out var start))
                        {
                            var time = Value(fixture, "time");
                            if (time.Length == 0 && (status is MatchStatus.Postponed or MatchStatus.Cancelled)) time = "00:00";
                            if (!TryStart(Value(dateGroup, "date"), time, out start)) { if (liveOnly) continue; return false; }
                        }
                        if (DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(start).Date) == requested.AddDays(1)) continue;
                        if (DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(start).Date) != requested) { if (liveOnly) continue; return false; }
                        var link = Value(fixture, "link");
                        if (link != "/football/match/" + id && !link.StartsWith("/football/match/" + id + "/", StringComparison.Ordinal)) { if (liveOnly) continue; return false; }
                        var goals = Child(fixture, "goals");
                        var penalties = Child(fixture, "penalties");
                        var match = new MatchDto
                        {
                            SourceMatchId = "v3:" + id, SourceCompetitionId = "v3:" + leagueId,
                            CompetitionName = Regex.Replace(name, @"\s*-\s*هفته\s+.*$", ""),
                            CompetitionDisplayOrder = order, HomeTeam = home, HomeTeamFa = home,
                            AwayTeam = away, AwayTeamFa = away, StartUtc = start.ToUniversalTime(),
                            Status = status, HomeScore = Number(Value(goals, "host")), AwayScore = Number(Value(goals, "guest")),
                            HomeScorePen = Number(Value(penalties, "host")), AwayScorePen = Number(Value(penalties, "guest")),
                            SourceUrl = LiveScoreUrl, DetailUrl = new Uri(new Uri(LiveScoreUrl), link).AbsoluteUri
                        };
                        SetMinute(match, minute.Length > 0 ? minute : statusText);
                        matches.Add(match);
                    }
                }
            }
            if (!hasDay) return false;
            matches = matches.DistinctBy(m => m.SourceMatchId).ToList();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        static JsonElement Child(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var child) ? child : default;
        static string Value(JsonElement item, string key)
        {
            var value = Child(item, key);
            return value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "" : value.ToString();
        }
    }

    internal static bool TryReadSelectedDay(string json, string label, DateOnly requested,
        out List<MatchDto> matches, out string signature, bool statusOnly = false)
    {
        matches = [];
        signature = "";
        var observation = JsonSerializer.Deserialize<CalendarObservation>(json, Json);
        if (observation?.Active != label || observation.Rows == null || observation.DateHeaders == null)
            return false;

        // A tab may include some fixtures from the following civil date. A dated
        // fixture from an earlier day is evidence that the old tab is still visible.
        var dated = new List<(CalendarRow Row, DateOnly Date)>();
        foreach (var row in observation.Rows)
        {
            if (!TryStart(row.Date, "00:00", out var utc)) { if (statusOnly) continue; return false; }
            var date = DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(utc).Date);
            if (date < requested || date > requested.AddDays(1)) return false;
            dated.Add((row, date));
        }
        var sameDay = dated.Where(x => x.Date == requested).Select(x => x.Row).ToList();
        var hasRequestedHeader = observation.DateHeaders.Any(header =>
            TryStart(header, "00:00", out var utc)
            && DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(utc).Date) == requested);
        // Other sports can be present without a football fixture. Do not treat
        // a transient blank list as a confirmed empty day.
        if (sameDay.Count == 0 && !(hasRequestedHeader && observation.SportsMatchCount > 0)
            && !(hasRequestedHeader && observation.Empty && observation.SportsMatchCount == 0 && observation.Rows.Count == 0))
            return false;
        try
        {
            if (statusOnly)
            {
                foreach (var row in sameDay)
                    try { matches.AddRange(ParseCalendarRows([row])); } catch (InvalidDataException) { }
                matches = matches.DistinctBy(m => m.SourceMatchId).ToList();
                if (matches.Count == 0) return false;
            }
            else matches = ParseCalendarRows(sameDay);
        }
        catch (InvalidDataException)
        {
            return false; // a partially rendered fixture must not replace the cache
        }
        signature = $"{observation.SportsMatchCount}:" + string.Join("|", matches
            .Select(m => $"{m.SourceMatchId}:{m.StartUtc:O}"));
        return true;
    }

    public async Task<List<MatchDto>?> GetLiveScoresAsync(CancellationToken ct)
    {
        var date = DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(DateTimeOffset.UtcNow).Date);
        var json = await GetJsonAsync(PublicCalendarApi + "today", ct);
        return json != null && TryParseApiCalendar(json, date, out var matches, liveOnly: true) ? matches : null;
    }

    private async Task<string?> GetJsonAsync(string url, CancellationToken ct)
    {
        var endpoint = url.StartsWith(MatchApi, StringComparison.Ordinal) ? MatchApi : url;
        if (ApiCoolingDown(endpoint)) return null;
        try
        {
            using var client = clients.CreateClient("Varzesh3Calendar");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return await response.Content.ReadAsStringAsync(ct);
            var code = (int)response.StatusCode;
            logger.LogWarning("Varzesh3 API returned HTTP {Status} for {Path}.", code, new Uri(url).AbsolutePath);
            if (code is 429 or 403)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromMinutes(5));
                PauseApi(endpoint, delay > TimeSpan.FromMinutes(5) ? delay : TimeSpan.FromMinutes(5), code);
            }
            else if (code >= 500) PauseApi(endpoint, TimeSpan.FromSeconds(60), code);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Varzesh3 JSON request unavailable.");
            PauseApi(endpoint, TimeSpan.FromSeconds(30), 0);
            return null;
        }
    }

    public async Task<MatchDto?> GetDetailAsync(MatchDto match, CancellationToken ct)
    {
        if (!match.SourceMatchId.StartsWith("v3:", StringComparison.Ordinal)
            || !long.TryParse(match.SourceMatchId[3..], out var id)) return null;
        var json = await GetJsonAsync(MatchApi + id.ToString(CultureInfo.InvariantCulture), ct);
        return json == null ? null : ParseApiDetail(json, match);
    }

    internal static MatchDto? ParseApiDetail(string json, MatchDto prior)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            static JsonElement Child(JsonElement item, string key) =>
                item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
            static string Value(JsonElement item, string key)
            {
                var value = Child(item, key);
                return value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "" : value.ToString();
            }
            if ("v3:" + Value(root, "id") != prior.SourceMatchId ||
                Value(Child(root, "host"), "name").Length == 0 || Value(Child(root, "guest"), "name").Length == 0)
                return null;
            var status = ParseApiStatus(Value(root, "status"), Value(root, "statusTitle"), string.Equals(Value(root, "isLive"), "true", StringComparison.OrdinalIgnoreCase));
            if (status == MatchStatus.Unknown) return null;
            var current = prior.Copy();
            current.Status = status;
            current.HomeScore = Number(Value(Child(root, "goals"), "host")) ?? prior.HomeScore;
            current.AwayScore = Number(Value(Child(root, "goals"), "guest")) ?? prior.AwayScore;
            current.Events = [];
            current.Minute = null;
            var time = Value(root, "liveTime");
            SetMinute(current, time.Length > 0 ? time : Value(root, "statusTitle"));
            if (status.IsInProgress() && current.Minute == null && prior.Status == status)
            {
                current.Minute = prior.Minute;
                current.Events.AddRange(prior.Events.Where(e => e.Type == "status"));
            }
            var events = Child(root, "events");
            current.HasDetailedEvents = events.ValueKind == JsonValueKind.Array;
            if (current.HasDetailedEvents)
                foreach (var e in events.EnumerateArray())
                {
                    var side = Value(e, "side");
                    if (side is not ("0" or "1")) continue;
                    var type = EventType(Value(e, "description"));
                    if (type == null) continue;
                    var minute = Regex.Match(Digits(Value(e, "time")), @"(\d+)(?:\+(\d+))?");
                    if (!minute.Success || !int.TryParse(minute.Groups[1].Value, out var m)) continue;
                    var player = type switch
                    {
                        "goal" => Value(e, "strickerName"),
                        "substitution" => Value(e, "incomingPlayerName"),
                        _ => Value(e, "offendingPlayerName")
                    };
                    current.Events.Add(new MatchEvent
                    {
                        Type = type, Team = side == "0" ? prior.HomeTeam : prior.AwayTeam,
                        Player = player, OtherPlayer = type switch { "substitution" => Value(e, "outgoingPlayerName"), "goal" => Value(e, "assisterName"), _ => "" },
                        Minute = m, ExtraMinute = minute.Groups[2].Success ? minute.Groups[2].Value : null
                    });
                }
            current.HasFinalDetails = status == MatchStatus.Finished && current.HasDetailedEvents;
            current.DetailRefreshFailed = false;
            return current;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    // Archive work has its own context and never takes the live-tab lock.
    public async Task<MatchDto?> GetArchivedStatisticsAsync(MatchDto match, CancellationToken ct)
    {
        if (match.Status != MatchStatus.Finished || !match.SourceMatchId.StartsWith("v3:", StringComparison.Ordinal)
            || !Uri.TryCreate(match.DetailUrl, UriKind.Absolute, out var uri)
            || !IsMatchUrl(uri, match.SourceMatchId[3..])) return null;
        await using var context = await playwright.CreateContextAsync(ct).WaitAsync(ct);
        var page = await context.NewPageAsync().WaitAsync(ct);
        var response = await page.GotoAsync(uri.AbsoluteUri, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 12000 }).WaitAsync(ct);
        if (response is { Ok: false }) return null;
        await page.Locator("h1").WaitForAsync(new() { Timeout = 5000 }).WaitAsync(ct);
        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var loaded) || !IsMatchUrl(loaded, match.SourceMatchId[3..])) return null;
        // Allow the match page to hydrate; do not cache an upcoming/live response as final.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = ParseDetail(await page.EvaluateAsync<string>(DetailScript).WaitAsync(ct), match);
            if (result?.Status == MatchStatus.Finished && (result.HasDetailedEvents || result.Statistics != null))
                return result;
            if (attempt < 2) await Task.Delay(750, ct);
            else if (result?.Status == MatchStatus.Finished) return result;
        }
        return null;
    }

    public async Task<MatchDto?> GetStatisticsAsync(MatchDto match, CancellationToken ct)
    {
        if (!match.SourceMatchId.StartsWith("v3:", StringComparison.Ordinal)
            || !Uri.TryCreate(match.DetailUrl, UriKind.Absolute, out var uri)
            || !IsMatchUrl(uri, match.SourceMatchId[3..])) return null;

        Task<IBrowserContext> contextTask;
        lock (_liveContextGate)
        {
            if (_liveContextTask == null || _liveContextTask.IsFaulted || _liveContextTask.IsCanceled)
                _liveContextTask = playwright.CreateContextAsync();
            contextTask = _liveContextTask;
        }

        var context = await contextTask.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        var openingPage = context.NewPageAsync();
        try
        {
            var page = await openingPage.WaitAsync(ct);
            await page.GotoAsync(uri.AbsoluteUri, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 8000 }).WaitAsync(ct);
            await page.Locator("h1").WaitForAsync(new() { Timeout = 3000 }).WaitAsync(ct);
            if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var loaded) || !IsMatchUrl(loaded, match.SourceMatchId[3..]))
                return null;
            MatchDto? best = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var parsed = ParseDetail(await page.EvaluateAsync<string>(DetailScript).WaitAsync(ct), match);
                if (parsed != null)
                {
                    best = parsed;
                    if (parsed.HasDetailedEvents && parsed.Statistics != null) return parsed;
                }
                if (attempt < 2) await Task.Delay(750, ct);
            }
            if (best == null || (!best.HasDetailedEvents && best.Statistics == null))
                logger.LogWarning("Match page did not expose details for {MatchId}.", match.SourceMatchId);
            return best;
        }
        finally
        {
            // Playwright may still create a page after WaitAsync has been cancelled.
            // Close it before returning the slot to the worker.
            try
            {
                var page = await openingPage;
                await page.CloseAsync();
            }
            catch (PlaywrightException ex)
            {
                logger.LogDebug(ex, "Could not close the statistics tab for {MatchId}.", match.SourceMatchId);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_liveContextTask is not { IsFaulted: false, IsCanceled: false } contextTask)
            return;

        try
        {
            var context = await contextTask;
            await context.DisposeAsync();
        }
        catch (PlaywrightException ex)
        {
            logger.LogDebug(ex, "Could not dispose the live statistics browser context.");
        }
    }

    private static bool IsMatchUrl(Uri uri, string id)
    {
        var path = "/football/match/" + id;
        return uri.Scheme == "https" && uri.Host == "www.varzesh3.ir"
            && (uri.AbsolutePath == path || uri.AbsolutePath.StartsWith(path + "/", StringComparison.Ordinal));
    }

    internal static List<MatchDto> ParseCalendar(string json)
    {
        var rows = JsonSerializer.Deserialize<List<CalendarRow>>(json, Json) ?? throw new InvalidDataException("Invalid Varzesh3 calendar.");
        return ParseCalendarRows(rows);
    }

    private static List<MatchDto> ParseCalendarRows(List<CalendarRow> rows)
    {
        var result = new List<MatchDto>();
        foreach (var row in rows)
        {
            var status = ParseStatus(row.Status, false);
            var time = row.Time;
            if (string.IsNullOrWhiteSpace(time) && (status is MatchStatus.Postponed or MatchStatus.Cancelled))
                time = "00:00"; // date only; the formatter displays the postponed/cancelled state, not a kickoff time
            if (string.IsNullOrWhiteSpace(row.Id) || string.IsNullOrWhiteSpace(row.LeagueId) ||
                string.IsNullOrWhiteSpace(row.Home) || string.IsNullOrWhiteSpace(row.Away) ||
                string.IsNullOrWhiteSpace(row.League) || string.IsNullOrWhiteSpace(row.Url) || !TryStart(row.Date, time, out var start))
                throw new InvalidDataException("Unrecognized Varzesh3 fixture structure.");
            var match = new MatchDto
            {
                SourceMatchId = "v3:" + row.Id,
                SourceCompetitionId = "v3:" + row.LeagueId,
                CompetitionName = Regex.Replace(row.League, @"\s*-\s*هفته\s+.*$", ""),
                CompetitionDisplayOrder = row.Order,
                HomeTeam = row.Home, HomeTeamFa = row.Home,
                AwayTeam = row.Away, AwayTeamFa = row.Away,
                StartUtc = start, Status = status,
                HomeScore = Number(row.HomeScore), AwayScore = Number(row.AwayScore),
                DetailUrl = new Uri(new Uri(LiveScoreUrl), row.Url).AbsoluteUri,
                SourceUrl = LiveScoreUrl
            };
            SetMinute(match, row.Status);
            result.Add(match);
        }
        return result.DistinctBy(m => m.SourceMatchId).ToList();
    }

    internal static MatchDto? ParseDetail(string json, MatchDto previous)
    {
        var row = JsonSerializer.Deserialize<DetailRow>(json, Json);
        if (row == null || string.IsNullOrWhiteSpace(row.Home) || string.IsNullOrWhiteSpace(row.Away))
            return null;
        // The caller verifies the exact source match ID in the loaded URL. Names
        // can differ slightly between the calendar and detail page. Keep calendar names.
        var current = previous.Copy();
        current.Status = ParseStatus(row.Status, row.Live);
        if (current.Status == MatchStatus.Unknown || current.Status == MatchStatus.Upcoming && previous.Status.IsInProgress())
            return null;
        current.HomeScore = Number(row.HomeScore) ?? previous.HomeScore;
        current.AwayScore = Number(row.AwayScore) ?? previous.AwayScore;
        current.Minute = null;
        current.Events = new();
        SetMinute(current, row.Status);
        foreach (var e in row.Events ?? [])
        {
            var minute = Regex.Match(Digits(e.Minute), @"(\d+)(?:\+(\d+))?");
            if (!minute.Success || !int.TryParse(minute.Groups[1].Value, out var m)) continue;
            var type = EventType(e.Type);
            if (type == null || e.Side is not ("home" or "away")) continue;
            current.Events.Add(new MatchEvent
            {
                Type = type, Team = e.Side == "home" ? current.HomeTeam : current.AwayTeam,
                Player = e.Player ?? "", OtherPlayer = e.OtherPlayer ?? "", Minute = m,
                ExtraMinute = minute.Groups[2].Success ? minute.Groups[2].Value : null
            });
        }
        current.HasDetailedEvents = row.HasEvents;
        current.HasFinalDetails = current.Status == MatchStatus.Finished && row.HasEvents;
        current.DetailRefreshFailed = false;
        MatchStatistic? Stat(string name) => row.Stats != null && row.Stats.TryGetValue(name, out var values)
            && values.Length == 2 && Number(values[0]) is int h && Number(values[1]) is int a ? new(h, a) : null;
        var stats = new MatchStatistics(Stat("مالکیت توپ"), Stat("مجموع شوت ها"), Stat("شوت در چارچوب"), Stat("کرنر"));
        current.Statistics = stats.Possession != null || stats.TotalShots != null || stats.ShotsOnTarget != null || stats.Corners != null ? stats : null;
        return current;
    }

    private static bool TryStart(string date, string time, out DateTimeOffset start)
    {
        start = default;
        var d = Regex.Match(Digits(date), @"^(\d{4})/(\d{1,2})/(\d{1,2})$");
        var t = Regex.Match(Digits(time), @"^(\d{1,2}):(\d{2})$");
        if (!d.Success || !t.Success) return false;
        try
        {
            var local = new PersianCalendar().ToDateTime(int.Parse(d.Groups[1].Value), int.Parse(d.Groups[2].Value),
                int.Parse(d.Groups[3].Value), int.Parse(t.Groups[1].Value), int.Parse(t.Groups[2].Value), 0, 0);
            start = TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran"));
            return true;
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    internal static MatchStatus ParseApiStatus(string code, string title, bool live)
    {
        if (code == "7") return MatchStatus.Finished;
        var explicitStatus = ParseStatus(title, false);
        if (explicitStatus is MatchStatus.Finished or MatchStatus.Halftime or MatchStatus.Cancelled or MatchStatus.Postponed)
            return explicitStatus;
        return code switch
        {
            "0" or "1" => MatchStatus.Upcoming,
            "2" => ParseStatus(title, true),
            "4" => MatchStatus.Postponed,
            "5" => MatchStatus.Cancelled,
            _ => ParseStatus(title, live)
        };
    }

    internal static MatchStatus ParseStatus(string? value, bool live)
    {
        var s = Digits(value).Trim();
        if (s.Contains("لغو")) return MatchStatus.Cancelled;
        if (s.Contains("تعویق")) return MatchStatus.Postponed;
        s = s.Replace('\u200c', ' ').Replace('ي', 'ی').Replace('ك', 'ک');
        if (s.Contains("بین دو نیمه") || s.Contains("استراحت") || s.Contains("نیمه اول به پایان") ||
            s.Contains("پایان نیمه اول") || s == "پایان نیمه" || s.Contains("پایان نیمه نخست")) return MatchStatus.Halftime;
        if (s.Contains("پایان نیمه دوم")) return MatchStatus.Finished;
        if (s.Contains("نتیجه نهایی") || s.Contains("پایان")) return MatchStatus.Finished;
        if (s.Contains("ضربات پنالتی")) return MatchStatus.PenaltyShootout;
        if (s.Contains("وقت اضافه")) return MatchStatus.ExtraTime;
        if (live || s.Contains("زنده") || Regex.IsMatch(s, @"^\d+(?:\+\d+)?['′]?$")) return MatchStatus.Live;
        return s.Length == 0 || s.Contains("شروع نشده") || Regex.IsMatch(s, @"^\d{1,2}:\d{2}$")
            ? MatchStatus.Upcoming : MatchStatus.Unknown;
    }

    private static void SetMinute(MatchDto match, string? value)
    {
        if (!match.Status.IsInProgress() || match.Status == MatchStatus.Halftime) return;
        var minute = Regex.Match(Digits(value), @"^\s*(\d+)(?:\+(\d+))?['′]?");
        if (!minute.Success || !int.TryParse(minute.Groups[1].Value, out var m)) return;
        match.Minute = m;
        if (minute.Groups[2].Success)
            match.Events.Add(new MatchEvent { Type = "status", Minute = m, ExtraMinute = minute.Groups[2].Value });
    }

    private static string? EventType(string? type)
    {
        var t = type ?? "";
        if (t.Contains("پنالتی") && (t.Contains("از دست") || t.Contains("خراب"))) return "missedpenalty";
        if (t.Contains("گل")) return "goal";
        if (t.Contains("قرمز")) return "redcard";
        if (t.Contains("زرد")) return "yellowcard";
        if (t.Contains("تعویض")) return "substitution";
        if (t.Contains("VAR", StringComparison.OrdinalIgnoreCase) || t.Contains("بازبینی")) return "var";
        if (t.Contains("مصدوم")) return "injury";
        return null;
    }

    private static int? Number(string? text) => int.TryParse(Digits(text).Replace("%", "").Replace("٪", "").Trim(), out var n) ? n : null;
    private static string Digits(string? value) => string.Concat((value ?? "").Select(c => c switch
    {
        >= '۰' and <= '۹' => (char)('0' + c - '۰'),
        >= '٠' and <= '٩' => (char)('0' + c - '٠'),
        _ => c
    }));

    private sealed record CalendarObservation(string Active, List<CalendarRow> Rows,
        string[] DateHeaders, int SportsMatchCount, bool Empty);
    private sealed record CalendarRow(string Id, string LeagueId, string League, int Order, string Date, string Time,
        string Home, string Away, string HomeScore, string AwayScore, string Status, string Url);
    private sealed record EventRow(string Type, string Side, string Player, string OtherPlayer, string Minute);
    private sealed record DetailRow(string Home, string Away, string HomeScore, string AwayScore, string Status,
        bool Live, bool HasEvents, List<EventRow> Events, Dictionary<string, string[]> Stats);

    private const string CalendarScript = """
        () => {
            const txt = e => e?.textContent?.trim() || '';
            const dateOf = e => txt(e).match(/(?:[0-9۰-۹٠-٩]{4})\/[0-9۰-۹٠-٩]{1,2}\/[0-9۰-۹٠-٩]{1,2}/)?.[0] || '';
            const leagues = [...document.querySelectorAll('a[href*="/football/league/"]')];
            const rows = [...document.querySelectorAll('a[href*="/football/match/"]')].map(a => {
                const row = a.parentElement.parentElement;
                const body = row.parentElement;
                const header = body.previousElementSibling;
                const league = header?.querySelector('a[href*="/football/league/"]');
                let date = '';
                for (let p = row.previousElementSibling; p && !date; p = p.previousElementSibling) {
                    if (!p.querySelector('a[href*="/football/match/"]')) date = dateOf(p);
                }
                date ||= dateOf(header);
                const teams = a.firstElementChild?.children;
                const score = teams?.[1]?.children;
                const status = a.parentElement.firstElementChild;
                return {
                    id: a.getAttribute('href')?.match(/\/football\/match\/(\d+)/)?.[1],
                    leagueId: league?.getAttribute('href')?.match(/\/football\/league\/(\d+)/)?.[1],
                    league: txt(league), order: leagues.indexOf(league), date, time: txt(status?.querySelector('time')),
                    home: txt(teams?.[0]?.querySelector('span')), away: txt(teams?.[2]?.querySelector('span')),
                    homeScore: txt(score?.[0]), awayScore: txt(score?.[2]),
                    status: txt(status?.querySelector('time')?.nextElementSibling) || txt(status?.querySelector('[data-nosnippet]')) || status?.querySelector('img[alt]')?.alt || '', url: a.href
                };
            });
            const active = [...document.querySelectorAll('span[data-active="true"]')]
                .map(txt).find(t => ['دیروز','امروز','فردا'].includes(t)) || '';
            const sportsMatchCount = document.querySelectorAll('a[href*="/match/"]').length;
            const dateHeaders = [...document.querySelectorAll('span')]
                .map(txt).filter(t => /^[0-9۰-۹٠-٩]{4}\/[0-9۰-۹٠-٩]{1,2}\/[0-9۰-۹٠-٩]{1,2}$/.test(t));
            const calendarHeading = [...document.querySelectorAll('h1')].find(e => txt(e) === 'نتایج زنده');
            const board = calendarHeading?.parentElement?.parentElement?.parentElement;
            const empty = !!board && [...board.querySelectorAll('div,span,p')].some(e =>
                !e.children.length && /^(هیچ (بازی|مسابقه)([‌ ]ای)? (وجود ندارد|ثبت نشده است|یافت نشد)|بازی[‌ ]ای وجود ندارد)[.!؟]?$/.test(txt(e)));
            return JSON.stringify({ active, rows, dateHeaders, sportsMatchCount, empty });
        }
        """;

    private const string DetailScript = """
        () => {
            const txt = e => e?.textContent?.trim() || '';
            const heading = name => [...document.querySelectorAll('h2')].find(e => txt(e).includes(name));
            const h = document.querySelector('h1')?.parentElement;
            const host = h?.querySelector('a:has(img[alt="میزبان"])');
            const guest = h?.querySelector('a:has(img[alt="میهمان"])');
            const line = host?.parentElement?.nextElementSibling?.firstElementChild?.children;
            const badge = h?.querySelector('[data-nosnippet]');
            const eventsHead = heading('اتفاقات بازی');
            const eventContainer = eventsHead?.parentElement?.parentElement;
            const events = [];
            const headers = eventContainer?.children[0]?.querySelectorAll('a[href*="/football/team/"]');
            const center = e => { const r = e.getBoundingClientRect(); return r.x + r.width / 2; };
            if (eventContainer && headers?.length === 2) {
                const homeRight = center(headers[0]) > center(headers[1]);
                for (const row of [...eventContainer.children].slice(1)) {
                    const minute = txt(row.children[1]);
                    if (!/[0-9۰-۹٠-٩]/.test(minute)) continue;
                    for (const content of [row.children[0], row.children[2]]) {
                        if (!content) continue;
                        const side = (center(content) > center(row.children[1])) === homeRight ? 'home' : 'away';
                        for (const entry of content.children) {
                            const icon = entry.querySelector('img[alt]');
                            const players = [...entry.querySelectorAll('span')].filter(e => !e.querySelector('span') && /\p{L}/u.test(txt(e)))
                                .map(txt).filter(t => !/^(گل پنالتی|گل به خودی|پنالتی|کارت زرد|کارت قرمز)$/.test(t));
                            if (icon) events.push({ type: icon.alt, side, minute, player: players[0] || '', otherPlayer: players[1] || '' });
                        }
                    }
                }
            }
            const stats = {};
            const statsContainer = heading('آمار بازی')?.parentElement?.parentElement;
            for (const label of ['مالکیت توپ','مجموع شوت ها','شوت در چارچوب','کرنر']) {
                const node = [...(statsContainer?.querySelectorAll(label === 'مالکیت توپ' ? 'span' : 'div') || [])]
                    .find(e => !e.children.length && txt(e) === label);
                if (!node) continue;
                const values = label === 'مالکیت توپ'
                    ? [...(node.parentElement?.nextElementSibling?.children || [])].map(txt)
                    : [...(node.nextElementSibling?.children || [])].filter(e => e.tagName === 'SPAN').map(txt);
                if (values.length === 2) stats[label] = values;
            }
            return JSON.stringify({
                home: txt(host?.querySelector('span')), away: txt(guest?.querySelector('span')),
                homeScore: txt(line?.[0]), awayScore: txt(line?.[2]),
                status: txt(badge) || badge?.querySelector('img')?.alt || '',
                live: badge?.querySelector('img')?.alt === 'زنده',
                hasEvents: !!eventContainer && headers?.length === 2, events, stats
            });
        }
        """;
}
