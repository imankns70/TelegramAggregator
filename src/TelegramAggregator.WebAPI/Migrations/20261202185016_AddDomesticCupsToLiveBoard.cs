using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TelegramAggregator.WebAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddDomesticCupsToLiveBoard : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "LiveBoardCompetitions",
                columns: new[] { "SourceCompetitionId", "Name", "SourceUrl", "DisplayOrder" },
                values: new object[,]
                {
                    { "133", "جام اتحادیه انگلیس", "https://www.fotmob.com/leagues/133/fixtures/efl-cup", 16 },
                    { "132", "جام حذفی انگلیس", "https://www.fotmob.com/leagues/132/fixtures/fa-cup", 17 },
                    { "209", "جام حذفی آلمان", "https://www.fotmob.com/leagues/209/fixtures/dfb-pokal", 18 },
                    { "138", "جام حذفی اسپانیا", "https://www.fotmob.com/leagues/138/fixtures/copa-del-rey", 19 },
                    { "134", "جام حذفی فرانسه", "https://www.fotmob.com/leagues/134/fixtures/coupe-de-france", 20 },
                    { "141", "جام حذفی ایتالیا", "https://www.fotmob.com/leagues/141/fixtures/coppa-italia", 21 }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "LiveBoardCompetitions",
                keyColumn: "SourceCompetitionId",
                keyValues: new object[] { "133", "132", "209", "138", "134", "141" });
        }
    }
}
