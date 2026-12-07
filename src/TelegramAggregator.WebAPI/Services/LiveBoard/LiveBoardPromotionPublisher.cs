using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using TelegramAggregator.WebAPI.Data;

namespace TelegramAggregator.WebAPI.Services.LiveBoard;

internal interface ILiveBoardPromotionPublisher
{
    Task<DateTimeOffset> PublishIfDueAsync(long channelId, int pinnedMessageId, CancellationToken ct);
}

internal sealed class LiveBoardPromotionPublisher(
    TelegramAggregatorContext db,
    ILiveBoardRepository repository,
    ITelegramBotClient bot,
    ILogger<LiveBoardPromotionPublisher> logger) : ILiveBoardPromotionPublisher
{
    private static readonly TimeSpan PromotionInterval = TimeSpan.FromDays(1);

    public async Task<DateTimeOffset> PublishIfDueAsync(long channelId, int pinnedMessageId, CancellationToken ct)
    {
        var (next, reserved) = await ReservePromotionAsync(channelId, ct);
        if (!reserved)
            return next;

        try
        {
            await bot.SendMessage(channelId, FormatMessage(channelId, pinnedMessageId),
                parseMode: ParseMode.Html,
                linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                disableNotification: true,
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            // Telegram may have accepted the send even if its response was lost.
            logger.LogWarning(ex, "Board promotion could not be confirmed for channel {ChannelId}. Next attempt at {Next}.", channelId, next);
        }

        return next;
    }

    private async Task<(DateTimeOffset Next, bool Reserved)> ReservePromotionAsync(long channelId, CancellationToken ct)
    {
        var key = FormattableString.Invariant($"promotion:dailyNextAt:{channelId}");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({channelId})", ct);
        var saved = await repository.GetStateAsync(key, ct);
        var intervalAdjustment = TimeSpan.Zero;
        if (saved is null)
        {
            var hourlyKey = FormattableString.Invariant($"promotion:nextAt:{channelId}");
            saved = await repository.GetStateAsync(hourlyKey, ct);
            intervalAdjustment = PromotionInterval - TimeSpan.FromHours(1);
        }

        var now = DateTimeOffset.UtcNow;
        if (DateTimeOffset.TryParseExact(saved, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var savedNext))
        {
            var dueAt = savedNext.Add(intervalAdjustment);
            if (dueAt > now)
            {
                return (dueAt, false);
            }
        }

        var next = now.Add(PromotionInterval);
        await repository.SetStateAsync(key, next.ToString("O", CultureInfo.InvariantCulture), ct);
        await transaction.CommitAsync(ct);
        return (next, true);
    }

    internal static string FormatMessage(long channelId, int pinnedMessageId)
    {
        var channel = -channelId - 1_000_000_000_000;
        var url = FormattableString.Invariant($"https://t.me/c/{channel}/{pinnedMessageId}");
        return $"""
            ⚽ <b>بورد زندهٔ فوتبال</b>

            نتیجه و دقیقهٔ بازی‌ها، گل‌ها، کارت‌ها و آمار مسابقات رو یک‌جا دنبال کن. برنامهٔ امروز و فردا و نتایج دیروز هم توی بورد هست.

            <a href="{url}">📌 مشاهدهٔ بورد زنده</a>
            """;
    }
}
