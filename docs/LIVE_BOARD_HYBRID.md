# Varzesh3 hybrid live board

## Architecture (2026-12-04)

- Daily calendar: fetch yesterday, today and tomorrow once per Tehran calendar day, persist the validated snapshots; retry failed days only. No league allowlist.
- Fast live lane: every configured live interval (10 seconds by default), request the public JSON calendar for today once, merge only scores, status and minute for active/due matches, and never replace the daily fixture cache with a live response.
- Match detail lane: request public match JSON for active/due matches (goals, cards, substitutions). Requests run independently with bounded concurrency. An unavailable or incompatible API falls back to the visible match page.
- Supplementary lane: reuse one Playwright browser context and one tab per active match for statistics (possession, shots, shots on target, corners) and missing detail. Refresh tabs rather than create a new browser context every cycle. Close tabs when matches leave the live set and release the context on shutdown.
- The board worker merges completed tasks independently, prevents old match states from replacing newer states, preserves known details when a source fails, and updates the existing pinned rich Telegram message. No waiting for supplementary statistics before publishing scores.
- Time displayed is the last successful source fetch in Tehran time, never an invented heartbeat. Telegram flood limits and transient errors remain respected.

## Source and limitations

Public site JSON endpoints observed/documented by the community: `https://web-api.varzesh3.com/v2.0/livescore/today`, `/-1`, `/1`, and `/v2.0/football/matches/{matchId}`. These are not a guaranteed official API contract. SignalR/WebSocket support is not confirmed. The match JSON sample exposes events but not all statistics; DOM statistics are therefore retained.

## Verification

Check malformed/wrong match JSON, goal/card/substitution mapping, calendar date isolation, monotonic score/status merging, missing statistics, failure fallback, and unchanged single-message expandable board. Confirm response times and data freshness on Hostless after deployment. No GitHub Actions change is required.
