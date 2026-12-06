using TelegramAggregator.WebAPI.Data.Repositories;
using TelegramAggregator.WebAPI.Models.Repositories;
using TelegramAggregator.WebAPI.Services.LiveBoard;

namespace TelegramAggregator.WebAPI.Data
{
    public static class DIContainer
    {
        public static IServiceCollection AddRepositories(this IServiceCollection services)
        {
            services.AddScoped<INewsRepository, NewsRepository>();
            services.AddScoped<ILiveBoardRepository, LiveBoardRepository>();
            services.AddHttpClient("Varzesh3Calendar", client => client.Timeout = TimeSpan.FromSeconds(4))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AutomaticDecompression = System.Net.DecompressionMethods.All
                });
            services.AddSingleton<IVarzesh3LiveBoardService, Varzesh3LiveBoardService>();
            services.AddScoped<ILiveBoardMessageFormatter, LiveBoardMessageFormatter>();
            services.AddScoped<ILiveBoardPromotionPublisher, LiveBoardPromotionPublisher>();
            return services;
        }
    }
}
