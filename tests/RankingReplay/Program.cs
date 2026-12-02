#nullable enable
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TelegramAggregator.WebAPI.Data;
using TelegramAggregator.WebAPI.Infrastructure;
using TelegramAggregator.WebAPI.Models.Entities;

var jsonPath = args.Length >= 2 && args[0] == "--json" ? args[1] : null;
var sourceDirectory = new DirectoryInfo(Directory.GetCurrentDirectory());
while (sourceDirectory is not null && !File.Exists(Path.Combine(sourceDirectory.FullName,
           "src", "TelegramAggregator.WebAPI", "appsettings.json")))
    sourceDirectory = sourceDirectory.Parent;
if (sourceDirectory is null)
    throw new FileNotFoundException("Run the replay from the repository directory or a child directory.");
var settings = new ConfigurationBuilder().AddJsonFile(Path.Combine(sourceDirectory.FullName,
    "src", "TelegramAggregator.WebAPI", "appsettings.json")).Build();
var otherSportsKeywords = settings.GetSection("FootbalForiSettings:OtherSportsKeywords").Get<string[]>() ?? [];
var womenKeywords = settings.GetSection("FootbalForiSettings:WomenKeywords").Get<string[]>() ?? [];
var days = args.Length > 0 && int.TryParse(args[0], out var parsedDays)
    ? Math.Clamp(parsedDays, 1, 14) : 3;
try
{
List<News> news;
DateTimeOffset now;
DateTimeOffset since;
if (jsonPath is not null)
{
    var rows = JsonSerializer.Deserialize<List<ExportRow>>(await File.ReadAllTextAsync(jsonPath)) ?? [];
    news = rows.Select(row => new News
    {
        Id = row.Id,
        Score = row.Score,
        Title = row.Title ?? "",
        ShortDescription = row.ShortDescription ?? "",
        PubDate = ParseTimestamp(row.PubDate),
        InsertDate = ParseTimestamp(row.InsertDate),
        SentDate = row.SentDate is null ? null : ParseTimestamp(row.SentDate),
        NewsStatusId = row.NewsStatusId,
        Histories = (JsonSerializer.Deserialize<List<ExportHistory>>(row.Histories ?? "[]") ?? [])
            .Select(h => new NewsHistory { NewsStatusId = h.Status, InsertDate = h.At }).ToList()
    }).ToList();
    if (news.Count == 0)
        throw new InvalidDataException("The export contains no news rows.");
    // Keep a full six-hour lookback for previously sent headlines.
    since = news.Min(n => n.InsertDate).AddHours(6);
    now = news.Max(n => n.InsertDate);
}
else
{
    var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        Console.Error.WriteLine("Set ConnectionStrings__DefaultConnection or pass --json <Neon export path>.");
        return 2;
    }
    now = DateTimeOffset.UtcNow;
    since = now.AddDays(-days);
    var options = new DbContextOptionsBuilder<TelegramAggregatorContext>()
        .UseNpgsql(connectionString).Options;
    await using var db = new TelegramAggregatorContext(options);
    await using var transaction = await db.Database.BeginTransactionAsync();
    await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
    news = await db.News.AsNoTracking()
        .Include(n => n.Histories)
        .Where(n => n.InsertDate >= since.AddHours(-1) && n.InsertDate <= now)
        .ToListAsync();
    await transaction.RollbackAsync();
}

var slots = 0;
var differences = 0;
var overlaps = 0;
var comparisons = new List<string>();
for (var slot = since.AddMinutes(20); slot <= now; slot = slot.AddMinutes(20))
{
    var cutoff = slot.AddHours(-1);
    var candidates = news.Where(n => n.PubDate >= cutoff && n.PubDate <= slot
        && n.InsertDate >= cutoff && n.InsertDate <= slot
        && n.Histories.Any(h => h.NewsStatusId == 3 && h.InsertDate <= slot)
        && !n.Histories.Any(h => (h.NewsStatusId == 4 || h.NewsStatusId == 2 || h.NewsStatusId == 5) && h.InsertDate <= slot)
        && NewsEligibility.GetRejectionReason(n.Title, n.ShortDescription,
            otherSportsKeywords, womenKeywords) is null)
        .ToList();
    if (candidates.Count < 2)
        continue;

    var sent = news.Where(n => n.SentDate >= slot.AddHours(-6) && n.SentDate < slot).ToList();
    var oldOrder = candidates.OrderByDescending(n => n.Score).ThenByDescending(n => n.PubDate).ToList();
    var newOrder = candidates.Select(n => (News: n, Rank: NewsRanker.Score(n, sent, slot)))
        .OrderByDescending(x => x.Rank.Total).ThenByDescending(x => x.News.PubDate).ToList();
    slots++;
    overlaps += oldOrder.Take(5).Select(n => n.Id).Intersect(newOrder.Take(5).Select(x => x.News.Id)).Count();
    if (oldOrder[0].Id == newOrder[0].News.Id)
        continue;
    differences++;
    if (comparisons.Count < 35)
        comparisons.Add($"{slot:yyyy-MM-dd HH:mm} UTC | legacy #{oldOrder[0].Id} ({oldOrder[0].Score}): {oldOrder[0].Title} | new #{newOrder[0].News.Id} ({newOrder[0].Rank.Total}, {newOrder[0].Rank.EventType}): {newOrder[0].News.Title}");
}

Console.WriteLine($"Read-only replay: {news.Count} stored articles, {since:yyyy-MM-dd HH:mm} to {now:yyyy-MM-dd HH:mm} UTC, {slots} comparable slots.");
Console.WriteLine($"Different top choice: {differences}/{slots}; overlap in top five: {overlaps}/{slots * 5}.");
Console.WriteLine("This comparison measures ranking differences, not editorial quality.");
foreach (var comparison in comparisons)
    Console.WriteLine(comparison);
return 0;
}
catch (Npgsql.NpgsqlException ex)
{
    Console.Error.WriteLine($"Read-only replay could not connect to PostgreSQL: {ex.InnerException?.GetType().Name ?? ex.GetType().Name}.");
    return 3;
}

static DateTimeOffset ParseTimestamp(string timestamp) =>
    DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

sealed class ExportRow
{
    public long Id { get; set; }
    public int? Score { get; set; }
    public string? Title { get; set; }
    public string? ShortDescription { get; set; }
    public string PubDate { get; set; } = "";
    public string InsertDate { get; set; } = "";
    public string? SentDate { get; set; }
    public int NewsStatusId { get; set; }
    [JsonPropertyName("histories")]
    public string? Histories { get; set; }
}

sealed class ExportHistory
{
    [JsonPropertyName("status")]
    public int Status { get; set; }
    [JsonPropertyName("at")]
    public DateTimeOffset At { get; set; }
}
