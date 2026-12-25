<img align="right" width="88" src="https://raw.githubusercontent.com/TheIntroDB/.github/main/integrations/jellyfin.png" alt="Jellyfin">

[![Jellyfin 12%2B](https://img.shields.io/badge/Jellyfin-12%2B-00A4DC?style=flat-square&logo=jellyfin&logoColor=4ade80&labelColor=0d0d0d)](https://jellyfin.org)
[![License](https://img.shields.io/github/license/TheIntroDB/jellyfin-plugin?style=flat-square&logo=gnu&logoColor=4ade80&label=License&labelColor=0d0d0d&color=038939)](https://github.com/TheIntroDB/jellyfin-plugin/blob/main/LICENSE)
[![Listed on JellyWatch Hub](https://jellywatch.app/hub/theintrodb/badge.svg)](https://jellywatch.app/hub/theintrodb)

[![Stars](https://img.shields.io/github/stars/TheIntroDB/jellyfin-plugin?style=flat-square&logo=github&logoColor=4ade80&label=Stars&labelColor=0d0d0d&color=038939)](https://github.com/TheIntroDB/jellyfin-plugin/stargazers)
[![Issues](https://img.shields.io/github/issues/TheIntroDB/jellyfin-plugin?style=flat-square&logo=github&logoColor=4ade80&label=Issues&labelColor=0d0d0d&color=038939)](https://github.com/TheIntroDB/jellyfin-plugin/issues)
[![Last commit](https://img.shields.io/github/last-commit/TheIntroDB/jellyfin-plugin?style=flat-square&logo=git&logoColor=4ade80&label=Last%20commit&labelColor=0d0d0d&color=038939)](https://github.com/TheIntroDB/jellyfin-plugin/commits)
[![Discord](https://img.shields.io/discord/1457550295742812307?style=flat-square&logo=discord&logoColor=4ade80&label=Discord&labelColor=0d0d0d&color=038939)](https://discord.com/channels/1457550295742812307/1457550298255200380)

### TheIntroDB – Jellyfin Plugin

---

This plugin integrates [TheIntroDB API](https://api.theintrodb.org) with Jellyfin’s **Media Segments** feature. It fetches intro, recap, credits, and preview timestamps (API v4) and exposes them as Jellyfin media segments so clients can show skip buttons.

**Requirements:** Jellyfin 12+. **TVDB metadata is recommended**: TVDB is TheIntroDB's identity, and it is what lets series with a non-default display order (DVD, alternate, absolute, …) resolve to the correct episode. TMDB and IMDb ids still work as fallbacks.
([10.11.6+ version](https://github.com/TheIntroDB/jellyfin-plugin/releases/tag/v1.0.7.4))

**Important:** Segments are **not** fetched when you press play. They are filled when the **Media segment scan** task runs (manually or on its schedule). Until that task has run for your library, skip intro/outro will not appear.

**Troubleshooting (no segments):** See the Metadata Requirements and Installation sections below.

---

## Installation

### Option A: Add repository (automatic updates)

1. In Jellyfin: **Dashboard → Plugins → Repositories → Add**.
2. Add this repository URL:
   `https://raw.githubusercontent.com/TheIntroDB/jellyfin-plugin/main/manifest.json`
3. Go to **Catalog** and install **TheIntroDB**.
4. Jellyfin will notify you when updates are available.
5. Configure at **Dashboard → Plugins → TheIntroDB** (optional API key, enable/disable segment types).
6. Run **Dashboard → Scheduled Tasks → Media Segment Scan** and click the **Play** button (▶) to populate segments.

### Option B: Manual install

It's recommended to use the repository. Manual installations don't automatically update!

1. Download the latest plugin from the [Releases](https://github.com/TheIntroDB/jellyfin-plugin/releases) page.
2. Extract `TheIntroDB.zip` into your Jellyfin plugins folder:
   - **Linux/macOS:** `~/.local/share/jellyfin/plugins/` or `$HOME/Library/Application Support/jellyfin/plugins/`
   - **Windows:** `%LocalAppData%\jellyfin\plugins\`
Ensure that `TheIntroDB/` folder contains `TheIntroDB.dll`
3. Restart Jellyfin.
4. Configure at **Dashboard → Plugins → TheIntroDB** (optional API key, enable/disable segment types).
5. Run **Dashboard → Scheduled Tasks → Media Segment Scan** and click the **Play** button (▶) to populate segments. Skip intro/outro buttons will appear in clients once the scan has run for your library.

---

### Metadata Requirements

**TVDB is recommended.** The plugin addresses media by TVDB id when one is available, then falls back to TMDB, then IMDb.

The series' **display order** is sent with every episode lookup, so a show whose files follow a non-default order (e.g. Futurama under `alternate`, or any series set to DVD/absolute order) is looked up by the numbers you actually have — not another order's. The episode's own TVDB id is sent as well, which pins the exact episode record. Series with a non-default order but no TVDB id are skipped and logged once, because no other id can express the order; adding TVDB metadata to the series fixes it.

IMDb and TMDB ids are less accurate for TV episodes: those requests are always read in that provider's numbering.

**Year-based season numbers work.** Some series (e.g. *Tagesschau*) number their seasons by year, so Jellyfin passes a season such as `2024` to the API, which accepts a season up to `9999`. If the API a server talks to still caps a season at `1000` (an older deployment), those episodes are refused with `Invalid season. Must be between 0 and 1000`: the plugin then says so once per series instead of once per episode, stops re-asking for them until Jellyfin restarts, and keeps the segments it already has rather than deleting them.

### Customizing Skip Button

You can use the File Transformation plugin to adjust the delay and timeout of Jellyfin's segment skip button.

- Plugin repo: https://github.com/IAmParadox27/jellyfin-plugin-file-transformation

Easiest way to install:

- Add as a plugin source repository to your Jellyfin server.
`https://www.iamparadox.dev/jellyfin/plugins/manifest.json`
- Find "File Transformation" in the Catalog and install it.

## Configuration

TheIntroDB plugin includes some configuration options to adjust and improve your experience.

- **API Key**: You can enter your TheIntroDB API key to fetch your submissions even if they're still pending and prioritize yours in the averaging calculation. It also moves requests to the signed-in rate limits (120 requests per 10 s, 100,000 lookups per day instead of 30 and 5,000), which is what lets a full library scan finish in one run. The settings page validates the key server-side and shows your TheIntroDB contribution stats when the token is valid.
- **Selected Libraries And Shows**: Optionally limit the Media Segment Scan task from the plugin settings page. You can browse Jellyfin libraries, whitelist an entire library/folder, or pick individual series. When a filter is active, the plugin only fetches segments for items inside those selected libraries or for the selected shows.
- **Segment Toggles**: (All enabled by default) You can disable each segment individually so they're not applied when fetching.
- **Ignore Media That Already Has Segments**: (Enabled by default) Prevent refetching of media that already has segments. This is recommended for large libraries. Only segments the library serves count: a provider disabled in the library does not block TheIntroDB.
- **Refresh After (Days)**: (30 by default) Items with segments from TheIntroDB are fetched again after this many days, so corrected submissions arrive. Segments of other providers are never replaced. 0 never refreshes.
- **Retry Recently Aired Episodes After (Days)**: (2 by default) An item TheIntroDB has no data for is skipped for 14 days, except when it aired in the last 14 days: those are looked up again after this many days, since submissions for a new episode usually arrive in the days after it airs rather than before you watch it. 0 always waits the full 14 days.
- **Empty Answers Are Cached Too**: An answer with no usable segments counts as "no data" just like a 404, so an episode with nothing submitted yet is not requested again on every scan. Answers that only hold segments for types you disabled, or that the item's runtime filtered out, are not cached. An empty answer is remembered for the exact lookup that produced it (ids, duration, and whether an API key was sent), so another copy of the episode, this item after a runtime correction, or the same item after you save a key are still looked up.
- **Changing The Retry Interval**: The interval applies to entries recorded after you save it. Entries already in the not-found cache keep the expiry they were written with (up to 14 days) until they lapse, so use **Clear not-found cache** if a new interval should apply right away.

---

## Development

### Prerequisites

- [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Build Commands

```bash
dotnet build
```

### Quick Test Loop

1. Build: `dotnet build`
2. Copy: `cp TheIntroDB/bin/Debug/net10.0/TheIntroDB.dll ~/.local/share/jellyfin/plugins/TheIntroDB/` (adjust path for your OS)
3. Restart Jellyfin

## License

**GNU General Public License v3.0 or later** (`GPL-3.0-or-later`) — see [LICENSE](LICENSE) for the full text.

> This program is free software: you can redistribute it and/or modify it under the
> terms of the GNU General Public License as published by the Free Software
> Foundation, either version 3 of the License, or (at your option) any later version.
>
> This program is distributed in the hope that it will be useful, but WITHOUT ANY
> WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
> PARTICULAR PURPOSE. See the GNU General Public License for more details.

Every source file carries `SPDX-License-Identifier: GPL-3.0-or-later`. The "or later" grant is deliberate: it lets the project adopt a future GPL version without re-licensing from every contributor.

---

--

<p align="center">
  <a href="https://theintrodb.org"><img src="https://raw.githubusercontent.com/TheIntroDB/theintrodb-assets/main/badge.png" alt="TheIntroDB" width="44" height="44"></a>
  <br><br>
  <sub><b>TheIntroDB</b> · community-submitted intro, recap, credits and preview timestamps for your media server<br>
  <a href="https://theintrodb.org">theintrodb.org</a> · <a href="https://github.com/TheIntroDB">GitHub</a> · <a href="https://discord.com/channels/1457550295742812307/1457550298255200380">Discord</a></sub>
</p>
