# BeatRelay

See your estimated rank on the map as you play.

BeatRelay compares your run with BeatLeader or ScoreSaber scores for the same map and difficulty.

**Beat Saber 1.40.8 · PC** · [Download the latest release](https://github.com/Relic-Forge/BeatRelay/releases/latest)

![BeatLeader loads the first scores and shows the desktop overlay, ScoreSaber expands during a break, and a miss drops the BeatLeader rank.](docs/images/BeatRelay-showcase.gif)

## Features

- **Live leaderboard**: Compare your accuracy, PP, and score with the players above and below you.
- **Leaderboards**: Choose BeatLeader or ScoreSaber (and its realms, like PPv3).
- **Automatic expansion**: Keep the overlay compact during gameplay and show more players during breaks and pauses.
- **Desktop overlay**: Give viewers a separate leaderboard that uses your Breaks layout and animates rank changes.

## Installation

BeatRelay only needs **BSIPA** and **BeatSaberMarkupLanguage (BSML)** to run on 1.40.8. The BeatRelay ZIP contains only `Plugins/BeatRelay.dll`.

1. Close Beat Saber and [download the latest BeatRelay ZIP](https://github.com/Relic-Forge/BeatRelay/releases/latest).
2. In BSManager, open your installation's **Mods** tab and drag the ZIP into it. For a manual install, extract the ZIP into the folder containing `Beat Saber.exe`.
3. Start Beat Saber and open **BeatRelay** from the mod menu.

**Upgrading from 0.1.1**: BeatRelay migrates your settings on first launch and removes the retired Big Rank and Dynamic PP/Score preferences. Back up `UserData/BeatRelay.json` first if you plan to roll back (but why would you?). Leave existing files in `Libs` alone since other mods may use them.

## Frequently asked questions

### Do I need BeatLeader or ScoreSaber installed?

No. BeatRelay reads leaderboard data directly over the internet. You only need the corresponding leaderboard installed to submit scores.

### Why does my rank sometimes take a moment to settle?

If your accuracy changes quickly or you skip ahead in a replay, BeatRelay may need to load more scores to find your new rank. This can take longer on popular maps.

### Does the preview show my Counters+ layout?

If you have Counters+ installed, **Preview in game** shows its built-in counters in their configured positions. Third-party counters aren't included in the preview.

### Can BeatRelay trigger rate limits?

It can, but it usually doesn't happen. BeatRelay already spaces out leaderboard requests. The **Update rate** setting under **Extra** controls how often the overlay refreshes. A shorter interval can lead to more frequent requests.

## License

BeatRelay is available under the [MIT License](LICENSE).
