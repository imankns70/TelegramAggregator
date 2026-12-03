using TelegramAggregator.WebAPI.Models.Entities;
using System.Text.RegularExpressions;

namespace TelegramAggregator.WebAPI.Infrastructure;

/// <summary>
/// Analyzes content signals used as soft penalties in the stored score.
/// </summary>
public static class NewsRanker
{
    public sealed record Result(int Total, int Impact, int Novelty, int Reach,
        int Timeliness, int Detail, string EventType, bool Unconfirmed,
        bool NearDuplicate, bool LowValue);

    public static Result Score(News news, IReadOnlyList<News> recentlySent, DateTimeOffset now)
    {
        var title = news.Title ?? "";
        var text = $"{title} {news.ShortDescription}".ToLowerInvariant();
        var unconfirmed = HasAny(text, "شایعه", "احتمال", "گمانه", "گفته می‌شود", "گفته می شود", "در آستانه",
            "تأیید نشده", "تایید نشده", "تأیید نکرد", "تایید نکرد", "رسمی نشده", "غیررسمی", "تکذیب");
        var denied = HasAny(text, "تأیید نشده", "تایید نشده", "تأیید نکرد", "تایید نکرد",
            "رسمی نشده", "غیررسمی", "تکذیب");
        var confirmed = !denied && (HasAny(text, "رسمی", "قرارداد امضا", "قراردادش را امضا", "پیوست")
            || Regex.IsMatch(text, @"(?:باشگاه|فدراسیون)[^.؟!\n]{0,80}(?:اعلام کرد|تایید کرد|تأیید کرد)"));

        var (eventType, impact) = Classify(title.ToLowerInvariant(), confirmed, unconfirmed);
        var reach = HasAny(text, "جام جهانی", "لیگ قهرمانان", "تیم ملی", "فینال", "دربی") ? 15
            : HasAny(text, "لیگ برتر", "جام حذفی", "نیمه‌نهایی", "نیمه نهایی") ? 11 : 8;

        var age = now - news.PubDate;
        var timeliness = age <= TimeSpan.FromMinutes(15) ? 15
            : age <= TimeSpan.FromMinutes(45) ? 12
            : age <= TimeSpan.FromHours(2) ? 8
            : age <= TimeSpan.FromHours(6) ? 5 : 2;

        var details = !string.IsNullOrWhiteSpace(news.ShortDescription) && news.ShortDescription.Length >= 80 ? 15
            : !string.IsNullOrWhiteSpace(news.ShortDescription) ? 10 : 4;

        var novelty = 20;
        var nearDuplicate = false;
        var comparisonTitle = title.Length > 160 ? title[..160] : title;
        foreach (var previous in recentlySent)
        {
            if (previous.Id == news.Id || string.IsNullOrWhiteSpace(previous.Title))
                continue;
            var oldTitle = previous.Title.Length > 160 ? previous.Title[..160] : previous.Title;
            var similarity = TitleSimilarity(comparisonTitle, oldTitle);
            var oldText = $"{previous.Title} {previous.ShortDescription}".ToLowerInvariant();
            var newlyConfirmed = confirmed && HasAny(oldText, "شایعه", "احتمال", "گمانه", "در آستانه")
                && !HasAny(oldText, "رسمی", "قرارداد امضا", "پیوست");
            if (similarity >= 0.85)
            {
                novelty = Math.Min(novelty, newlyConfirmed ? 16 : 0);
                nearDuplicate |= !newlyConfirmed;
            }
            else if (similarity >= 0.70)
            {
                novelty = Math.Min(novelty, newlyConfirmed ? 18 : 8);
                nearDuplicate |= !newlyConfirmed;
            }
        }

        var total = impact + novelty + reach + timeliness + details;
        if (novelty == 0)
            total = Math.Min(total, 25);
        else if (novelty == 8)
            total = Math.Min(total, 55);
        if (unconfirmed && !confirmed)
            total = Math.Min(total, 45);
        var speculativeHeadline = (eventType == "Injury" || eventType == "Transfer"
            || eventType == "MajorChampionship") && title.Contains('؟');
        var blockedTransfer = eventType == "Transfer"
            && HasAny(title, "مانع", "مخالف", "در خطر", "منتفی");
        var personalLife = HasAny(title, "مسلمان شد", "مسلمان شدن", "ازدواج کرد", "زندگی شخصی", "همسرش", "پسرش");
        var outsideSports = HasAny(text, "وزارت امور خارجه", "وزیر خزانه داری", "وزیر خزانه‌داری",
            "پروجکت ورشو", "دارت جهان");
        if (speculativeHeadline)
            total = Math.Min(total, 45);
        if (blockedTransfer)
            total = Math.Min(total, 45);
        if (personalLife)
            total = Math.Min(total, 35);
        if (outsideSports)
            total = Math.Min(total, 5);
        return new Result(total, impact, novelty, reach, timeliness, details, eventType,
            unconfirmed && !confirmed, nearDuplicate,
            speculativeHeadline || blockedTransfer || personalLife || outsideSports);
    }

    private static (string EventType, int Impact) Classify(string title, bool confirmed, bool unconfirmed)
    {
        if (NewsEligibility.IsMajorOtherSportEvent(title))
            return ("MajorChampionship", 35);
        if (HasAny(title, "محروم شد", "جریمه شد", "رأی کمیته", "رای کمیته",
                "شکایت", "حکم یوفا", "کنار رفتند"))
            return ("Ruling", 29);
        if (HasAny(title, "مصدوم شد", "مصدومیت", "جراحی", "از دست داد", "دور از میادین"))
            return ("Injury", HasAny(title, "جدی نیست", "آسیبی ندید", "نگران نیست") ? 14 : confirmed ? 30 : 24);
        if (HasAny(title, "برکنار شد", "استعفا داد", "سرمربی جدید", "سرمربی شد", "جانشین سرمربی"))
            return ("Coach", confirmed ? 28 : 23);
        if (HasAny(title, "پیوست", "قرارداد", "انتقال", "مذاکره", "تمدید کرد")
            || (title.Contains("جذب") && HasAny(title, "بازیکن", "مهاجم", "مدافع", "دروازه‌بان", "هافبک")))
            return ("Transfer", unconfirmed && !confirmed ? 8 : confirmed ? 30 : 19);
        if (Regex.IsMatch(title, @"\b[0-9۰-۹]+\s*[-–]\s*[0-9۰-۹]+\b")
            || HasAny(title, "پیروز شد", "شکست داد", "قهرمان شد", "صعود کرد", "حذف شد", "برد پرگل"))
            return ("MatchOrCompetition", 35);
        if (HasAny(title, "فینال", "دربی", "ال‌کلاسیکو", "ال کلاسیکو"))
            return ("MajorMatch", 22);
        return ("Other", 12);
    }

    private static double TitleSimilarity(string first, string second)
    {
        var lengthRatio = (double)Math.Min(first.Length, second.Length) / Math.Max(first.Length, second.Length);
        if (lengthRatio >= 0.9)
            return TextSimilarity.GetSimilarity(first, second);
        var a = Regex.Split(first.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
            .Where(w => w.Length > 2).ToHashSet();
        var b = Regex.Split(second.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
            .Where(w => w.Length > 2).ToHashSet();
        return a.Count == 0 || b.Count == 0 ? 0 : (double)a.Intersect(b).Count() / a.Union(b).Count();
    }

    private static bool HasAny(string text, params string[] phrases) =>
        phrases.Any(phrase => text.Contains(phrase, StringComparison.OrdinalIgnoreCase));
}
