using Microsoft.Extensions.Options;
using TelegramAggregator.WebAPI.Data;
using TelegramAggregator.WebAPI.Models;
using TelegramAggregator.WebAPI.Services.LiveBoard;

namespace TelegramAggregator.WebAPI.BackgroundServices;

// Own scheduling, scope and timeout: neither score polling nor news publishing
// waits for this worker, including when Telegram or the database is unavailable.
public sealed class LiveBoardPromotionBackgroundService(
    IServiceScopeFactory scopes,
    IOptions<AppSettings> options,
    ILogger<LiveBoardPromotionBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value.LiveBoardSettings;
        if (!settings.ChannelId.ToString().StartsWith("-100", StringComparison.Ordinal)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var next = DateTimeOffset.UtcNow.AddMinutes(1);
            try
            {
                using var scope = scopes.CreateScope();
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(TimeSpan.FromSeconds(20));
                var repo = scope.ServiceProvider.GetRequiredService<ILiveBoardRepository>();
                var id = settings.MessageId;
                if (id <= 0)
                    int.TryParse(await repo.GetStateAsync($"messageId:{settings.ChannelId}", budget.Token), out id);
                if (id > 0 && await repo.GetStateAsync($"pinned:{settings.ChannelId}:{id}", budget.Token) == "true")
                    next = await scope.ServiceProvider.GetRequiredService<ILiveBoardPromotionPublisher>()
                        .PublishIfDueAsync(settings.ChannelId, id, budget.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Hourly board promotion failed; retrying independently in one minute.");
            }
            var delay = next - DateTimeOffset.UtcNow;
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}
