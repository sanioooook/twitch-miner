# TwitchMiner

Twitch channel points and drops miner in .NET 10 (Native AOT). It is a rewrite of the
ideas behind [Twitch-Channel-Points-Miner-v2](https://github.com/rdavydov/Twitch-Channel-Points-Miner-v2),
with drops progress that works after Twitch's October 2026 change and channels that can be
added or removed while it runs.

> Automating Twitch watching is against Twitch's Terms of Service. Use at your own risk.

## What works (phase 1)

- Login as the Twitch Android app (browser link, paste the address back), token kept in `data/auth.json`
- Channels from config and/or from your follows, blacklist
- **Hot reload:** edit `config.json` and channels are added/removed without a restart
- PubSub: points earned, bonus chest auto-claim, stream up/down, raids, moments
- Watching up to 2 channels by priority (`Streak`, `Drops`, `Order`, `Subscribed`, `PointsAscending`, `PointsDescending`)
- "Playback" through HLS: the media playlist is polled every ~6 s and every new segment
  gets a HEAD request, which is what Twitch now requires for drops progress. No video is downloaded.
- `minute-watched` events once a minute (watch-time points, watch streak)
- Drops: progress log and auto-claim from the inventory, instant claim on the PubSub `drop-claim` event
- **Drops by category** (`drops.games`): the miner reads the active campaigns for the listed games,
  takes one of your channels if it counts, otherwise searches the game's category with the
  "Drops enabled" filter (respecting campaigns limited to specific channels), checks that Twitch
  really lists the campaign for that channel, and switches when it goes offline, changes game or
  the drops are done. Campaigns whose game account isn't linked are skipped (and the link is logged).
- Log files: `data/logs/miner-YYYY-MM-DD.log`, kept 14 days

## Planned

1. Predictions (betting strategies), chat presence (IRC), community goals
2. Telegram notifications, web dashboard with points history
3. Run hidden in the background on Windows (tray icon or service)

## Run

```powershell
dotnet run --project src/TwitchMiner -- --config run/config.json
```

Copy `src/TwitchMiner/config.example.json` to `run/config.json` first. On the first start the
console prints a login link: open it in a browser where you are signed in to Twitch, and when it
lands on twitch.tv paste the full address (it contains `#access_token=`) into the console.
Without a console (Docker), save that address into `data/login.txt` instead.

Release build (one self-contained exe, ~15 MB):

```powershell
dotnet publish src/TwitchMiner -c Release -r win-x64 -o publish
```

## Docker

```powershell
docker compose run --rm twitch-miner   # first time: shows the activation code
docker compose up -d
```

`./run` is mounted as `/config` (config.json + data/).

## Traffic

The miner never downloads video: playlists and HEAD requests only, roughly a few MB per
hour per watched channel.
