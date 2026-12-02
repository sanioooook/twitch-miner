# TwitchMiner

Twitch channel points and drops miner in .NET 10 (Native AOT). It is a rewrite of the
ideas behind [Twitch-Channel-Points-Miner-v2](https://github.com/rdavydov/Twitch-Channel-Points-Miner-v2),
with drops progress that works after Twitch's October 2026 change and channels that can be
added or removed while it runs.

> Automating Twitch watching is against Twitch's Terms of Service. Use at your own risk.

## What works (phase 1)

- Login via the Android TV device code flow (`twitch.tv/activate`), token kept in `data/auth.json`
- Channels from config and/or from your follows, blacklist
- **Hot reload:** edit `config.json` and channels are added/removed without a restart
- PubSub: points earned, bonus chest auto-claim, stream up/down, raids, moments
- Watching up to 2 channels by priority (`Streak`, `Drops`, `Order`, `Subscribed`, `PointsAscending`, `PointsDescending`)
- "Playback" through HLS: the media playlist is polled every ~6 s and every new segment
  gets a HEAD request, which is what Twitch now requires for drops progress. No video is downloaded.
- `minute-watched` events once a minute (watch-time points, watch streak)
- Drops: progress log and auto-claim from the inventory

## Planned

1. **Drops by category:** pick games, the miner finds live channels with drops enabled
   in that category and switches between them
2. Predictions (betting strategies), chat presence (IRC), community goals
3. Telegram notifications, web dashboard with points history

## Run

```powershell
dotnet run --project src/TwitchMiner -- --config run/config.json
```

Copy `src/TwitchMiner/config.example.json` to `run/config.json` first. On the first start the
console prints a code: open https://www.twitch.tv/activate and enter it.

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
