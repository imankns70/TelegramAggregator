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
        ["Jeonbuk Hyundai Motors"] = "جونبوک هیوندای موتورز",
        ["Jeonbuk Hyundai Motors FC"] = "جونبوک هیوندای موتورز",
        ["FC Seoul"] = "اف‌سی سئول",
        ["Melbourne Victory"] = "ملبورن ویکتوری",
        ["Viettel"] = "ویتل",
        ["The Cong Viettel"] = "ویتل",
        ["Persib Bandung"] = "پرسیب باندونگ",
        ["Al Hussein"] = "الحسین اردن",
        ["Kyoto Sanga"] = "کیوتو سانگا",
        ["Gangwon"] = "گانگوون",
        ["Daejeon Hanacitizen"] = "دائجون هانا سیتی‌زن",
        ["Daejeon Hana Citizen"] = "دائجون هانا سیتی‌زن",
        ["Buriram United"] = "بوریرام یونایتد",
        ["Port FC"] = "پورت اف‌سی",
        ["Ratchaburi"] = "راچابوری",
        ["Shanghai Port"] = "شانگهای پورت",
        ["Beijing FC"] = "پکن اف‌سی",
        ["Newcastle Jets"] = "نیوکاسل جتس",
        ["Adelaide United"] = "آدلاید یونایتد",
        ["Johor Darul Ta'zim"] = "جوهور دارالتعظیم",
        ["Cong An Ha Noi"] = "کونگ آن هانوی",
        ["AEK Athens"] = "آاِک آتن",
        ["Atletico de Madrid"] = "اتلتیکو مادرید",
        ["Bodo/Glimt"] = "بودو گلیمت",
        ["Club Brugge"] = "کلوب بروژ",
        ["Club Brugge KV"] = "کلوب بروژ",
        ["Feyenoord"] = "فاینورد",
        ["LASK"] = "لاسک",
        ["Porto"] = "پورتو",
        ["PSV"] = "پی‌اس‌وی آیندهوون",
        ["PSV Eindhoven"] = "پی‌اس‌وی آیندهوون",
        ["Qarabag"] = "قره‌باغ",
        ["Sabah"] = "صباح",
        ["Shakhtar"] = "شاختار دونتسک",
        ["Shakhtar Donetsk"] = "شاختار دونتسک",
        ["Slavia Praha"] = "اسلاویا پراگ",
        ["Slavia Prague"] = "اسلاویا پراگ",
        ["Slovan Bratislava"] = "اسلوان براتیسلاوا",
        ["Sporting CP"] = "اسپورتینگ لیسبون",
        ["Viking"] = "وایکینگ",
        ["Galatasaray"] = "گالاتاسرای",
        ["Fenerbahce"] = "فنرباغچه",
        ["Besiktas"] = "بشیکتاش",
        ["Iran"] = "ایران",
        ["IR Iran"] = "ایران",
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
        ["Korea Republic"] = "کرهٔ جنوبی",
        ["Japan"] = "ژاپن",
        ["United States"] = "آمریکا",
        ["USA"] = "آمریکا",
        ["Canada"] = "کانادا",
        ["Mexico"] = "مکزیک",
        ["Jordan"] = "اردن",
        ["Algeria"] = "الجزایر",
        ["Cape Verde"] = "کیپ‌ورد",
        ["Cabo Verde"] = "کیپ‌ورد",
        ["DR Congo"] = "جمهوری دموکراتیک کنگو",
        ["Congo DR"] = "جمهوری دموکراتیک کنگو",
        ["Cote d'Ivoire"] = "ساحل عاج",
        ["Ivory Coast"] = "ساحل عاج",
        ["Egypt"] = "مصر",
        ["Ghana"] = "غنا",
        ["Morocco"] = "مراکش",
        ["Senegal"] = "سنگال",
        ["South Africa"] = "آفریقای جنوبی",
        ["Tunisia"] = "تونس",
        ["Curacao"] = "کوراسائو",
        ["Haiti"] = "هائیتی",
        ["Panama"] = "پاناما",
        ["Colombia"] = "کلمبیا",
        ["Ecuador"] = "اکوادور",
        ["Paraguay"] = "پاراگوئه",
        ["Uruguay"] = "اروگوئه",
        ["New Zealand"] = "نیوزیلند",
        ["Austria"] = "اتریش",
        ["Belgium"] = "بلژیک",
        ["Bosnia and Herzegovina"] = "بوسنی و هرزگوین",
        ["Croatia"] = "کرواسی",
        ["Czechia"] = "جمهوری چک",
        ["Czech Republic"] = "جمهوری چک",
        ["Norway"] = "نروژ",
        ["Scotland"] = "اسکاتلند",
        ["Sweden"] = "سوئد",
        ["Switzerland"] = "سوئیس",
        ["Turkiye"] = "ترکیه",
        ["Turkey"] = "ترکیه",
        ["Argentina"] = "آرژانتین",
        ["Brazil"] = "برزیل"
    };

    private static readonly Regex NameSeparators = new(@"[\s\p{Pd}]+", RegexOptions.CultureInvariant);
    private static readonly Regex LatinWords = new(
        @"(?:[A-Za-z\u00C0-\u00D6\u00D8-\u00F6\u00F8-\u02AF\u1E00-\u1EFF\u2C60-\u2C7F\uA722-\uA7FF\uAB30-\uAB6F\uFB00-\uFB06\uFF21-\uFF3A\uFF41-\uFF5A]\p{M}*)+",
        RegexOptions.CultureInvariant);
    private static readonly Regex ClubAffixes = new(@"^(?:FC|CF|SC|FK|SK) (.+)$|^(.+) (?:FC|CF|SC|FK|SK)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex LatinPlainWords = new("[A-Za-z]+", RegexOptions.CultureInvariant);
    private static readonly Regex DottedAbbreviations = new(@"(?<!\p{L})(?:[A-Za-z]\.){2,}", RegexOptions.CultureInvariant);
    private static readonly Dictionary<string, string> ClubAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FC"] = "اف‌سی", ["CF"] = "سی‌اف", ["SC"] = "اس‌سی", ["FK"] = "اف‌کا", ["SK"] = "اس‌کا",
        ["AC"] = "آث", ["AS"] = "آاس", ["AFC"] = "ای‌اف‌سی", ["SV"] = "اس‌وی", ["KV"] = "کاوه"
    };
    private static readonly Regex LatinSounds = new("sch|tch|ch|sh|zh|kh|gh|ph|th|oo|ee|ou|ai|ay|ei|[a-z]", RegexOptions.CultureInvariant);
    private static readonly string[] LatinLetters =
        { "ا", "ب", "ک", "د", "ه", "ف", "گ", "ه", "ی", "ج", "ک", "ل", "م", "ن", "و", "پ", "ق", "ر", "س", "ت", "و", "و", "و", "کس", "ی", "ز" };

    public static string Translate(string name)
    {
        var normalized = NormalizeName(name);
        return FindKnownName(normalized) ?? Transliterate(normalized);
    }

    public static string TranslateTeam(string original, string preferred)
    {
        if (string.IsNullOrWhiteSpace(preferred))
            return Translate(original);
        if (!LatinWords.IsMatch(preferred))
            return Translate(preferred);

        return FindKnownName(NormalizeName(original)) ?? Translate(preferred);
    }

    private static string NormalizeName(string name)
    {
        var normalized = NormalizePersianLetters(WithoutLatinAccents(name.Trim()));
        return DottedAbbreviations.Replace(normalized, match =>
        {
            var abbreviation = match.Value.Replace(".", "");
            if (!ClubAbbreviations.ContainsKey(abbreviation))
                return match.Value;

            var end = match.Index + match.Length;
            return end < normalized.Length && char.IsLetter(normalized[end]) ? abbreviation + " " : abbreviation;
        });
    }

    private static string FindKnownName(string name)
    {
        var key = NameSeparators.Replace(name.Replace('’', '\''), " ").Trim();
        if (Names.TryGetValue(key, out var known))
            return known;

        var affix = ClubAffixes.Match(key);
        if (affix.Success && Names.TryGetValue(affix.Groups[1].Value + affix.Groups[2].Value, out known))
            return known;
        return null;
    }

    private static string NormalizePersianLetters(string name)
    {
        return name.Replace('ي', 'ی').Replace('ك', 'ک').Replace('ى', 'ی');
    }

    private static string Transliterate(string name)
    {
        return LatinPlainWords.Replace(name, word =>
            ClubAbbreviations.TryGetValue(word.Value, out var club) ? club :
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
        return LatinWords.Replace(text, word => string.Concat(word.Value.Normalize(NormalizationForm.FormKD)
            .Where(char.IsLetter).Select(letter => char.ToLowerInvariant(letter) switch
            {
                'ß' => "ss", 'ø' => "o", 'ł' => "l", 'æ' => "ae", 'œ' => "oe", 'ı' => "i",
                'đ' or 'ð' => "d", 'þ' => "th", 'ə' or 'ɛ' => "e", 'ŋ' => "ng", 'ƒ' => "f",
                'ʃ' => "sh", 'ʒ' => "zh", 'ħ' => "h", 'ŧ' => "t",
                _ => letter.ToString()
            })));
    }
}
