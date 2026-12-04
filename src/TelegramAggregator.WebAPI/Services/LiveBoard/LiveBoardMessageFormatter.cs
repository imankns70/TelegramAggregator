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

    private const int RichMessageTextLimit = 32_768;
    private const int RichMessageBlockLimit = 500;

    internal static string FormatSourceBoard(IReadOnlyList<MatchDto> matches,
        DateTimeOffset now, DateTimeOffset? lastFetch, int refreshSeconds, IReadOnlySet<int> incompleteDays)
    {
        var date = LiveBoardMatchDay.ToTehran(now).Date;
        var live = matches.Where(m => m.Status.IsInProgress() && !LiveBoardUpdates.IsLiveStatusStale(m, now))
            .OrderBy(m => m.CompetitionDisplayOrder).ThenBy(m => m.StartUtc).ToList();
        var scheduled = matches.Where(m => !m.Status.IsInProgress() || LiveBoardUpdates.IsLiveStatusStale(m, now)).ToList();

        // Prefer full details; if an exceptionally large calendar approaches Telegram's
        // rich-message limits, compact the live statistics before removing any fixture.
        foreach (var (events, stats, highlights, keyEventsOnly, compactGroups, finalMode) in new[]
        {
            (true, true, true, false, false, 2),
            (true, true, true, false, false, 1),
            (true, false, true, false, false, 1),
            (true, false, false, true, false, 1),
            (true, false, false, true, false, 0),
            (false, false, false, false, true, 0)
        })
        {
            var html = Render(events, stats, highlights, keyEventsOnly, compactGroups, finalMode);
            if (Encoding.UTF8.GetByteCount(html) <= RichMessageTextLimit
                && CountRichBlocks(html) <= RichMessageBlockLimit)
                return html;
        }

        // Do not emit extra messages or silently omit matches if even the compact board
        // exceeds Telegram's limits. The worker retains the last valid pinned board.
        throw new InvalidOperationException("The football calendar exceeds Telegram's single rich-message limits.");

        string Render(bool events, bool stats, bool highlights, bool keyEventsOnly, bool compactGroups, int finalMode)
        {
            var html = new StringBuilder();
            var title = live.Count > 0 ? "🟢 <b>بورد زندهٔ فوتبال</b>" : "⚽ <b>فوتبال امروز</b>";
            html.Append($"<p>{title}<br>📅 {DayDate(date)}<br>");
            html.Append($"🔄 هنگام بازی، وضعیت حدود هر {ToPersianNumerals(Math.Max(1, refreshSeconds).ToString())} ثانیه بررسی می‌شود.");
            if (lastFetch is { } time)
                html.Append($"<br>🕒 آخرین به‌روزرسانی {ToPersianNumerals(LiveBoardMatchDay.ToTehran(time).ToString("HH:mm:ss"))}");
            html.AppendLine("</p>");

            if (live.Count > 0)
            {
                html.AppendLine("<p>🟢 <b>بازی‌های زنده</b></p>");
                foreach (var group in live.GroupBy(m => new { m.CompetitionName, m.SourceCompetitionId }))
                {
                    html.AppendLine($"<p>{CompetitionIcon(group.Key.SourceCompetitionId)} <b>{HtmlEncode(group.Key.CompetitionName)}</b></p>");
                    foreach (var match in group)
                        html.AppendLine(FormatMatchDisclosure(match, events, stats, highlights, keyEventsOnly));
                }
            }

            AppendDay(0, "امروز", collapse: true);
            AppendDay(-1, "دیروز", collapse: true);
            AppendDay(1, "فردا", collapse: true);
            return html.ToString().TrimEnd();

            void AppendDay(int offset, string label, bool collapse)
            {
                var day = date.AddDays(offset);
                var dayMatches = scheduled.Where(m => LiveBoardMatchDay.ToTehran(m.StartUtc).Date == day)
                    .OrderBy(m => m.CompetitionDisplayOrder).ThenBy(m => m.CompetitionName)
                    .ThenBy(m => m.StartUtc).ThenBy(m => m.SourceMatchId).ToList();
                var heading = $"📅 بازی‌های {label} · {DayDate(day)}";
                if (collapse)
                    html.AppendLine($"<details><summary>{heading}</summary>");
                else
                    html.AppendLine($"<p><b>{heading}</b></p>");

                if (dayMatches.Count == 0)
                {
                    // Do not show fetch warnings in the public board or confuse failed
                    // refreshes (or live fixtures above) with an actually empty day.
                    if (!incompleteDays.Contains(offset) &&
                        !live.Any(m => LiveBoardMatchDay.ToTehran(m.StartUtc).Date == day))
                        html.AppendLine("<p>بازی‌ای برای این روز ثبت نشده است.</p>");
                    else
                        html.AppendLine("<p>—</p>");
                }
                else
                {
                    foreach (var group in dayMatches.GroupBy(m => new { m.CompetitionName, m.SourceCompetitionId }))
                    {
                        html.AppendLine($"<p>{CompetitionIcon(group.Key.SourceCompetitionId)} <b>{HtmlEncode(group.Key.CompetitionName)}</b></p>");
                        var lines = new List<string>();
                        void FlushLines()
                        {
                            if (lines.Count == 0) return;
                            html.AppendLine("<p>" + string.Join("<br>", lines) + "</p>");
                            lines.Clear();
                        }
                        foreach (var match in group)
                        {
                            if (offset <= 0 && match.Status == MatchStatus.Finished && !compactGroups)
                            {
                                FlushLines();
                                html.AppendLine(FormatMatchDisclosure(match, finalMode > 0, finalMode == 2, false, finalMode == 1));
                            }
                            else
                                lines.Add(FormatMatchLine(match, LiveBoardUpdates.IsLiveStatusStale(match, now)));
                        }
                        FlushLines();
                    }
                }

                if (collapse) html.AppendLine("</details>");
            }
        }
    }

    private static string FormatMatchDisclosure(MatchDto match, bool withEvents, bool withStatistics,
        bool withHighlights, bool keyEventsOnly)
    {
        var summary = FormatMatchLine(match);
        var details = new StringBuilder();
        var home = HtmlEncode(string.IsNullOrWhiteSpace(match.HomeTeam) ? "میزبان" : match.HomeTeam);
        var away = HtmlEncode(string.IsNullOrWhiteSpace(match.AwayTeam) ? "مهمان" : match.AwayTeam);
        if (withHighlights && match.RecentEvents.Count > 0)
            AppendHighlights(details, match, withEvents, keyEventsOnly);
        if (withEvents)
            AppendEvents(details, match, home, keyEventsOnly, withHighlights);
        if (withStatistics && match.Statistics is { } stats)
            AppendStatistics(details, stats, home, away);
        var body = details.ToString().TrimEnd();
        if (body.Length == 0)
            body = !withEvents && !withStatistics ? "جزئیات در نسخهٔ فشرده نمایش داده نمی‌شود." : "جزئیات قابل نمایش هنوز در دسترس نیست.";
        return $"<details><summary>{(match.Status.IsInProgress() ? "⏱️ " : "🏁 ")}{summary}</summary><blockquote>{body.ReplaceLineEndings("\n").Replace("\n", "<br>")}</blockquote></details>";
    }

    private static string DayDate(DateTime localDate) =>
        ToPersianNumerals(localDate.ToString("dddd d MMMM yyyy", CultureInfo.GetCultureInfo("fa-IR")));

    private static int CountRichBlocks(string html) =>
        System.Text.RegularExpressions.Regex.Matches(html, @"<(?:p|blockquote|details|summary)(?:\s|>)").Count;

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

                var name = HtmlEncode(section.Key.CompetitionName);
                text.AppendLine($"\n{section.Key.Icon} <b>{name}</b>");
                var firstMatch = true;
                foreach (var row in section.Take(remaining))
                {
                    if (section.Key.IsLive)
                    {
                        if (!firstMatch)
                        {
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
        var home = HtmlEncode(string.IsNullOrWhiteSpace(match.HomeTeam) ? "میزبان" : match.HomeTeam);
        var away = HtmlEncode(string.IsNullOrWhiteSpace(match.AwayTeam) ? "مهمان" : match.AwayTeam);
        var highlighted = withHighlights && match.RecentEvents.Count > 0;
        var marker = highlighted ? "✨ " : "";
        var text = new StringBuilder($"<blockquote>{RightToLeft}{marker}<b>{home} {FormatScore(match)} {away}</b>");
        text.AppendLine();
        text.AppendLine($"{RightToLeft}⏱️ {FormatTimePart(match)}");

        if (highlighted)
            AppendHighlights(text, match, withEvents, keyEventsOnly);
        if (withEvents)
            AppendEvents(text, match, home, keyEventsOnly, highlighted);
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

    private static string FormatMatchLine(MatchDto match, bool stale = false)
    {
        var home = HtmlEncode(string.IsNullOrWhiteSpace(match.HomeTeam) ? "میزبان" : match.HomeTeam);
        var away = HtmlEncode(string.IsNullOrWhiteSpace(match.AwayTeam) ? "مهمان" : match.AwayTeam);
        var time = stale ? "وضعیت نهایی تأیید نشده" : FormatTimePart(match);
        if (match.Status is MatchStatus.Upcoming or MatchStatus.Postponed or MatchStatus.Cancelled or MatchStatus.Unknown)
            return $"{RightToLeft}<b>{time}</b> · {home} – {away}";

        var score = FormatScore(match);
        return $"{RightToLeft}<b>{time}</b> · {home} <b>{score}</b> {away}";
    }

    private static void AppendHighlights(StringBuilder text, MatchDto match, bool withEvents, bool keyEventsOnly)
    {
        foreach (var e in match.RecentEvents.Where(e => !withEvents || EventMarker(e.Type, keyEventsOnly).Length == 0 || !match.Events.Any(item => item.Type == e.Type && item.Team == e.Team && item.Minute == e.Minute && item.ExtraMinute == e.ExtraMinute && item.Player == e.Player)).OrderBy(e => e.Minute))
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
        var player = string.IsNullOrWhiteSpace(e.Player) ? "" : $" · {HtmlEncode(e.Player)}";
        if (e.Type == "substitution" && !string.IsNullOrWhiteSpace(e.OtherPlayer))
            player += $" ↑ ورود / ↓ خروج: {HtmlEncode(e.OtherPlayer)}";
        if (e.Type == "goal" && !string.IsNullOrWhiteSpace(e.OtherPlayer))
            player += $" (پاس گل: {HtmlEncode(e.OtherPlayer)})";
        var minute = e.Minute > 0 ? $" · {ToPersianNumerals(e.DisplayMinute)}′" : "";
        var label = isNew ? $"<b>تازه · {description}{team}</b>" : description + team;
        text.AppendLine($"{RightToLeft}{icon} {label}{player}{minute}");
    }

    private static void AppendEvents(StringBuilder text, MatchDto match, string home, bool keyEventsOnly, bool highlighted)
    {
        var teams = match.Events
            .Where(e => EventMarker(e.Type, keyEventsOnly).Length > 0)
            .GroupBy(e => EventTeam(e.Team, match))
            .OrderByDescending(team => string.Equals(team.Key, home, StringComparison.Ordinal));
        foreach (var team in teams)
        {
            text.AppendLine($"{RightToLeft}<b>{team.Key}</b>");
            foreach (var e in team.OrderBy(e => e.Minute).ThenBy(e => int.TryParse(e.ExtraMinute, out var extra) ? extra : 0))
            {
                var player = HtmlEncode(e.Player);
                var other = HtmlEncode(e.OtherPlayer);
                var description = e.Type switch
                {
                    "goal" => "گل" + (player.Length > 0 ? $" · {player}" : "") + (other.Length > 0 ? $" (پاس گل: {other})" : ""),
                    "substitution" => "تعویض" + (player.Length > 0 ? $" · ↑ {player}" : "") + (other.Length > 0 ? $" / ↓ {other}" : ""),
                    "redcard" => "اخراج" + (player.Length > 0 ? $" · {player}" : ""),
                    "yellowcard" => "کارت زرد" + (player.Length > 0 ? $" · {player}" : ""),
                    _ => player
                };
                var fresh = highlighted && match.RecentEvents.Any(recent => recent.Type == e.Type && recent.Team == e.Team
                    && recent.Minute == e.Minute && recent.ExtraMinute == e.ExtraMinute && recent.Player == e.Player);
                text.AppendLine($"{RightToLeft}{(fresh ? "✨ " : "")}{EventMarker(e.Type, keyEventsOnly)} {ToPersianNumerals(e.DisplayMinute)}′ {description}".TrimEnd());
            }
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
        Add("شوت در چارچوب", statistics.ShotsOnTarget);
        Add("کرنر", statistics.Corners);
        if (parts.Count > 0)
        {
            text.AppendLine($"{RightToLeft}📊 <b>آمار بازی</b>");
            text.AppendLine($"{RightToLeft}{home} | {away}");
            foreach (var part in parts) text.AppendLine(part);
        }

        void Add(string label, MatchStatistic? value, string unit = "")
        {
            if (value is { } stat)
                parts.Add($"{RightToLeft}{label}: {ToPersianNumerals($"{stat.Home}{unit} | {stat.Away}{unit}")}");
        }
    }

    private static string EventTeam(string team, MatchDto match)
    {
        if (string.Equals(team, match.HomeTeam, StringComparison.OrdinalIgnoreCase))
            return HtmlEncode(string.IsNullOrWhiteSpace(match.HomeTeam) ? "میزبان" : match.HomeTeam);
        if (string.Equals(team, match.AwayTeam, StringComparison.OrdinalIgnoreCase))
            return HtmlEncode(string.IsNullOrWhiteSpace(match.AwayTeam) ? "مهمان" : match.AwayTeam);
        return HtmlEncode(string.IsNullOrWhiteSpace(team) ? "تیم نامشخص" : team);
    }

    private static string FormatTimePart(MatchDto match) => match.Status switch
    {
        MatchStatus.Live => FormatLiveMinute(match),
        MatchStatus.Halftime => "پایان نیمه اول · بین دو نیمه",
        MatchStatus.ExtraTime => "وقت اضافه",
        MatchStatus.PenaltyShootout => "ضربات پنالتی",
        MatchStatus.Finished => "پایان بازی",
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

    private static string HtmlEncode(string text) => (text ?? "")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
