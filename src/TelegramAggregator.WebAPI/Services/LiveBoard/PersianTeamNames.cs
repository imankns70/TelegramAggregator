using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TelegramAggregator.WebAPI.Services.LiveBoard;

internal static class PersianTeamNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Aluminium"] = "آلومینیوم اراک",
        ["Aluminium Arak"] = "آلومینیوم اراک",
        ["Chadormalu"] = "چادرملو اردکان",
        ["Chadormalu Ardakan"] = "چادرملو اردکان",
        ["Chadormalu Ardakan SC"] = "چادرملو اردکان",
        ["Esteghlal"] = "استقلال",
        ["Esteghlal FC"] = "استقلال",
        ["Esteghlal Kh"] = "استقلال خوزستان",
        ["Esteghlal Khuzestan"] = "استقلال خوزستان",
        ["Fajr Sepasi"] = "فجر سپاسی",
        ["Fajr Sepasi Shiraz"] = "فجر سپاسی شیراز",
        ["Foolad"] = "فولاد خوزستان",
        ["Foolad Khuzestan"] = "فولاد خوزستان",
        ["Gol Gohar"] = "گل‌گهر سیرجان",
        ["Gol Gohar Sirjan"] = "گل‌گهر سیرجان",
        ["Kheybar"] = "خیبر خرم‌آباد",
        ["Kheybar Khorramabad"] = "خیبر خرم‌آباد",
        ["Malavan"] = "ملوان",
        ["Malavan Bandar Anzali"] = "ملوان بندر انزلی",
        ["Mes Shahr Babak"] = "مس شهربابک",
        ["Mes Rafsanjan"] = "مس رفسنجان",
        ["Nassaji"] = "نساجی مازندران",
        ["Paykan"] = "پیکان",
        ["Peykan"] = "پیکان",
        ["Persepolis"] = "پرسپولیس",
        ["Persepolis FC"] = "پرسپولیس",
        ["Sanat Naft"] = "صنعت نفت آبادان",
        ["Sanat Naft Abadan"] = "صنعت نفت آبادان",
        ["Sepahan SC"] = "سپاهان",
        ["Sepahan"] = "سپاهان",
        ["Shams Azar"] = "شمس‌آذر قزوین",
        ["Shams Azar Qazvin"] = "شمس‌آذر قزوین",
        ["Tractor"] = "تراکتور",
        ["Tractor FC"] = "تراکتور",
        ["Tractor Sazi"] = "تراکتور",
        ["Zob Ahan"] = "ذوب‌آهن",
        ["Zob Ahan Isfahan"] = "ذوب‌آهن",
        ["AFC Bournemouth"] = "بورنموث",
        ["Arsenal"] = "آرسنال",
        ["Aston Villa"] = "استون ویلا",
        ["Bournemouth"] = "بورنموث",
        ["Brentford"] = "برنتفورد",
        ["Brighton"] = "برایتون",
        ["Brighton & Hove Albion"] = "برایتون",
        ["Burnley"] = "برنلی",
        ["Chelsea"] = "چلسی",
        ["Coventry City"] = "کاونتری سیتی",
        ["Crystal Palace"] = "کریستال پالاس",
        ["Everton"] = "اورتون",
        ["Fulham"] = "فولام",
        ["Hull City"] = "هال سیتی",
        ["Ipswich Town"] = "ایپسویچ تاون",
        ["Leeds United"] = "لیدز یونایتد",
        ["Liverpool"] = "لیورپول",
        ["Man City"] = "منچسترسیتی",
        ["Manchester City"] = "منچسترسیتی",
        ["Man United"] = "منچستریونایتد",
        ["Man Utd"] = "منچستریونایتد",
        ["Manchester United"] = "منچستریونایتد",
        ["Newcastle United"] = "نیوکاسل",
        ["Nottingham Forest"] = "ناتینگهام فارست",
        ["Sunderland"] = "ساندرلند",
        ["Spurs"] = "تاتنهام",
        ["Tottenham"] = "تاتنهام",
        ["Tottenham Hotspur"] = "تاتنهام",
        ["West Ham United"] = "وستهام",
        ["Wolverhampton Wanderers"] = "ولورهمپتون",
        ["Wolves"] = "ولورهمپتون",
        ["Alaves"] = "آلاوس",
        ["Atletico Madrid"] = "اتلتیکو مادرید",
        ["Athletic Club"] = "اتلتیک بیلبائو",
        ["Barcelona"] = "بارسلونا",
        ["Celta Vigo"] = "سلتاویگو",
        ["Deportivo Alaves"] = "آلاوس",
        ["Elche"] = "الچه",
        ["Elche CF"] = "الچه",
        ["Espanyol"] = "اسپانیول",
        ["Getafe"] = "ختافه",
        ["Girona"] = "خیرونا",
        ["Levante"] = "لوانته",
        ["Mallorca"] = "مایورکا",
        ["Osasuna"] = "اوساسونا",
        ["Racing Santander"] = "راسینگ سانتاندر",
        ["Rayo Vallecano"] = "رایو وایکانو",
        ["Real Betis"] = "رئال بتیس",
        ["Real Madrid"] = "رئال مادرید",
        ["Real Oviedo"] = "رئال اویدو",
        ["Real Sociedad"] = "رئال سوسیداد",
        ["Sevilla"] = "سویا",
        ["Valencia"] = "والنسیا",
        ["Villarreal"] = "ویارئال",
        ["Atalanta"] = "آتالانتا",
        ["Bologna"] = "بولونیا",
        ["Como"] = "کومو",
        ["Fiorentina"] = "فیورنتینا",
        ["Genoa"] = "جنوا",
        ["Inter"] = "اینتر",
        ["Inter Milan"] = "اینتر",
        ["Juventus"] = "یوونتوس",
        ["Lazio"] = "لاتزیو",
        ["Milan"] = "میلان",
        ["AC Milan"] = "میلان",
        ["Napoli"] = "ناپولی",
        ["Roma"] = "رم",
        ["Torino"] = "تورینو",
        ["Udinese"] = "اودینزه",
        ["Venezia"] = "ونتزیا",
        ["Bayern Munchen"] = "بایرن مونیخ",
        ["Bayern Munich"] = "بایرن مونیخ",
        ["FC Bayern Munchen"] = "بایرن مونیخ",
        ["FC Bayern Munich"] = "بایرن مونیخ",
        ["بائرن مونیخ"] = "بایرن مونیخ",
        ["بائرن میونخ"] = "بایرن مونیخ",
        ["بایرن میونخ"] = "بایرن مونیخ",
        ["Borussia Dortmund"] = "بوروسیا دورتموند",
        ["Dortmund"] = "دورتموند",
        ["Borussia Monchengladbach"] = "بوروسیا مونشن‌گلادباخ",
        ["Borussia M'gladbach"] = "بوروسیا مونشن‌گلادباخ",
        ["Bayer Leverkusen"] = "بایر لورکوزن",
        ["Eintracht Frankfurt"] = "آینتراخت فرانکفورت",
        ["FC Koln"] = "کلن",
        ["1. FC Koln"] = "کلن",
        ["Hamburger SV"] = "هامبورگ",
        ["RB Leipzig"] = "لایپزیگ",
        ["VfB Stuttgart"] = "اشتوتگارت",
        ["Werder Bremen"] = "وردر برمن",
        ["Brest"] = "برست",
        ["Lens"] = "لانس",
        ["Lille"] = "لیل",
        ["Lyon"] = "لیون",
        ["Marseille"] = "مارسی",
        ["Monaco"] = "موناکو",
        ["Nice"] = "نیس",
        ["Paris FC"] = "پاریس اف‌سی",
        ["Paris Saint Germain"] = "پاری‌سن‌ژرمن",
        ["PSG"] = "پاری‌سن‌ژرمن",
        ["Rennes"] = "رن",
        ["Al Ain"] = "العین",
        ["Al Ain FC"] = "العین",
        ["Al Ahli"] = "الاهلی",
        ["Al Ahli Saudi FC"] = "الاهلی عربستان",
        ["Al Hilal"] = "الهلال",
        ["Al Hilal SFC"] = "الهلال",
        ["Al Ittihad"] = "الاتحاد",
        ["Al Ittihad Club"] = "الاتحاد",
        ["Al Nassr"] = "النصر",
        ["Al Nassr FC"] = "النصر",
        ["Al Nassr Club"] = "النصر",
        ["Al Qadsiah"] = "القادسیه",
        ["Al Qadsiah Club"] = "القادسیه",
        ["Al Sadd"] = "السد",
        ["Al Sadd SC"] = "السد",
        ["Al Shamal"] = "الشمال",
        ["Al Shamal SC"] = "الشمال",
        ["Al Wasl"] = "الوصل",
        ["Al Wasl FC"] = "الوصل",
        ["Al Jazira"] = "الجزیره",
        ["Al Jazira Club"] = "الجزیره",
        ["Al Taawoun"] = "التعاون",
        ["Al Rayyan"] = "الریان",
        ["Al Gharafa"] = "الغرافه",
        ["Al Gharafa SC"] = "الغرافه",
        ["Shabab Al Ahli"] = "شباب الاهلی",
        ["Shabab Al Ahli Dubai"] = "شباب الاهلی دبی",
        ["Neftchi Fergana"] = "نفتچی فرغانه",
        ["PFC Neftchi"] = "نفتچی فرغانه",
        ["Pakhtakor"] = "پاختاکور",
        ["Air Force SC"] = "نیروی هوایی عراق",
        ["Al Quwa Al Jawiya"] = "نیروی هوایی عراق",
        ["Machida Zelvia"] = "ماچیدا زلویا",
        ["FC Machida Zelvia"] = "ماچیدا زلویا",
        ["Vissel Kobe"] = "ویسل کوبه",
        ["Gamba Osaka"] = "گامبا اوساکا",
        ["Kashima Antlers"] = "کاشیما آنتلرز",
        ["Kashiwa Reysol"] = "کاشیوا ریسول",
        ["Pohang Steelers"] = "پوهانگ استیلرز",
        ["FC Pohang Steelers"] = "پوهانگ استیلرز",
        ["Galatasaray"] = "گالاتاسرای",
        ["Fenerbahce"] = "فنرباغچه",
        ["Besiktas"] = "بشیکتاش",
        ["Iran"] = "ایران",
        ["England"] = "انگلیس",
        ["France"] = "فرانسه",
        ["Germany"] = "آلمان",
        ["Italy"] = "ایتالیا",
        ["Spain"] = "اسپانیا",
        ["Portugal"] = "پرتغال",
        ["Netherlands"] = "هلند",
        ["Saudi Arabia"] = "عربستان سعودی",
        ["United Arab Emirates"] = "امارات",
        ["Qatar"] = "قطر",
        ["Iraq"] = "عراق",
        ["Oman"] = "عمان",
        ["Uzbekistan"] = "ازبکستان",
        ["Australia"] = "استرالیا",
        ["China"] = "چین",
        ["South Korea"] = "کرهٔ جنوبی",
        ["Japan"] = "ژاپن",
        ["United States"] = "آمریکا",
        ["USA"] = "آمریکا",
        ["Argentina"] = "آرژانتین",
        ["Brazil"] = "برزیل"
    };

    private static readonly Regex NameSeparators = new(@"[\s\p{Pd}]+", RegexOptions.CultureInvariant);
    private static readonly Regex LatinWords = new("[A-Za-z]+", RegexOptions.CultureInvariant);
    private static readonly Regex LatinSounds = new("sch|tch|ch|sh|zh|kh|gh|ph|th|oo|ee|ou|ai|ay|ei|[a-z]", RegexOptions.CultureInvariant);
    private static readonly string[] LatinLetters =
        { "ا", "ب", "ک", "د", "ه", "ف", "گ", "ه", "ی", "ج", "ک", "ل", "م", "ن", "و", "پ", "ق", "ر", "س", "ت", "و", "و", "و", "کس", "ی", "ز" };

    public static string TranslateTeam(string name)
    {
        var trimmed = name.Trim();
        return Names.TryGetValue(GetLookupKey(trimmed), out var known)
            ? known
            : NormalizePersianLetters(trimmed);
    }

    public static string Translate(string name)
    {
        var trimmed = name.Trim();
        return Names.TryGetValue(GetLookupKey(trimmed), out var known)
            ? known
            : Transliterate(NormalizePersianLetters(WithoutLatinAccents(trimmed)));
    }

    private static string GetLookupKey(string name)
    {
        var normalized = NormalizePersianLetters(WithoutLatinAccents(name)).Replace('’', '\'');
        return NameSeparators.Replace(normalized, " ");
    }

    private static string NormalizePersianLetters(string name)
    {
        return name.Replace('ي', 'ی').Replace('ك', 'ک').Replace('ى', 'ی');
    }

    private static string Transliterate(string name)
    {
        return LatinWords.Replace(name, word =>
            LatinSounds.Replace(word.Value.ToLowerInvariant(), sound => sound.Value switch
            {
                "sch" or "sh" => "ش",
                "tch" or "ch" => "چ",
                "zh" => "ژ",
                "kh" => "خ",
                "gh" => "غ",
                "ph" => "ف",
                "th" => "ت",
                "oo" or "ou" => "و",
                "ee" => "ی",
                "ai" or "ay" or "ei" => "ای",
                _ => LatinLetters[sound.Value[0] - 'a']
            }));
    }

    private static string WithoutLatinAccents(string text)
    {
        if (!LatinWords.IsMatch(text) && !text.Any(c => c is >= '\u00C0' and <= '\u024F'))
            return text;

        return string.Concat(text.Replace("ß", "ss", StringComparison.OrdinalIgnoreCase)
            .Replace("ø", "o", StringComparison.OrdinalIgnoreCase).Replace("ł", "l", StringComparison.OrdinalIgnoreCase)
            .Replace("æ", "ae", StringComparison.OrdinalIgnoreCase).Replace("œ", "oe", StringComparison.OrdinalIgnoreCase)
            .Replace("ı", "i").Replace("đ", "d", StringComparison.OrdinalIgnoreCase)
            .Replace("ð", "d", StringComparison.OrdinalIgnoreCase).Replace("þ", "th", StringComparison.OrdinalIgnoreCase)
            .Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))
            .Normalize(NormalizationForm.FormC);
    }
}
