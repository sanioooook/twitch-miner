# TwitchMiner

A Twitch drops and channel points miner written in .NET 10. **Pick a game, and it finds the
streamer by itself:** it searches the game's category for a live channel whose drops really count,
watches it, claims every drop, and moves on to another channel when the stream ends or changes game.
No list of streamers to keep, and no video is downloaded.

It also collects everything else Twitch gives viewers:

- channel points on your own channels: watching, bonus chests, watch streaks, raids and moments
  (drops that come from watching them are claimed too);
- optional bets on predictions, with presets, results per channel and strategy, a daily loss limit
  and a pause after a losing streak;
- notifications in Telegram, Discord or any webhook: drop claimed, bet won or lost, login needed...
- a local web dashboard with charts and settings, in 13 languages;
- several Twitch accounts in one process.

![Dashboard: points chart with bets and watch streaks, channels, drop campaigns](docs/images/dashboard-stats.png)

It started as a rewrite of
[Twitch-Channel-Points-Miner-v2](https://github.com/rdavydov/Twitch-Channel-Points-Miner-v2)
(Python), with drops progress that works after Twitch's October 2026 change.

> Automating Twitch watching is against Twitch's Terms of Service. Use at your own risk: see
> [Risks](#risks) before you start.

## Download and run

No .NET or anything else to install: every release is one ready-to-run file.

1. Open the **Releases** page of this repository and download the archive for your system:

   | System | File |
   |---|---|
   | Windows | `TwitchMiner-win-x64.zip` |
   | Linux (PC, server) | `TwitchMiner-linux-x64.tar.gz` |
   | Linux on ARM (Raspberry Pi 4/5, 64-bit OS) | `TwitchMiner-linux-arm64.tar.gz` |
   | macOS (Apple Silicon) | `TwitchMiner-osx-arm64.tar.gz` |

   Numbered releases (`v1.2.3`) are the stable ones. `latest` is built automatically from every change
   and may be less tested.
2. Unpack it into a folder of its own and start `TwitchMiner.exe` (Windows) or `./TwitchMiner`
   (Linux, macOS). Windows may warn that the app is unknown: "More info", then "Run anyway".
   On macOS, if it refuses to open, run `xattr -d com.apple.quarantine TwitchMiner` once.
3. On the first start it creates `config.json` next to itself and opens the dashboard at
   <http://localhost:5012/> (on Linux and macOS open that address yourself).
4. **Log in.** The console and the dashboard show a link. Open it in a browser where you are signed
   in to Twitch. When the page lands on twitch.tv, copy the whole address (it contains
   `#access_token=`) and paste it into the dashboard box or the console. The token is saved in
   `data/auth.json`, so this happens only once.
5. Add channels and drop games on the dashboard's **Settings** tab. That's it.

Keep the console window open while it mines; Ctrl+C stops it. Everything the miner keeps (config,
token, history, logs) stays in that folder.

### Docker

There is a ready image for x64 and ARM64 (Raspberry Pi 4/5): `ghcr.io/sanioooook/twitch-miner`.
Put this `docker-compose.yml` into a folder of its own:

```yaml
services:
  twitch-miner:
    image: ghcr.io/sanioooook/twitch-miner:latest
    container_name: twitch-miner
    restart: unless-stopped
    # user: "1000:1000"
    volumes:
      - ./run:/config
    environment:
      TWITCHMINER_dashboard__host: "+"
    ports:
      - "127.0.0.1:5012:5012"
```

Start it with `docker compose up -d`, open <http://localhost:5012/> on the same machine and log in there
(steps 4 and 5 above). Config, token, history and logs are kept in the `run` folder.

- **Tags:** `latest` is the newest numbered release, a number (`0.1.4-beta`) stays on that release,
  `edge` is built from every change and may be less tested.
- **Without root:** uncomment `user:` with your own user and group id (`id -u`, `id -g`) and create the
  `run` folder yourself before the first start. If Docker creates it, it belongs to root and the miner
  stops with "Permission denied".

### Updating

Docker: `docker compose pull`, then `docker compose up -d`. For the downloaded program:


The miner writes its version to the log at start, and checks GitHub for a newer build then and every
6 hours (turn it off with `"checkUpdates": false`). The dashboard shows both versions at the bottom of
the settings, with a button to check right away. To update, stop the miner and run the
script next to it: `update.cmd` on Windows, `./update.sh` on Linux and macOS. It downloads the
newest build of the same kind (numbered release or `latest`) and replaces the program; your
`config.json` and `data` folder stay as they are. Or download the archive again and unpack it over
the old folder.

## Risks

Read this before you use it, especially on an account you care about.

- **Your account can be banned.** The miner talks to Twitch's private API the way the Twitch app
  does, and watching without a person is against the Terms of Service. It only does what a viewer
  can do (it never writes in chat), but that is no guarantee. Use a second account if losing the
  main one would hurt.
- **Twitch can break it at any time.** The private API changes without notice. A daily check in
  this repository notices most of these changes, but until a fixed version is out, parts of the
  miner (usually drops or bets) may stop working.
- **Bets spend your points.** Predictions are off unless you turn them on, and a strategy is no
  promise of winning. Set a [daily loss limit](#predictions-bets).
- **The dashboard has no password.** With the default `dashboard.host` (`localhost`) only this
  computer can open it. With `"+"` (all interfaces) anyone who can reach the port can change your
  settings: use that only on a trusted home network, never on a server open to the internet. The
  included `docker-compose.yml` publishes it on `127.0.0.1` only.
- **The release files are not signed.** Windows and macOS warn about unknown programs; the build
  is made by GitHub Actions from the code in this repository, and you can build it yourself (see
  below).

## Run from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

1. Copy `src/TwitchMiner/config.example.json` to `run/config.json` and put your channels in it
   (or leave the list empty and add them later on the dashboard).
2. Start it:

   ```powershell
   dotnet run --project src/TwitchMiner -- --config run/config.json
   ```

3. **First login.** The console prints a link. Open it in a browser where you are signed in to
   Twitch. When the page lands on twitch.tv, copy the whole address (it contains
   `#access_token=`) and paste it into the console, or into the box on the dashboard. The token
   is saved in `data/auth.json`, so this happens only once.
4. Open the dashboard at <http://localhost:5012/>.

Stop it with Ctrl+C. Everything the miner keeps (token, history, logs) is in the `data` folder
next to the config.

## How it works

### Channel points

- Up to **2 channels are watched at once**. Which ones is decided by the **watch priority**
  (`priority` in the config, or the list on the Settings tab). The rules are tried from the top,
  and each one puts a live channel it finds into a free slot:

  | Rule | Picks |
  |---|---|
  | `Drops` | the channel the drops hunter is farming |
  | `Streak` | a channel whose stream just started, so the watch-streak bonus is still unclaimed |
  | `Order` | your channels in the order of the list |
  | `Subscribed` | channels where you are subscribed (they give more points) |
  | `PointsAscending` / `PointsDescending` | the channel with the fewest / most points |

- Every other live channel still gets bonus chests, raids and moments; it just doesn't earn
  watch-time points.
- Watching means fetching the stream's playlist every few seconds and checking each new video
  segment exists (HEAD request). Twitch needs that to count drops. No video is downloaded:
  about 6-7 MB per hour per watched channel.

### Drops

List the games in `drops.games` (or on the Settings tab). The miner then:

1. reads the active drop campaigns for those games, in the order you listed them;
2. uses one of your own channels if it streams that game with drops, otherwise searches the
   game's category for a live channel with drops enabled;
3. checks that Twitch really credits that campaign on that channel;
4. claims each drop as soon as it's ready;
5. moves on by itself when the streamer goes offline, switches game or turns drops off (noticed
   within 2-3 minutes), when the campaign ends, or when a higher game in your list gets a channel.

Drops progress at most one minute per minute, on one channel at a time. That is Twitch's limit.
Campaigns for a game account you haven't linked are skipped (the link is logged).

Without any games listed, drops still progress while the miner watches your own channels, for
whatever game they stream, and are claimed when ready. To stop that, switch off "Drops" for a
channel or in the defaults.

### Predictions (bets)

Off by default. Turn on "Bets" for a channel (or for all channels in the defaults) and pick a
preset:

| Preset | What it does |
|---|---|
| Careful | 2% of the balance, at most 5,000, on the outcome most people chose; only while you have 20,000+ |
| Balanced | 5%, at most 20,000, crowd favourite unless the vote is close, then the higher odds |
| Aggressive | 10%, at most 50,000, follows the single biggest bettor |

Under "Fine-tune" every value can be changed: strategy (`MostVoted`, `HighOdds`, `Percentage`,
`SmartMoney`, `Smart`, `Number1`..`Number8`), percentage, maximum, minimum balance, when to bet
(seconds before the end, seconds after the start or a share of the time), "never bet more than
the biggest bettor", and an optional filter. The dashboard shows one sentence saying what the bot
will do with the current settings. Wins and losses are logged and shown on the chart; the Statistics
tab adds them up per channel and per strategy (for bets made before v0.2.0 the strategy is unknown).

Two limits, per channel or in the defaults, both off (`0`) unless you set them:

- **Max loss per day** (`dailyLossLimit`): the channel is never down more than this many points in a
  day. Wins of the same day give room back, bets without a result yet count as lost, and the last bet
  is made smaller to fit. The day starts at midnight, local time (UTC in Docker unless `TZ` is set).
- **Pause after losses in a row** (`pauseAfterLosses`): after that many lost bets in a row there are no
  bets on the channel for `pauseHours` (12 by default). Refunds don't count either way.

Both are worked out from the saved history, so restarting the miner doesn't reset them.

### Notifications

Settings tab, "Notifications". Fill in any of the three; the "Send a test" button checks it right away.

- **Telegram:** create your own bot with [@BotFather](https://t.me/BotFather), send the bot any message
  and paste its token. Leave the chat ID empty: the test finds the chat that wrote to the bot last (check
  the name it shows).
- **Discord:** channel settings, Integrations, Webhooks, Copy Webhook URL.
- **Webhook:** any URL that takes a POST with JSON, for example Home Assistant or n8n:

  ```json
  { "event": "betResult", "type": "betWon", "account": null, "channel": "streamer",
    "title": "streamer: won 1,200 on \"Yes\"", "text": "Will they win?",
    "data": { "channel": "streamer", "points": "1,200", "outcome": "Yes" }, "time": "2026-12-27T10:00:00Z" }
  ```

You choose what to send. On by default: drop claimed, bet result, bets stopped by a limit, Twitch login
needed, new version. Off by default: stream started, bet placed, your name mentioned in chat. Messages
come in the language of the dashboard, and one setup covers all accounts. If a service is down, a message
is tried again for about 12 minutes.

The token and the URLs are kept in `config.json` as plain text and are never shown by the dashboard again.

### Chat

The miner can sit in a channel's IRC chat (read only, it never writes): `Always`, `Online`,
`Offline` or `Never`. Messages that mention you are printed in the console.

## Dashboard

<http://localhost:5012/> (only reachable from this computer by default).

- **Statistics:** points chart per channel with watch-streak and bet markers, live status of
  every channel, bet results per channel and strategy, drop campaign progress.
- **Settings:** search Twitch for a streamer and add them, drag channels to reorder them, remove
  them, switch a channel off completely (it stays in the list) or only some features (watching,
  streak, bonus, moments, raids, drops, bets, chat), bet settings, defaults for all channels, drop
  games picked from Twitch's game search, watch priority, notifications. Changes are saved into `config.json` and
  apply right away, no restart.
- **Accounts:** add or remove Twitch accounts and switch between them.
- **Language:** English, Українська, Русский, Deutsch, Français, Español, Italiano, Polski,
  Português, Türkçe, 日本語, 中文, 한국어.

Saving from the dashboard rewrites `config.json`, so comments in it are lost; the original is
kept once as `config.json.bak`.

![Dashboard settings: defaults, channels with their own settings, drop games, watch priority](docs/images/dashboard-settings.png)

The screenshots use made-up channels and numbers.

## Several accounts

All accounts run in one process and one console. Add one on the dashboard (Settings, Accounts)
or in the config:

```json
"accounts": [ { "name": "second" } ]
```

Each account gets its own folder `accounts/<name>/` with its own `config.json` (channels, drops,
bets) and its own token and history. The login link for a new account shows up in the console and
on the dashboard; sign in to Twitch with that account first, or use a private window. With more
than one account, every console line starts with the account name.

## Configuration

`src/TwitchMiner/config.example.json` documents every option with comments. The file is re-read
when you save it, so channels and settings change without a restart. The main parts:

| Key | Meaning |
|---|---|
| `channels` | your channels, in priority order, each with optional `settings` and `enabled` |
| `followers` | also mine every channel you follow |
| `blacklist` | channels never to mine |
| `priority` | watch priority rules (see above) |
| `drops` | `games` to farm drops for, `requireLinkedAccount` |
| `defaults` | settings for channels that don't set their own |
| `dashboard` | `enabled`, `host` (`localhost`, or `"+"` for the network, see [Risks](#risks)), `port` |
| `notifications` | `telegram`, `discord`, `webhook`, which `events` to send, `language`; only in the main config |
| `checkUpdates` | look for a newer version on GitHub (default `true`) |
| `accounts` | extra Twitch accounts |
| `console` | `emoji: false` for plain text |
| `Logging` | detail level of the file log (`Debug` adds network and per-minute drop details) |
| `version` | format of the file; leave it as it is |

If a later version changes the file format, the miner upgrades your config on start: the old file
is kept as `config.json.v1.bak` (and so on) and the log says what was changed. Settings the miner
doesn't know (typos, or options from a newer version) are listed in the log with their place, for
example `channels[2].settings.wach`, and ignored.

Daily log files go to `data/logs/miner-YYYY-MM-DD.log` and are kept 14 days.

History from the Python miner (`analytics/*.json`) can be imported: the files use the same keys
and go into `data/analytics/<login>.jsonl`.

## Build and run elsewhere

One self-contained exe (Native AOT, about 15 MB):

```powershell
dotnet publish src/TwitchMiner -c Release -r win-x64 -o publish
```

Docker image from this source instead of the [ready one](#docker) (`./run` is mounted as `/config`, the
dashboard is at <http://localhost:5012/> on this machine only):

```powershell
docker compose up -d --build
```

To update a build from source, run `git pull` and build it again (Docker: `docker compose up -d --build`).
Such builds have the version `0.0.0-local` plus the commit they were made from.

Without a console (Docker), paste the login address into `data/login.txt` instead, or use the
dashboard.

## Tests

```powershell
dotnet test tests/TwitchMiner.Tests
```

The tests cover everything that works without Twitch: which channels get watched, drop campaigns,
bet decisions, amounts, limits and results, notifications, config files, chart history, dashboard
security checks, search parsing,
and that all dashboard languages have every key. GitHub Actions runs them before every build; a
failing test stops the release.

Three tests talk to the real Twitch (channel search, game search, and whether Twitch still knows
every request the miner sends), to notice when Twitch changes its API. GitHub Actions runs them daily; locally they are
skipped unless you ask for them:

```powershell
$env:TWITCHMINER_LIVE_TESTS = "1"; dotnet test tests/TwitchMiner.Tests --filter "Category=Live"
```

## Planned

- Running hidden in the background on Windows (tray icon, start with the system)
- Community goals
- Import of settings from the Python miner

## License

[GPL-3.0](LICENSE). You may use, change and share the miner; if you publish a changed version, its
source code must be published under the same license.
