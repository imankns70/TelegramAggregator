# Ranking replay

Export recent rows from Neon SQL Editor as JSON with this read-only query:

```sql
SELECT n."Id", n."Score", n."Title", n."ShortDescription",
       n."PubDate", n."InsertDate", n."SentDate", n."NewsStatusId",
       COALESCE((SELECT json_agg(json_build_object('status', h."NewsStatusId", 'at', h."InsertDate"))
                 FROM "NewsHistory" h WHERE h."NewsId" = n."Id"), '[]'::json) AS histories
FROM "News" n
WHERE n."InsertDate" >= now() - interval '2 days'
ORDER BY n."InsertDate" DESC;
```

Then run `dotnet run --project tests/RankingReplay -- --json <export.json>`.
Alternatively, set `ConnectionStrings__DefaultConnection` and run the project with a day count (default: 3).
The database path opens a read-only transaction. Keep production exports outside the repository.

The replay compares ranking at 20-minute intervals using historical queue and send times. It excludes the first six hours of an export to provide a complete lookback for previously sent headlines. It does not simulate which articles the new ranker would have sent, and a different top choice does not establish editorial quality.
