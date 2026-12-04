using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using TelegramAggregator.WebAPI.Models.LiveBoard;

namespace TelegramAggregator.WebAPI.Services.LiveBoard;

public interface IVarzesh3LiveBoardService
{
    Task<List<MatchDto>> GetDayAsync(int offset, CancellationToken ct);
    Task<MatchDto?> GetDetailAsync(MatchDto match, CancellationToken ct);
}

public sealed class Varzesh3LiveBoardService(IPlaywrightService playwright) : IVarzesh3LiveBoardService
{
    private const string LiveScoreUrl = "https://www.varzesh3.ir/livescore";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<List<MatchDto>> GetDayAsync(int offset, CancellationToken ct)
    {
        var label = offset switch { -1 => "دیروز", 0 => "امروز", 1 => "فردا", _ => throw new ArgumentOutOfRangeException(nameof(offset)) };
        var requested = DateOnly.FromDateTime(LiveBoardMatchDay.ToTehran(DateTimeOffset.UtcNow).Date.AddDays(offset));
        await using var context = await playwright.CreateContextAsync(ct);
        var page = await context.NewPageAsync();
        await page.GotoAsync(LiveScoreUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15000 }).WaitAsync(ct);

        // Restrict selection to the actual calendar control, not a news title or other text.
        var tab = page.Locator($"span[data-active]:text-is(\"{label}\")");
        await tab.WaitForAsync(new() { Timeout = 10000 }).WaitAsync(ct);
        // Next.js serves the initial page before the date control is hydrated. If the
        // click has no effect, wait for the active attribute and retry once.
        for (var attempt = 0; attempt < 2 && await tab.GetAttributeAsync("data-active").WaitAsync(ct) != "true"; attempt++)
        {
            await tab.ClickAsync(new() { Timeout = 5000 }).WaitAsync(ct);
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
                if (TryReadSelectedDay(json, label, requested, out var matches, out var signature))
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

    internal static bool TryReadSelectedDay(string json, string label, DateOnly requested,
        out List<MatchDto> matches, out string signature)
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
            if (!TryStart(row.Date, "00:00", out var utc)) return false;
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
            && !(observation.Empty && observation.SportsMatchCount == 0 && observation.Rows.Count == 0))
            return false;
        try
        {
            matches = ParseCalendarRows(sameDay);
        }
        catch (InvalidDataException)
        {
            return false; // a partially rendered fixture must not replace the cache
        }
        signature = $"{observation.SportsMatchCount}:" + string.Join("|", matches
            .Select(m => $"{m.SourceMatchId}:{m.StartUtc:O}"));
        return true;
    }

    public async Task<MatchDto?> GetDetailAsync(MatchDto match, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(match.DetailUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || uri.Host != "www.varzesh3.ir"
            || !uri.AbsolutePath.StartsWith("/football/match/", StringComparison.Ordinal))
            return null;

        await using var context = await playwright.CreateContextAsync(ct);
        var page = await context.NewPageAsync();
        await page.GotoAsync(uri.AbsoluteUri, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 10000 }).WaitAsync(ct);
        await page.Locator("h1").WaitForAsync(new() { Timeout = 5000 }).WaitAsync(ct);
        var json = await page.EvaluateAsync<string>(DetailScript).WaitAsync(ct);
        return ParseDetail(json, match);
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
        if (row == null || string.IsNullOrWhiteSpace(row.Home) || string.IsNullOrWhiteSpace(row.Away)
            || row.Home != previous.HomeTeam || row.Away != previous.AwayTeam)
            return null;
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

    internal static MatchStatus ParseStatus(string? value, bool live)
    {
        var s = Digits(value).Trim();
        if (s.Contains("لغو")) return MatchStatus.Cancelled;
        if (s.Contains("تعویق")) return MatchStatus.Postponed;
        if (s.Contains("بین دو نیمه") || s.Contains("استراحت") || s.Contains("نیمه اول به پایان") || s.Contains("پایان نیمه")) return MatchStatus.Halftime;
        if (s.Contains("نتیجه نهایی") || s.Contains("پایان")) return MatchStatus.Finished;
        if (s.Contains("ضربات پنالتی")) return MatchStatus.PenaltyShootout;
        if (s.Contains("وقت اضافه")) return MatchStatus.ExtraTime;
        if (live || s.Contains("زنده") || Regex.IsMatch(s, @"^\d+(?:\+\d+)?['′]?$")) return MatchStatus.Live;
        return s.Length == 0 || s.Contains("شروع نشده") || Regex.IsMatch(s, @"^\d{1,2}:\d{2}$")
            ? MatchStatus.Upcoming : MatchStatus.Unknown;
    }

    private static void SetMinute(MatchDto match, string? value)
    {
        if (!match.Status.IsInProgress()) return;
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
                    status: txt(status?.querySelector('time')?.nextElementSibling), url: a.href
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
                    const content = row.children[2];
                    if (!content) continue;
                    const side = (center(content) > center(row.children[1])) === homeRight ? 'home' : 'away';
                    for (const entry of content.children) {
                        const icon = entry.querySelector('img[alt]');
                        const players = [...entry.querySelectorAll('span')].filter(e => !e.querySelector('span') && /\p{L}/u.test(txt(e))).map(txt);
                        if (icon) events.push({ type: icon.alt, side, minute, player: players[0] || '', otherPlayer: players[1] || '' });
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
