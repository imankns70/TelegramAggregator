using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TelegramAggregator.WebAPI.Models.LiveBoard;

namespace TelegramAggregator.WebAPI.Services.LiveBoard
{
    public interface IFotMobScraperService
    {
        Task<List<MatchDto>> GetMatchesForDayAsync(
            LiveBoardCompetition competition, DateTimeOffset day, CancellationToken ct,
            IReadOnlyDictionary<string, MatchDto> previousMatches = null);
        Task<MatchDto?> GetMatchDetailAsync(string detailUrl, string? sourceMatchId, string sourceCompetitionId, CancellationToken ct = default);
    }
}
