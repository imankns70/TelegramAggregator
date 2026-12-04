# Varzesh3 hybrid live board

## Architecture (2026-12-04)

- Daily calendar: fetch yesterday, today and tomorrow once per Tehran calendar day, persist the validated snapshots; retry failed days only. No league allowlist.
- Fast live lane: every configured live interval (15 seconds by default), request the public JSON calendar for today once, merge only scores, status and minute for active/due matches, and never replace the daily fixture cache with a live response.
- Match detail lane: request public match JSON for active/due matches (goals, cards, substitutions). Requests run independently with bounded concurrency, at least 30 seconds apart per match to reduce API load. An unavailable or incompatible API falls back to the visible match page.
- Supplementary lane: reuse one Playwright browser context and one tab per active match for statistics (possession, shots, shots on target, corners) and missing detail. Refresh tabs rather than create a new browser context every cycle. Close tabs when matches leave the live set and release the context on shutdown.
- The board worker merges completed tasks independently, prevents old match states from replacing newer states, preserves known details when a source fails, and updates the existing pinned rich Telegram message. No waiting for supplementary statistics before publishing scores.
- Time displayed is the last successful source fetch in Tehran time, never an invented heartbeat. Telegram flood limits and transient errors remain respected.

## Source and limitations

Public site JSON endpoints observed/documented by the community: `https://web-api.varzesh3.com/v2.0/livescore/today`, `/-1`, `/1`, and `/v2.0/football/matches/{matchId}`. These are not a guaranteed official API contract. SignalR/WebSocket support is not confirmed. The match JSON sample exposes events but not all statistics; DOM statistics are therefore retained.

## Verification

Check malformed/wrong match JSON, goal/card/substitution mapping, calendar date isolation, monotonic score/status merging, missing statistics, failure fallback, and unchanged single-message expandable board. Confirm response times and data freshness on Hostless after deployment. No GitHub Actions change is required.

## Refresh resilience and live layout

The score feed has a minimum 15-second polling interval. Event JSON is polled no more often than every 30 seconds per active match; supplementary tabs remain independent. HTTP 429/403 responses pause direct API calls for at least five minutes (or longer if Retry-After requests it), HTTP 5xx for one minute, and network failures for 30 seconds. Logs record the actual status and cooldown, without claiming an upstream block without evidence. A failed fetch never advances the successful-fetch timestamp. API halftime/full-time transitions take precedence over older browser observations. Match cards use a stopwatch, separate chronological team event lines with player/assist/substitution names and a dedicated statistics section; recent events are marked inline rather than repeated. Names that are missing from the source are not invented.

## Independent final-match archive

Finished games from today and yesterday are collected by a dedicated single-job archival lane, not by the live detail or live statistics tasks. It gets final event JSON and the public match page using a separate browser context, verifies ID, date and final score, merges available event/player/statistics data into the existing persisted daily snapshot, and records completion separately for each source. A successful source is not fetched again after restart; incomplete/failed sources retry after ten minutes, with a minimum 60-second interval between archival jobs. The archival lane never advances the live freshness clock or modifies the score-only finished-match board layout.
