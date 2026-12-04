using System.Globalization;
using System.Text;
using TelegramAggregator.WebAPI.Models.LiveBoard;

namespace TelegramAggregator.WebAPI.Services.LiveBoard;

public interface ILiveBoardMessageFormatter
{
    string Format(List<MatchDto> matches, DateTimeOffset? lastFetch,
        int liveRefreshSeconds = LiveBoardSettings.DefaultLiveRefreshSeconds, DateTimeOffset? boardTime = null,
        string? yesterday = null, bool refreshIncomplete = false);
}

public class LiveBoardMessageFormatter : ILiveBoardMessageFormatter
{
    private const int MessageLimit = 4096;
    private const string RightToLeft = "\u200F";
    private const string LiveMatchSeparator = "━━━━━━━━━━━━";

    public string Format(List<MatchDto> matches, DateTimeOffset? lastFetch,
        int liveRefreshSeconds = LiveBoardSettings.DefaultLiveRefreshSeconds, DateTimeOffset? boardTime = null,
        string? yesterday = null, bool refreshIncomplete = false)
    {
        var hasLiveMatches = matches.Any(match => match.Status.IsInProgress());
        var heading = new StringBuilder(FormatHeading(boardTime ?? DateTimeOffset.UtcNow, liveRefreshSeconds, hasLiveMatches));
        heading.AppendLine();
        if (lastFetch is { } fetchedAt)
            heading.AppendLine($"🕒 آخرین به‌روزرسانی {FormatClock(fetchedAt)}");

        if (refreshIncomplete)
            heading.AppendLine(matches.Count == 0
                ? "\nبه‌روزرسانی بازی‌های امروز فعلاً ممکن نیست."
                : "\nاطلاعات بعضی بازی‌ها ممکن است به‌روز نباشد.");

        if (matches.Count == 0 && !refreshIncomplete)
            heading.AppendLine("\nفعلاً بازی‌ای برای امروز در دسترس نیست.");

        var suffix = yesterday == null ? "" : $"\n\n<blockquote expandable>{yesterday}</blockquote>";
        var today = RenderBoard(heading.ToString(), matches, MessageLimit - suffix.Length, showLiveDetails: true);
        return today + suffix;
    }

    internal sealed record BoardPage(int DayOffset, string Content);

    // Every match is rendered somewhere, even on days when Telegram's message limit is exceeded.
    internal static List<BoardPage> FormatSourcePages(IReadOnlyList<MatchDto> matches,
        DateTimeOffset now, DateTimeOffset? lastFetch, int refreshSeconds, IReadOnlySet<int> incompleteDays)
    {
        var pages = new List<BoardPage>();
        var today = LiveBoardMatchDay.GetCalendarUtcBounds(now).Start;
        foreach (var offset in new[] { 0, -1, 1 })
        {
            var date = LiveBoardMatchDay.ToTehran(today).Date.AddDays(offset);
            var label = offset switch { -1 => "دیروز", 1 => "فردا", _ => "امروز" };
            var dayMatches = matches.Where(m => LiveBoardMatchDay.ToTehran(m.StartUtc).Date == date)
                .OrderByDescending(m => m.Status.IsInProgress())
                .ThenBy(m => m.CompetitionDisplayOrder).ThenBy(m => m.CompetitionName)
                .ThenBy(m => m.StartUtc).ThenBy(m => m.SourceMatchId).ToList();
            var title = offset == 0 && dayMatches.Any(m => m.Status.IsInProgress())
                ? "🟢 <b>بورد زندهٔ فوتبال</b>" : $"⚽ <b>بازی‌های {label}</b>";
            var heading = $"{title} · ورزش سه\n📅 {ToPersianNumerals(date.ToString("dddd d MMMM yyyy", CultureInfo.GetCultureInfo("fa-IR")))}";
            if (offset == 0)
                heading += $"\n🔄 هنگام بازی، وضعیت حدود هر {ToPersianNumerals(Math.Max(1, refreshSeconds).ToString())} ثانیه بررسی می‌شود.";
            if (offset == 0 && lastFetch is { } time)
                heading += $"\n🕒 آخرین به‌روزرسانی {FormatClock(time)}";
            if (incompleteDays.Contains(offset))
                heading += "\n⚠️ اطلاعات این روز ممکن است به‌روز نباشد.";
            if (dayMatches.Count == 0)
                heading += incompleteDays.Contains(offset) ? "\nاطلاعات قابل تأیید در دسترس نیست." : "\nبازی‌ای برای این روز ثبت نشده است.";
            var chunks = new List<List<MatchDto>>();
            if (dayMatches.Count == 0) chunks.Add([]);
            else
            {
                foreach (var batch in dayMatches.Where(m => m.Status.IsInProgress()).Chunk(3)) Split(batch.ToList());
                foreach (var batch in dayMatches.Where(m => !m.Status.IsInProgress()).Chunk(20)) Split(batch.ToList());
            }
            for (var i = 0; i < chunks.Count; i++)
            {
                var chunkHeading = heading + $"\nصفحه {ToPersianNumerals((i + 1).ToString())} از {ToPersianNumerals(chunks.Count.ToString())}\n";
                pages.Add(new BoardPage(offset, RenderBoard(chunkHeading, chunks[i], 3400,
                    showLiveDetails: true, dayLabel: label)));
            }

            void Split(List<MatchDto> chunk)
            {
                var text = RenderBoard(heading + "\nصفحه ۰۰۰ از ۰۰۰\n", chunk, 3400,
                    showLiveDetails: true, dayLabel: label);
                if (chunk.Count > 1 && text.Contains("بازی دیگر در این پیام جا نشد."))
                {
                    var middle = chunk.Count / 2;
                    Split(chunk.Take(middle).ToList());
                    Split(chunk.Skip(middle).ToList());
                }
                else chunks.Add(chunk);
            }
        }
        return pages;
    }

    internal static string FormatYesterday(DateTimeOffset day, List<MatchDto> matches, bool refreshIncomplete = false)
    {
        var heading = new StringBuilder($"🗓️ <b>بازی‌های دیروز</b>\n{FormatDate(day)}\n");
        if (refreshIncomplete)
            heading.AppendLine(matches.Count == 0
                ? "به‌روزرسانی بازی‌های دیروز فعلاً ممکن نیست."
                : "اطلاعات بعضی بازی‌های دیروز ممکن است کامل نباشد.");
        else if (matches.Count == 0)
            heading.AppendLine("فعلاً بازی‌ای برای دیروز در دسترس نیست.");

        return RenderBoard(heading.ToString(), matches, 1750);
    }

    private static string RenderBoard(string heading, List<MatchDto> matches, int messageLimit,
        bool showLiveDetails = false, string dayLabel = "امروز")
    {
        var sections = matches.OrderByDescending(match => showLiveDetails && match.Status.IsInProgress())
            .ThenBy(match => match.CompetitionDisplayOrder)
            .ThenBy(match => match.CompetitionName, StringComparer.Ordinal)
            .ThenBy(match => match.StartUtc)
            .ThenBy(match => match.SourceMatchId, StringComparer.Ordinal)
            .Select(match => (Icon: CompetitionIcon(match.SourceCompetitionId), Match: match))
            .GroupBy(row => (IsLive: showLiveDetails && row.Match.Status.IsInProgress(), row.Match.CompetitionName, row.Icon))
            .ToList();

        var full = Render(matches.Count, withEvents: true, withStatistics: true);
        if (full.Length <= messageLimit)
            return full;

        var eventsOnly = Render(matches.Count, withEvents: true);
        if (eventsOnly.Length <= messageLimit)
            return eventsOnly;

        var keyEvents = Render(matches.Count, withEvents: true, keyEventsOnly: true);
        if (keyEvents.Length <= messageLimit)
            return keyEvents;

        var compact = Render(matches.Count, withEvents: false);
        if (compact.Length <= messageLimit)
            return compact;

        var scoresOnly = Render(matches.Count, withEvents: false, withHighlights: false);
        if (scoresOnly.Length <= messageLimit)
            return scoresOnly;

        var minimum = 0;
        var maximum = matches.Count - 1;
        while (minimum < maximum)
        {
            var middle = minimum + (maximum - minimum + 1) / 2;
            if (Render(middle, withEvents: false, withHighlights: false).Length <= messageLimit)
                minimum = middle;
            else
                maximum = middle - 1;
        }

        return Render(minimum, withEvents: false, withHighlights: false);

        string Render(int limit, bool withEvents, bool withStatistics = false, bool withHighlights = true,
            bool keyEventsOnly = false)
        {
            var text = new StringBuilder(heading);
            var remaining = limit;
            bool? liveSection = null;
            foreach (var section in sections)
            {
                if (remaining == 0)
                    break;

                if (showLiveDetails && liveSection != section.Key.IsLive)
                {
                    liveSection = section.Key.IsLive;
                    text.AppendLine(section.Key.IsLive ? "\n🟢 <b>بازی‌های زنده</b>" : $"\n📅 <b>برنامهٔ بازی‌های {dayLabel}</b>");
                }

                var name = HtmlEncode(PersianTeamNames.Translate(section.Key.CompetitionName));
                text.AppendLine($"\n{section.Key.Icon} <b>{name}</b>");
                var firstMatch = true;
                foreach (var row in section.Take(remaining))
                {
                    if (section.Key.IsLive)
                    {
                        if (!firstMatch)
                        {
                            text.AppendLine();
                            text.AppendLine(LiveMatchSeparator);
                            text.AppendLine();
                        }
                        text.AppendLine(FormatLiveMatch(row.Match, withEvents, withStatistics, withHighlights, keyEventsOnly));
                    }
                    else
                    {
                        text.AppendLine(FormatMatchLine(row.Match));
                    }

                    firstMatch = false;
                    remaining--;
                }
            }

            if (limit < matches.Count)
                text.AppendLine($"\nو {ToPersianNumerals((matches.Count - limit).ToString())} بازی دیگر در این پیام جا نشد.");

            return text.ToString().TrimEnd();
        }
    }

    private static string FormatLiveMatch(MatchDto match, bool withEvents, bool withStatistics,
        bool withHighlights, bool keyEventsOnly)
    {
        var home = TeamName(match.HomeTeam, match.HomeTeamFa, "میزبان");
        var away = TeamName(match.AwayTeam, match.AwayTeamFa, "مهمان");
        var highlighted = withHighlights && match.RecentEvents.Count > 0;
        var marker = highlighted ? "✨ " : "";
        var text = new StringBuilder($"<blockquote>{RightToLeft}{marker}<b>{home} {FormatScore(match)} {away}</b>");
        text.AppendLine();
        text.AppendLine($"{RightToLeft}🔴 {FormatTimePart(match)}");

        if (highlighted)
            AppendHighlights(text, match);
        if (withEvents)
            AppendEvents(text, match, home, keyEventsOnly);
        if (withStatistics && match.Statistics is { } statistics)
            AppendStatistics(text, statistics, home, away);

        return text.ToString().TrimEnd() + "</blockquote>";
    }

    internal static string FormatHeading(DateTimeOffset boardTime, int liveRefreshSeconds, bool isLive = false)
    {
        var interval = ToPersianNumerals(Math.Max(1, liveRefreshSeconds).ToString());
        var title = isLive ? "🟢 <b>بورد زندهٔ فوتبال</b>" : "⚽ <b>فوتبال امروز</b>";
        return $"{title}\n📅 {FormatDate(boardTime)}\n" +
            $"🔄 هنگام بازی، وضعیت مسابقه‌ها حدود هر {interval} ثانیه بررسی می‌شود.";
    }

    private static string FormatDate(DateTimeOffset time) =>
        ToPersianNumerals(LiveBoardMatchDay.ToTehran(LiveBoardMatchDay.GetUtcBounds(time).Start)
            .ToString("dddd d MMMM yyyy", CultureInfo.GetCultureInfo("fa-IR")));

    private static string FormatMatchLine(MatchDto match)
    {
        var home = TeamName(match.HomeTeam, match.HomeTeamFa, "میزبان");
        var away = TeamName(match.AwayTeam, match.AwayTeamFa, "مهمان");
        var time = FormatTimePart(match);
        if (match.Status is MatchStatus.Upcoming or MatchStatus.Postponed or MatchStatus.Cancelled or MatchStatus.Unknown)
            return $"{RightToLeft}<b>{time}</b> · {home} – {away}";

        var score = FormatScore(match);
        return $"{RightToLeft}<b>{time}</b> · {home} <b>{score}</b> {away}";
    }

    private static void AppendHighlights(StringBuilder text, MatchDto match)
    {
        foreach (var e in match.RecentEvents.OrderBy(e => e.Minute))
            AppendEvent(text, match, e, isNew: true);
    }

    private static void AppendEvent(StringBuilder text, MatchDto match, MatchEvent e, bool isNew = false)
    {
        var (icon, description) = e.Type switch
        {
            "goal" => ("⚽", "گل"),
            "redcard" => ("🟥", "اخراج"),
            "yellowcard" => ("🟨", "کارت زرد"),
            "substitution" => ("🔁", "تعویض"),
            "var" => ("📺", "بازبینی ویدئویی"),
            "missedpenalty" => ("❌", "پنالتی از دست رفت"),
            "shootoutgoal" => ("⚽", "پنالتی گل شد"),
            "injury" => ("🩹", "مصدومیت"),
            "score" => ("📣", "نتیجه تغییر کرد"),
            "phase" => ("⏱", match.Status == MatchStatus.Live ? "بازی در جریان است" : FormatTimePart(match)),
            _ => ("📣", "رویداد بازی")
        };
        var team = string.IsNullOrWhiteSpace(e.Team) ? "" : $" {EventTeam(e.Team, match)}";
        var player = string.IsNullOrWhiteSpace(e.Player) ? "" : $" · {HtmlEncode(PersianTeamNames.Translate(e.Player))}";
        if (e.Type == "substitution" && !string.IsNullOrWhiteSpace(e.OtherPlayer))
            player += $" به‌جای {HtmlEncode(PersianTeamNames.Translate(e.OtherPlayer))}";
        var minute = e.Minute > 0 ? $" · {ToPersianNumerals(e.DisplayMinute)}′" : "";
        var label = isNew ? $"<b>تازه · {description}{team}</b>" : description + team;
        text.AppendLine($"{RightToLeft}{icon} {label}{player}{minute}");
    }

    private static void AppendEvents(StringBuilder text, MatchDto match, string home, bool keyEventsOnly)
    {
        var teams = match.Events
            .Select(e => (Event: e, Marker: EventMarker(e.Type, keyEventsOnly)))
            .Where(item => item.Marker.Length > 0)
            .GroupBy(item => EventTeam(item.Event.Team, match))
            .OrderByDescending(team => string.Equals(team.Key, home, StringComparison.Ordinal));
        foreach (var team in teams)
        {
            var events = team.GroupBy(item => item.Marker).Select(group =>
                $"{group.Key} {string.Join("، ", group.OrderBy(item => item.Event.Minute)
                    .Select(item => ToPersianNumerals(item.Event.DisplayMinute) + "′"))}");
            text.AppendLine($"{RightToLeft}<b>{team.Key}</b> · {string.Join(" · ", events)}");
        }
    }

    private static string EventMarker(string type, bool keyEventsOnly) => type switch
    {
        "goal" => "⚽",
        "redcard" => "🟥",
        _ when keyEventsOnly => "",
        "yellowcard" => "🟨",
        "substitution" => "🔄",
        "var" => "📺",
        "missedpenalty" => "❌ پنالتی از دست رفت",
        "shootoutgoal" => "⚽ پنالتی گل شد",
        "injury" => "🩹",
        _ => ""
    };

    private static void AppendStatistics(StringBuilder text, MatchStatistics statistics, string home, string away)
    {
        var parts = new List<string>();
        Add("مالکیت توپ", statistics.Possession, "٪");
        Add("شوت", statistics.TotalShots);
        if (statistics.ShotsOnTarget is { } shots)
            parts.Add($"شوت در چارچوب · {home} {ToPersianNumerals(shots.Home.ToString())}، " +
                $"{away} {ToPersianNumerals(shots.Away.ToString())}");
        Add("کرنر", statistics.Corners);
        if (parts.Count > 0)
            text.AppendLine($"{RightToLeft}📊 {string.Join(" · ", parts)}");

        void Add(string label, MatchStatistic? value, string unit = "")
        {
            if (value is { } stat)
                parts.Add($"{label} {ToPersianNumerals($"{stat.Home}{unit}–{stat.Away}{unit}")}");
        }
    }

    private static string EventTeam(string team, MatchDto match)
    {
        if (string.Equals(team, match.HomeTeam, StringComparison.OrdinalIgnoreCase))
            return TeamName(match.HomeTeam, match.HomeTeamFa, "میزبان");
        if (string.Equals(team, match.AwayTeam, StringComparison.OrdinalIgnoreCase))
            return TeamName(match.AwayTeam, match.AwayTeamFa, "مهمان");
        return TeamName(team, "", "تیم نامشخص");
    }

    private static string TeamName(string original, string persian, string fallback)
    {
        var name = string.IsNullOrWhiteSpace(original) ? fallback : original;
        return HtmlEncode(PersianTeamNames.TranslateTeam(name, persian));
    }

    private static string FormatTimePart(MatchDto match) => match.Status switch
    {
        MatchStatus.Live => FormatLiveMinute(match),
        MatchStatus.Halftime => "بین دو نیمه",
        MatchStatus.ExtraTime => "وقت اضافه",
        MatchStatus.PenaltyShootout => "ضربات پنالتی",
        MatchStatus.Finished => "پایان",
        MatchStatus.Postponed => "به تعویق افتاده",
        MatchStatus.Cancelled => "لغو شده",
        MatchStatus.Upcoming => FormatClock(match.StartUtc),
        _ => "وضعیت نامشخص"
    };

    private static string FormatClock(DateTimeOffset utc) =>
        ToPersianNumerals(LiveBoardMatchDay.ToTehran(utc).ToString("HH:mm"));

    private static string FormatLiveMinute(MatchDto match)
    {
        if (match.Minute is not int minute)
            return "در جریان";

        var extra = match.Events.FirstOrDefault(e => e.Type == "status")?.ExtraMinute;
        var displayedMinute = string.IsNullOrWhiteSpace(extra) ? minute.ToString() : $"{minute}+{extra}";
        return $"دقیقهٔ {ToPersianNumerals(displayedMinute)}";
    }

    private static string FormatScore(MatchDto match)
    {
        if (match.HomeScore is not int home || match.AwayScore is not int away)
            return "–";

        var score = $"{home}–{away}";
        if (match.HomeScoreEt is int homeEt && match.AwayScoreEt is int awayEt)
            score += $" ({homeEt}–{awayEt})";
        if (match.HomeScorePen is int homePen && match.AwayScorePen is int awayPen)
            score += $" (پنالتی {homePen}–{awayPen})";
        return ToPersianNumerals(score);
    }

    private static string CompetitionIcon(string id) => id switch
    {
        "v3:6" or "523" => "🇮🇷",
        "v3:3" => "🇬🇧",
        "v3:2" => "🇪🇸",
        "v3:4" => "🇮🇹",
        "v3:1" => "🇩🇪",
        "v3:5" => "🇫🇷",
        "47" or "132" or "133" => "🇬🇧",
        "87" or "138" => "🇪🇸",
        "55" or "141" => "🇮🇹",
        "54" or "209" => "🇩🇪",
        "53" or "134" => "🇫🇷",
        "77" or "114" => "🌍",
        _ => "🏆"
    };

    private static string ToPersianNumerals(string text) =>
        string.Concat(text.Select(c => c switch
        {
            >= '0' and <= '9' => (char)('۰' + c - '0'),
            >= '٠' and <= '٩' => (char)('۰' + c - '٠'),
            _ => c
        }));

    private static string HtmlEncode(string text) => ToPersianNumerals(text)
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
