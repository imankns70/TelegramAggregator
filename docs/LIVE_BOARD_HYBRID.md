# Varzesh3 hybrid live board

## Architecture (2026-12-04)

- Daily calendar: load the saved snapshots and fetch each date independently. Keep yesterday and today after their first successful fetch of the Tehran day. Recheck tomorrow every 20 minutes for incomplete data or fixture changes. Persist validated snapshots without blocking live polling.
- Fast live lane: after today's calendar is available, check today's public JSON scoreboard every 20 seconds. Merge status, scores and minute into the saved fixtures while keeping the saved fixture schedule.
- If tomorrow's first calendar read fails and it has no saved snapshot, retry after one minute. Temporary API failures can use the visible calendar while direct API requests are paused.
- Match detail lane: request public match JSON for active/due matches (goals, cards, substitutions). Requests run independently with bounded concurrency, at least 30 seconds apart per match to reduce API load. An unavailable or incompatible API falls back to the visible match page.
- Supplementary lane: use one shared Playwright browser context and up to four concurrent match tabs. Close each tab when its fetch succeeds, fails, or exhausts its 15-second read budget, then let the next eligible match use the slot.
- The board worker merges completed tasks independently, prevents old match states from replacing newer states, preserves known details when a source fails, and updates the existing pinned rich Telegram message. No waiting for supplementary statistics before publishing scores.
- Daily promotion sends a silent message linking to the pinned board. The bot reserves the next send for 24 hours later per channel,
  and the reservation survives restarts. On upgrade, the first daily deadline is 24 hours after the last hourly reservation.
  A separate hosted worker handles promotion scheduling and its 20-second request budget independently of score updates and news publishing.
- Time displayed uses the completion of the latest successful source request in Tehran time, including checks with no changes. Request start timestamps are retained separately to prevent late responses from overwriting newer observations. Telegram flood limits and transient errors remain respected.

## Source and limitations

Public site JSON endpoints observed/documented by the community: `https://web-api.varzesh3.com/v2.0/livescore/today`, `/-1`, `/1`, and `/v2.0/football/matches/{matchId}`. These are not a guaranteed official API contract. SignalR/WebSocket support is not confirmed. The match JSON sample exposes events but not all statistics; DOM statistics are therefore retained.

## Verification

Check malformed/wrong match JSON, goal/card/substitution mapping, calendar date isolation, monotonic score/status merging, missing statistics, failure fallback, and unchanged single-message expandable board. Confirm response times and data freshness on Hostless after deployment. No GitHub Actions change is required.

## Refresh resilience and live layout

Event JSON is polled no more often than every 30 seconds per active match; supplementary tabs remain independent. HTTP 429/403 responses pause direct API calls for at least five minutes (or longer if Retry-After requests it), HTTP 5xx for one minute, and network failures for 30 seconds. Logs record the actual status and cooldown, without claiming an upstream block without evidence. A failed fetch never advances the successful-fetch timestamp. API halftime/full-time transitions take precedence over older browser observations. Match cards use a stopwatch, separate chronological team event lines with player/assist/substitution names and a dedicated statistics section; recent events are marked inline rather than repeated. Names that are missing from the source are not invented.

## Independent final-match archive

Finished games from today and yesterday are collected by a dedicated single-job archival lane, not by the live detail or live statistics tasks. It gets final event JSON and the public match page using a separate browser context, verifies ID, date and final score, merges available event/player/statistics data into the existing persisted daily snapshot, and records completion separately for each source. A successful source is not fetched again after restart; incomplete/failed sources retry after ten minutes, with a minimum 60-second interval between archival jobs. The archival lane never advances the live freshness clock or modifies the score-only finished-match board layout.

News queue cleanup evaluates highlight titles with the same .NET matcher as ingestion, in pages of 500 titles. It does not execute the .NET regex in PostgreSQL. News publication still requires `Worker__PublishingEnabled=true`, independently of `LiveBoardSettings__Enabled`.

Tomorrow calendar recovery: empty future-day results are provisional and never replace a saved schedule. Empty or failed tomorrow requests retry after one minute, including empty snapshots loaded after restart; valid nonempty schedules retain the twenty-minute refresh interval. Undated DOM empty markers cannot confirm a selected calendar day. Smoke checks reproduce empty-response data loss and verify retention, timeout recovery, restart scheduling, and rendered fixtures.

Live discovery runs every twenty seconds independently of full calendar loading, including startup and Tehran midnight. A successful live response can create today's initial match snapshot while the full calendar is still pending. Missing minutes in otherwise matching live heartbeats preserve the known minute and refresh the status confirmation instead of hiding the match as stale. Failed source requests do not advance the receipt clock.
