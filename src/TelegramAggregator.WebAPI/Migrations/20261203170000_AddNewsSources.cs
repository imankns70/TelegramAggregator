using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramAggregator.WebAPI.Data;

namespace TelegramAggregator.WebAPI.Migrations;

[DbContext(typeof(TelegramAggregatorContext))]
[Migration("20261203170000_AddNewsSources")]
public class AddNewsSources : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            INSERT INTO "SportSource" ("Id", "Title") VALUES
                (5, 'خبرآنلاین'), (6, 'تسنیم'), (7, 'مهر')
                ON CONFLICT ("Id") DO NOTHING;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Existing news may reference these sources, so keep the reference rows.
    }
}
