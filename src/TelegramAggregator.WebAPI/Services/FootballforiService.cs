using Microsoft.Extensions.Options;
using Serilog;
using System.Net;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using TelegramAggregator.WebAPI.Data;
using TelegramAggregator.WebAPI.Data.Repositories;
using TelegramAggregator.WebAPI.Infrastructure;
using TelegramAggregator.WebAPI.Models;
using TelegramAggregator.WebAPI.Models.Entities;
using TelegramAggregator.WebAPI.Models.FootbalSettings;

namespace TelegramAggregator.WebAPI.Services
{
    public class FootballforiService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly IConfiguration _configuration;
        private readonly ILogger<FootballforiService> _logger;
        private readonly IHttpHelperService _httpHelper;
        private readonly TarafdariFeedService _tarafdariFeed;
        private readonly IRssParserService _rssParser;
        private readonly IImageExtractorService _imageExtractor;
        private readonly IFullDecriptionExtractorService _fullDecriptionExtractor;
        private readonly FootbalForiSettings _footbalForiSettings;
        private readonly IFootball360ScraperService _football360ScraperService;
        private readonly INewsRepository _newsRepository;


        public FootballforiService(
            IServiceProvider serviceProvider,
            IConfiguration configuration,
            ILogger<FootballforiService> logger,
            IHttpHelperService httpHelper,
            TarafdariFeedService tarafdariFeed,
            IRssParserService rssParser,
            IOptions<AppSettings> appSettings,
            IImageExtractorService imageExtractor,
            IFullDecriptionExtractorService fullDecriptionExtractor,
            IHostEnvironment environment,
            IFootball360ScraperService football360ScraperService,
            INewsRepository newsRepository)
        {
            _serviceProvider = serviceProvider;
            _configuration = configuration;
            _logger = logger;
            _footbalForiSettings = appSettings.Value.FootbalForiSettings;
            _httpHelper = httpHelper;
            _tarafdariFeed = tarafdariFeed;
            _rssParser = rssParser;
            _imageExtractor = imageExtractor;
            _fullDecriptionExtractor = fullDecriptionExtractor;
            _football360ScraperService = football360ScraperService;
            _newsRepository = newsRepository;
         
        }


        public async Task FetchAndFilterNewsAndAddToQueueAsync(CancellationToken ct)
        {
            var allItems = new List<NewsItem>();
            foreach (var source in _footbalForiSettings.Sources)
            {
                try
                {
                    var isTarafdari = Uri.TryCreate(source.Url, UriKind.Absolute, out var sourceUri)
                        && (sourceUri.IdnHost.Equals("tarafdari.com", StringComparison.OrdinalIgnoreCase)
                            || sourceUri.IdnHost.EndsWith(".tarafdari.com", StringComparison.OrdinalIgnoreCase));
                    var rssContent = isTarafdari
                        ? await _tarafdariFeed.GetFeedAsync(source.Url, ct)
                        : await _httpHelper.GetStringAsync(source.Url, ct);
                    if (string.IsNullOrWhiteSpace(rssContent))
                    {
                        _logger.LogWarning("RSS خالی از {Source}", source.Name ?? source.Url);
                        continue;
                    }

                    var parsed = _rssParser.Parse(rssContent, source.Url).ToList();
                    _logger.LogInformation("Fetched {Count} items from {Source}", parsed.Count, source.Name ?? source.Url);
                    allItems.AddRange(parsed);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "خطا در واکشی منبع: {Source} | {Url}", source.Name ?? source.Url, source.Url);
                }
            }

            var football360News = await _football360ScraperService.GetLatestNewsAsync(ct);
            allItems.AddRange(football360News);

            if (allItems.Any())
            {
                // Detect video pages before the repository can enqueue them.
                await Parallel.ForEachAsync(allItems, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 3,
                    CancellationToken = ct
                }, async (item, token) =>
                {
                    if (NewsEligibility.IsMatchHighlight(item.Title))
                    {
                        return;
                    }

                    if (NewsEligibility.IsVideoNews(item)
                        || await _imageExtractor.HasVideoAsync(item.Link, token))
                    {
                        item.Type = "Video";
                    }
                    token.ThrowIfCancellationRequested();
                });
            }

            await _newsRepository.ProcessNewsAsync(allItems, _footbalForiSettings, ct);
        }
        public async Task<bool> PublishSingleNewsAsync(CancellationToken ct)
        {
            if (!_configuration.GetValue<bool>("Worker:PublishingEnabled"))
            {
                return false;
            }


            if (!FootbalForiSettings.IsPublishingChannelAllowed(_footbalForiSettings.ChannelId))
            {
                throw new InvalidOperationException("Telegram publishing requires the main or test channel.");
            }

            News news = await _newsRepository.GetBestNews(ct);
            if (news is null)
            {
                return false;
            }

            return await TrySendToTelegramAsync(news, _footbalForiSettings.ChannelId, ct);


        }
        private async Task<bool> TrySendToTelegramAsync(News item, long channelId, CancellationToken ct)
        {
            var isFootball360 = item.SportSourceId == SportSourceEnumeration.Football360.Id;

            // Publishing requires the full article, not the RSS excerpt. Preserve
            // a previously verified body if a fresh extraction fails.
            if (!CaptionMakerExtension.HasFullBody(item))
            {
                try
                {
                    var description = isFootball360
                        ? await _football360ScraperService.GetFullDescriptionAsync(item.Link, ct)
                        : await _fullDecriptionExtractor.GetFullDescriptionAsync(item.Link, ct);
                    if (CaptionMakerExtension.HasFullBody(description, item.Title, item.ShortDescription))
                        item.FullDescription = description;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Full description extraction failed for news {NewsId}", item.Id);
                }
            }

            if (isFootball360 && !CaptionMakerExtension.HasFullBody(item))
            {
                try
                {
                    var fallback = await _fullDecriptionExtractor.GetFullDescriptionAsync(item.Link, ct);
                    if (CaptionMakerExtension.HasFullBody(fallback, item.Title, item.ShortDescription))
                        item.FullDescription = fallback;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Fallback article extraction failed for news {NewsId}", item.Id);
                }
            }

            if (!CaptionMakerExtension.HasFullBody(item))
            {
                _logger.LogWarning("News {NewsId} deferred because the full article body is missing or incomplete.", item.Id);
                await _newsRepository.DeferIncompleteNewsAsync(item, ct);
                return false;
            }

            string imageUrlText = null;
            var hasVideo = true;
            try
            {
                imageUrlText = await _imageExtractor.ExtractMainImageAsync(item.Link, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Image extraction failed for news {NewsId}; using text", item.Id);
            }
            try
            {
                hasVideo = await _imageExtractor.HasVideoAsync(item.Link, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Video detection failed for news {NewsId}; using text", item.Id);
            }

            var hasImage = Uri.TryCreate(imageUrlText, UriKind.Absolute, out var imageUrl)
                && (imageUrl.Scheme == Uri.UriSchemeHttps || imageUrl.Scheme == Uri.UriSchemeHttp);
            item.ImageUrl = hasImage && !hasVideo ? imageUrlText : null;

            item.Caption = CaptionMakerExtension.GetRichHtml(item);
            var bot = _serviceProvider.GetRequiredService<ITelegramBotClient>();
            if (!item.CanPublishAt(DateTimeOffset.UtcNow))
                return false;
            try
            {
                var richMessage = new InputRichMessage
                {
                    Html = item.ImageUrl is not null
                        ? $"<img src=\"{WebUtility.HtmlEncode(imageUrl.AbsoluteUri)}\"/>\n{item.Caption}"
                        : item.Caption,
                    IsRtl = true
                };

                try
                {
                    await bot.SendRichMessage(chatId: channelId, richMessage: richMessage, cancellationToken: ct);
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 400 && item.ImageUrl is not null && !ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Rich image send failed for news {NewsId}; retrying without image", item.Id);
                    // Preserve the full expandable article; never fall back to a
                    // truncated or summary-only Telegram text message.
                    await bot.SendRichMessage(chatId: channelId, richMessage: new InputRichMessage
                    {
                        Html = item.Caption,
                        IsRtl = true
                    }, cancellationToken: ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "خطا در ارسال به تلگرام {Message}", ex.Message);
                await _newsRepository.PenalizeFailedSendAsync(item, ct);
                return false;
            }

            try
            {
                await _newsRepository.PublishedAsync(item, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "خبر {NewsId} در تلگرام ارسال شد ولی ثبت انتشار ناموفق بود", item.Id);
            }

            return true;
        }
    }
}
