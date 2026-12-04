using Microsoft.Playwright;
using System.Net;
using System.Text.RegularExpressions;
using TelegramAggregator.WebAPI.Infrastructure;

namespace TelegramAggregator.WebAPI.Services
{
    public class FullDecriptionExtractorService : IFullDecriptionExtractorService
    {
        private readonly IPlaywrightService _playwright;
        private readonly ILogger<FullDecriptionExtractorService> _logger;

        public FullDecriptionExtractorService(ILogger<FullDecriptionExtractorService> logger, IPlaywrightService playwright)
        {
            _logger = logger;
            _playwright = playwright;
        }

        public async Task<string> GetFullDescriptionAsync(string url, CancellationToken ct = default)
        {
            try
            {
                await using var context = await _playwright.CreateContextAsync(ct);
                var page = await context.NewPageAsync();
                try
                {
                    await page.GotoAsync(url, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = 30000
                    });

                    var host = new Uri(url).Host.ToLowerInvariant();

                    // Prefer actual article paragraphs and structured articleBody over
                    // the lead/summary. Never truncate an article just because an ad
                    // or related item contains a video.
                    string rawText = "";
                    for (var attempt = 0; attempt < 3; attempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        rawText = await page.EvaluateAsync<string>(ArticleBodyScript, host).WaitAsync(ct);
                        if (!string.IsNullOrWhiteSpace(rawText)) break;
                        if (attempt < 2) await Task.Delay(750, ct);
                    }

                    var text = NormalizeText(rawText ?? "");

                    text = host switch
                    {
                        var h when h.Contains("tarafdari.com") => CleanTarafdariText(text),
                        var h when NewsUrl.IsVarzesh3Host(h) => CleanVarzesh3Text(text),
                        var h when h.Contains("khabarvarzeshi.com") => CleanKhabarVarzeshiText(text),
                        _ => text
                    };

                    return text.Trim();
                }
                finally
                {
                    await page.CloseAsync();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to extract description from {Url}", url);
                return string.Empty;
            }
        }

        private const string ArticleBodyScript = """
            host => {
                const selectors = [
                    '[itemprop="articleBody"]', '.item-body', '.article-body',
                    '.news-body', '.news-text', '.body-content', '.content-body',
                    '.entry-content', '.post-body', '.post-content', '.article-content',
                    '.field--name-body', '.field-name-body',
                    'div[class*="style_body__"] div[class*="style_content__"]'
                ];
                const broad = ['article .field-items', '.node-content', '.news-content',
                    'article .body', 'article .content', 'article', '.newsPage'];
                const omit = 'script,style,nav,header,footer,aside,form,noscript,iframe,svg,video,' +
                    'h1,.lead,.summary,.intro,.news-lead,.news-summary,[itemprop="description"],' +
                    '.advertisement,.advert,.ads,.ad,.banner,.share,.social,.related,.tags,' +
                    '.comments,.comment-list,.author,.node__meta,[id*="comments"]';
                const comparable = value => (value || '').replace(/[\s\p{P}\p{S}\u200C]+/gu, '');
                const summaries = [...document.querySelectorAll('meta[name="description"],meta[property="og:description"]')]
                    .map(el => comparable(el.getAttribute('content'))).filter(Boolean);
                const candidates = [];
                function add(text, priority) {
                    const cleaned = (text || '').trim();
                    const normalized = comparable(cleaned);
                    if (normalized.length < 25 || summaries.some(summary => summary.includes(normalized))) return;
                    candidates.push({ text: cleaned, priority, length: normalized.length });
                }
                function read(element) {
                    const copy = element.cloneNode(true);
                    copy.querySelectorAll(omit).forEach(e => e.remove());
                    const paragraphs = [...copy.querySelectorAll('p,h2,h3,li,blockquote')]
                        .filter(e => !e.closest('p') || e.tagName === 'P')
                        .filter(e => !e.querySelector('p,h2,h3,li,blockquote'))
                        .map(e => e.textContent.trim()).filter(Boolean);
                    if (paragraphs.length) return [...new Set(paragraphs)].join('\n\n');
                    copy.querySelectorAll('br').forEach(e => e.replaceWith('\n'));
                    return copy.textContent.trim();
                }
                // Read JSON-LD before removing any scripts; articleBody is often the
                // cleanest full-text representation supplied by the publisher.
                function visit(value) {
                    if (!value || typeof value !== 'object') return;
                    if (typeof value.articleBody === 'string') {
                        const container = document.createElement('div');
                        container.innerHTML = value.articleBody;
                        add(read(container), 2);
                    }
                    if (Array.isArray(value)) value.forEach(visit);
                    else if (value['@graph']) visit(value['@graph']);
                }
                for (const script of document.querySelectorAll('script[type="application/ld+json"]')) {
                    try { visit(JSON.parse(script.textContent)); } catch {}
                }
                for (const selector of selectors)
                    for (const el of document.querySelectorAll(selector)) add(read(el), 2);
                // Only fall back to the enclosing article if no explicit body exists.
                if (!candidates.length) {
                    for (const selector of broad)
                        for (const el of document.querySelectorAll(selector)) add(read(el), 1);
                }
                candidates.sort((a,b) => b.priority - a.priority || b.length - a.length);
                return candidates[0]?.text || '';
            }
            """;

        private string NormalizeText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;

            text = WebUtility.HtmlDecode(text)
                .Replace("\u200B", "").Trim();

            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => Regex.Replace(l.Trim(), @"[ \t]+", " "))
                .Where(l => l.Length > 3);

            return string.Join("\n\n", lines).Trim();
        }

        private string CleanTarafdariText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";

            text = Regex.Replace(text, @"@\w+|#\w+", "");
            text = Regex.Replace(text, @"داغ\s*ترین\s*ها.*$", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            text = Regex.Replace(text, @"با دعوت.*?هدیه بگیرید\.?", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            text = Regex.Replace(text, @"تبدیل\s*،?\s*\d+\s*هزار\s*تومان.*", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            text = Regex.Replace(text, @"\d+\s*(مشاهده|دیدگاه).*?$", "", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            text = Regex.Replace(text, @"https?://[^\s]+", "");
            text = Regex.Replace(text, @"[\u200B\u200D\uFEFF\u2066-\u2069\u202A-\u202E]", "");
            text = Regex.Replace(text, @"(\u200C)+", "\u200C");
            text = Regex.Replace(text, @"[ \t]{2,}", " ");

            return text.Trim();
        }

        private string CleanVarzesh3Text(string text)
        {
            text = Regex.Replace(text, @"کد\s*خبر.*", "", RegexOptions.Multiline);
            text = Regex.Replace(text, @"برای\s*مشاهده.*", "", RegexOptions.Multiline);
            text = Regex.Replace(text, @"ورود\s*\|\s*ثبت\s*نام.*", "", RegexOptions.Multiline);
            return text.Trim();
        }

        private static string CleanKhabarVarzeshiText(string text)
        {
            // Related-news links may be inserted in the middle of the article.
            // Remove only the related line, never every paragraph after it.
            text = Regex.Replace(text, @"^\s*بیشتر بخوانید\s*[:：].*$", "", RegexOptions.Multiline);

            text = Regex.Replace(text, @"@\w+|#\w+", " ", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"^\s*\d+\s*(مشاهده|دیدگاه|نفر|بار|بازدید)[^\n]*$\n?", "", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            text = Regex.Replace(text, @"^نویسنده\s*:\s*.*$", "", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            text = Regex.Replace(text, @"^ارسال شده توسط\s*.*$", "", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            text = Regex.Replace(text, @"لینک کوتاه.*", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            text = Regex.Replace(text, @"کد خبر\s*:\s*\d+.*", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"https?://[^\s]+", " ", RegexOptions.Compiled);
            text = Regex.Replace(text, @"[\u200B-\u200D\uFEFF\u2066-\u2069\u202A-\u202E]", "");
            text = Regex.Replace(text, @"(\u200C)+", "\u200C");
            text = Regex.Replace(text, @"[\u200C\s]{2,}", " ");

            var lines = text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(l => l.Trim())
                            .Where(l => l.Length > 3)
                            .ToList();

            text = string.Join("\n\n", lines);
            text = Regex.Replace(text, @"\n{3,}", "\n\n");

            return text.Trim();
        }
    }
}
