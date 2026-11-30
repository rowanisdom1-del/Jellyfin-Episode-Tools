
# Episode Tools (Jellyfin 12 plugin)

> **4.0.0.0 is in BETA** — feature-complete and CI-tested, but new. Please report issues.
> Install the **4.0.0.0 beta** release for the new subtitle fetcher (see below).

A Jellyfin plugin that keeps an anime/series library tidy: it renames episodes, losslessly
remuxes MKV to MP4, repairs wrong subtitle defaults (the classic "opening lyrics instead of
dialogue" problem), audits the library for duplicates, and reports everything in dashboard
pages instead of raw logs.

Everything runs under **Dashboard > Scheduled Tasks > Episode Tools** — nine tasks, each
with a Run button:

1. **Rename episodes: preview** (changes nothing)
2. **Rename episodes** — `Show - S01E02 - Title.mkv`, subtitle language tags kept
3. **Convert MKV to MP4: preview** (changes nothing)
4. **Convert MKV to MP4 (lossless)** — stream copy, no re-encoding, output verified
5. **Check subtitles** (auto-runs every 3 days) — flags signs/songs/lyrics tracks,
   lyrics-heavy content (♪ ratio) and broken timing (subtitles flashing < 0.8s)
7. **Re-convert MKV to MP4 (replaces existing .mp4)** — apply new settings/preferences to
   already-converted episodes; replaces the old file only after verification
7. **Audit library** — duplicate episodes (same show/season/episode in multiple files) and
   the largest video files
8. **Scan intros & outros (fast)** — fingerprints the first and last few minutes of every
   episode, prefers frame-exact embedded chapters (OP/ED markers), votes season-wide on the
   rest, and serves everything as skippable media segments
9. **Repair MP4s for mobile playback (lossless)** — checks every .mp4 for mobile Direct-Play
   problems (moov at end, hev1 tag, bin_data streams) and repairs them with a lossless
   stream-copy re-mux (faststart + hvc1, no re-encoding)

## Dashboard pages

One plugin page under **Dashboard > Plugins** (next to the other plugins), Moonbase-style:
a left sidebar of tabs, a settings search box, and a sticky Save bar.

| Tab | What you get |
|---|---|
| **Settings** | Up to 5 rename folders, up to 5 scan folders, delete-originals, audio-to-AAC, faststart (off = ~2x faster conversion), drop signs/songs tracks, minimum free space guard, **auto-repair new MP4s** (faststart + hvc1 for mobile Direct Play) |
| **Shows** | Every show with episode counts, .mkv-to-convert count and subtitle languages found — plus **per-show default subtitle and audio language** dropdowns, applied at the next conversion — plus an **Anime Preset** button that sets Japanese audio (ja) + English dialogue subs (en) for every show in your series folders in one click — plus **Skip segments** dropdown (All / Intros only / Intros+Outros) per show |
| **Report** | Every .mkv that could not be converted, and exactly why |
| **Sub Check** | Subtitle problems per episode: default track is a signs/songs/lyrics track, lyrics-heavy content, ultra-short cues — plus **Fix All Wrong Default Subs** and **Repair All Mobile MP4s** batch buttons that process every finding in the latest report sequentially |
| **Intros** | Skippable openings, outros, recaps and previews found by the fast scanner: Scan now / Stop, per-show **Scan show** buttons, live progress, a per-season results table with **Source badges** (override / chapter / fingerprint / skipped with the reason), per-episode **manual override editing** with a whole-season option, and **Recap / Preview** columns for chapter-derived segments |
| **Audit** | Duplicate episodes and the largest files, grouped and readable — with **move to trash + restore** instead of plain delete — plus **dry-run summary** showing what each action would do |

## What the intro/outro scanner does

- **Chapter-first:** episodes with embedded OP/ED chapters get frame-exact boundaries from
  the container — no fingerprinting, no snapping, and they work even in single-episode
  seasons. Chapterless episodes fall back to fingerprint matching.
- **Recap and preview chapters:** chapters named "recap", "previously", "preview" or "next
  episode" are mapped to Jellyfin `MediaSegmentType.Recap` / `MediaSegmentType.Preview` and
  appear in the Intros table alongside their intro/outro rows.
- **Consensus voting:** pairwise matches are clustered and voted on season-wide, so recaps,
  OVAs and specials cannot poison the whole season. Episodes with different cold-open
  lengths keep their own coordinates, a chained recap/cold-open is recognized and the real
  opening wins, and mid-season OP swaps (two-cour shows) are detected automatically.
- **Bounded refinement:** intro ends and outro starts are snapped to silence only within
  ±1.5s of the fingerprinted boundary; an ambiguous fade/cut gets a visual black-frame
  refinement instead. Chapter boundaries are never adjusted.
- **Provenance:** every row shows where its result came from — manual override, embedded
  chapter, fingerprint (with the vote count), or skipped (with the reason).
- **Per-show control:** rescan just one show, or set a manual override for one episode or a
  whole season at once.
- **Playback guard:** scans and conversions pause automatically while something is
  playing, and resume when the library is idle.

## How conversions work

- Video and audio are **copied, not re-encoded** — quality stays identical.
- Text subtitles become `mov_text`; image-based (PGS/VobSub) tracks are skipped with a note.
- **Safety checks on every output:** track counts, duration within 1%, plausible size — the
  `.mp4` is only kept when verification passes; the `.mkv` is untouched unless you enable
  deleting.
- **Track selection:** per-show language preferences and signs/songs filtering are applied
  during the remux; the first matching audio/subtitle track is flagged as the player default.
  A language filter that matches nothing keeps everything — it never silently removes all
  subtitles or all audio. **One-click fix** on the Sub Check page re-muxes an already-
  converted file so the right track becomes default (the original is archived in the trash).
  Chapter tracks are never carried into MP4s (they are what becomes the `bin_data` streams
  that ExoPlayer refuses to play).
- Files with unusual codecs are skipped with a reason (overridable per run with `--force`);
  DTS/TrueHD/FLAC audio can be re-encoded to AAC per setting.
- Runs at `nice 19` + `ionice -c3` so Jellyfin stays responsive; a lock prevents two
  conversion runs at once; the stop button cleans up half-finished `.part` files.
- `faststart` is optional: off = the file is written once instead of twice (roughly twice as
  fast on slow drives); Jellyfin streams with range requests, so playback is unaffected.

## Requirements

- Jellyfin 12.x (.NET 10, ABI 12.0.0.0)
- `python3`, `bash`, `ffmpeg`/`ffprobe` (Jellyfin's bundled ffmpeg is used automatically)

## Build with GitHub Actions

Any push builds the plugin automatically (`.github/workflows/build.yml`) and keeps the zip
as an artifact. To publish a release, push a tag:

```bash
git tag v3.2.0 && git push origin v3.2.0
```

The workflow attaches `EpisodeTools_4.0.0.0.zip` to the release. Download from the
[Releases page](../../releases).

## Install

**Plugin catalog (recommended):** Dashboard > Plugins > Repositories > add

```
https://raw.githubusercontent.com/rowanisdom1-del/Jellyfin-Episode-Tools/main/manifest.json
```

Then install **Episode Tools** from the catalog and restart Jellyfin.

**Docker:** copy the zip's contents into `<config folder>/plugins/EpisodeTools_4.0.0.0/`
(the DLL must sit directly in that folder) and restart the container. The container needs
`python3` for the rename/audit/fetch tasks — the official Jellyfin image has ffmpeg bundled.

**apt install (Debian):**

```bash
sudo apt install unzip acl
wget https://github.com/rowanisdom1-del/Jellyfin-Episode-Tools/releases/download/v4.0.0.0-beta.1/EpisodeTools_4.0.0.0.zip
sudo mkdir -p /var/lib/jellyfin/plugins/EpisodeTools_4.0.0.0
sudo unzip -o EpisodeTools_4.0.0.0.zip -d /var/lib/jellyfin/plugins/EpisodeTools_4.0.0.0
sudo chown -R jellyfin:jellyfin /var/lib/jellyfin/plugins/EpisodeTools_4.0.0.0
sudo setfacl -R -m u:jellyfin:rwX /mnt/storage/media
sudo setfacl -R -d -m u:jellyfin:rwX /mnt/storage/media
sudo systemctl restart jellyfin
```

## Subtitle fetcher (new in 4.0)

The Sub Check dashboard page can fetch external subtitles automatically for episodes
that have none, or whose embedded default track is broken (lyrics-heavy, broken timing,
garbage). Four sources, tried in order, all validated with show/character
fingerprinting before anything is placed:

- **Jimaku** (anime, needs a free API key in plugin settings)
- **Podnapisi** (keyless)
- **Subf2m** (keyless, scraping)
- **OpenSubtitles** (keyless, last resort, quota-aware)

Placed files are sidecars named `Show - S01E02.<lang>.srt` (existing files are never
overwritten), and `.ass` downloads are converted to plain `.srt` automatically so they
render at normal subtitle size. An English fallback pass runs for episodes whose
default (mov_text) track is flagged broken by the sub check.

## Notes

- Settings are stored in
  `plugins/configurations/Jellyfin.Plugin.EpisodeTools.xml` (or
  `/var/lib/jellyfin/plugins/configurations/` for apt installs).
- The rename script treats the first folder under each rename folder as the show name, so
  point rename folders at series roots only.
- Renaming is idempotent and never overwrites: already-correct files are skipped, targets
  that exist are reported.
- Updating: replace the plugin folder's contents with the new zip's and restart Jellyfin.

## Fast intro & outro scanner

The **8. Scan intros & outros (fast)** task finds each season's shared opening and closing
sequences and serves them as standard Jellyfin media segments, so every client gets an
intro/outro skip button (segments are copied into the server's database by the built-in
**Extract media segments** task).

Why it is faster than the official Intro Skipper:

- **A smaller default window** — intros always live in the first few minutes, so the default
  window is 4 minutes from the start (configurable 1–15 min). The official Intro Skipper
  defaults to the first 25% of the file up to 10 minutes, so for typical 20–50 minute
  episodes this means roughly half to a third of the audio to fingerprint by default.
- **Chapter fast path** — episodes with embedded OP/ED chapters skip fingerprinting
  entirely; their boundaries come straight from the container.
- **Cached metadata** — duration and chapters are probed once per file and cached; the
  outro pass reuses them instead of a second ffprobe.
- **Parallel decoding** — several episodes are fingerprinted at the same time (default 2,
  up to 8 ffmpeg processes).
- **Per-file cache** — fingerprints are stored keyed on size + mtime + window, so re-scans
  only decode new or changed episodes, and a scan that is interrupted (power cut, restart)
  resumes where it left off. Entries for deleted episodes are pruned automatically.
- **Incremental results** — seasons are compared one at a time and results are saved after
  each season, so intros appear in the Intros tab while the scan is still running.
- **Outro detection (optional)** — the last few minutes of each episode (configurable
  1–15 min) are fingerprinted with a separate cache; matches snap to the credits start.
  Chapter-derived outros are frame-exact and skip pairing entirely.

The matching itself is the proven chromaprint algorithm (inverted-index search + contiguous
range finding, like the official plugin), followed by season-wide consensus voting and a
bounded silence snap. Outro detection can be turned off in the settings.

Settings (Settings tab): fingerprint window in minutes, parallelism, shortest/longest
segment, detect outros, outro window, auto-repair new MP4s, delete originals, audio-to-AAC,
faststart, drop signs/songs, drop garbage subs, minimum free space, playback guard, notify webhook.

## Configuration reference (Settings tab)

| Setting | Default | Description |
|---|---|---|
| **Series folders (rename)** | 1 | Up to 5 folders containing series (one subfolder per show). Used by rename tasks. |
| **Scan folders (convert)** | 1 | Up to 5 folders searched recursively for `.mkv` files. Used by convert tasks. |
| **Delete originals after convert** | Off | Delete each `.mkv` after its `.mp4` passes verification. |
| **Convert unusual audio to AAC** | On | Re-encode DTS/TrueHD/FLAC to AAC while keeping video lossless. |
| **Faststart optimize** | On | Move MP4 index (moov) to front for progressive streaming. Off = faster conversion, half the writes. |
| **Auto-repair new MP4s** | Off | After conversion, probe new `.mp4` and losslessly re-mux if mobile Direct Play would fail (moov at end, hev1 tag, bin_data). Forces faststart on. |
| **Drop signs/songs subtitle tracks** | On | Drop tracks titled "signs", "songs", "lyrics", "karaoke", "titles" when a dialogue track exists. |
| **Drop garbage subtitle tracks** | On | Drop tracks that are mostly numbers/ads/OCR junk when a better track exists. Requires `python3`. |
| **Pause when playback** | On | Pause conversions/scans between files while someone is watching. |
| **Minimum free space (GB)** | 10 | Skip conversion if less free space on destination. |
| **Notify webhook URL** | (empty) | POST URL called when convert run finishes (apply mode). Works with ntfy.sh, Discord relay, etc. |
| **Fingerprint window (minutes)** | 4 | Minutes of audio at start of each episode to fingerprint (1–15). |
| **Episodes fingerprinted at once** | 2 | Parallel ffmpeg processes (1–8). |
| **Shortest intro (seconds)** | 15 | Minimum duration for an intro match (1–600). |
| **Longest intro (seconds)** | 120 | Maximum duration for an intro match (1–900). |
| **Detect outros** | Off | Enable outro/credits detection pass. |
| **Outro window (minutes)** | 4 | Minutes of audio at end of each episode to fingerprint for credits (1–15). |

## Version history

- **4.0.0** — feature round:
  - **Anime Preset button** (Shows tab): one-click bulk set of Japanese audio (ja) + English dialogue subs (en) + English fallback for every show in series folders, with a confirm dialog showing the exact blast radius
  - **Batch Sub Check buttons** (Sub Check tab): "Fix All Wrong Default Subs" iterates every SUBFIX entry from the latest report and losslessly re-marks the right track as default (mkvpropedit or stream-copy remux); "Repair All Mobile MP4s" iterates every MOBILE | repair entry and losslessly re-muxes (faststart + hvc1, no bin_data). Both run sequentially with progress and a final summary, originals archived to the trash
  - **Recap/preview chapter segments:** recap/previously-on and preview/next-episode chapters map to `MediaSegmentType.Recap` / `MediaSegmentType.Preview` and show in the Intros tab UI alongside intro/outro rows
  - **Webhook run summaries:** `NotifyWebhookUrl` now POSTs a `run-finished` event (runType, converted, skipped, failed counts) for convert, redo, repair-mp4, subcheck and audit runs — failures are logged but never affect the run
  - Auto-repair new MP4s for mobile (faststart + hvc1) documented in Settings
  - Internal: python3 port of mp4_is_faststart (replaces hundreds of dd/od subprocesses per MP4), subcheck ffprobe calls halved (one combined call), settings-aware subcheck cache, O(1) intro-segment lookup via path HashSet

- **3.2.0** — the scanner overhaul + admin UX round:
  - **Chapter-first detection:** embedded OP/ED chapters give frame-exact boundaries
    (priority: manual override → embedded chapter → fingerprint); chaptered episodes skip
    fingerprinting and snapping, work in single-episode seasons, and the media segment
    provider can also serve Jellyfin's stored chapters directly.
  - **Outro/credits detection:** optional second pass fingerprinting the last minutes of
    each episode, with its own cache and silence/black-frame snapping at the credits start.
  - **Consensus voting:** season-wide cluster voting replaces longest-match — recaps,
    OVAs and specials can no longer poison a season, episodes with different cold-open
    lengths keep their own coordinates, chained pre-rolls (recap → OP) are demoted, and
    mid-season OP/ED swaps are detected automatically.
  - **Bounded refinement:** silence snapping only moves a boundary ±1.5s; ambiguous
    fades/cuts get a black-frame visual refinement instead.
  - **Provenance:** the Intros table shows each result's source (override / chapter /
    fingerprint / skipped + reason) and per-show, per-season results with Scan show
    buttons and whole-season override editing.
  - **Trash archive:** Audit's duplicate resolution moves files to a manifest-backed
    trash with a Restore button (and Empty), instead of deleting outright.
  - **One-click Default Track Fix:** the Sub Check page can re-mux an already-converted
    file so the correct subtitle track becomes default, with the original archived.
  - **Playback guard:** scans, snapping and conversions wait while something is playing.
  - Hardening: conversions no longer write `bin_data` chapter tracks into new MP4s,
    trash restores are confined to the configured library folders, and tool pipes,
    cancellation sources and process probes are leak-free.

- **3.1.0** — subtitle cleaning + remux-existing:
  - Converted subtitle tracks are now cleaned before they become mov_text: style/karaoke
    override tags are stripped (they used to leak as literal `{=63}` text) and
    typewriter/karaoke micro-cues are merged (one cue per letter used to strobe hundreds
    of times per second on screen). Fixes shows with fansub-styled dialogue tracks.
  - The per-show **Convert** button now also re-muxes existing MP4 files that have no MKV
    source (`--remux-existing`): this is how per-show audio/subtitle preferences finally
    reach already-converted shows. Lossless stream copy, replaced only after verification,
    with a confirmation prompt before existing files are touched.

- **3.0.4** — performance: silence snapping now runs in parallel with the rest of the scan
  and only decodes the seconds around each matched intro end (roughly 5x less audio per
  snap) instead of one serial decode per intro from the start of the file.

- **3.0.3** — code review fixes: show folders are now deduplicated by full path instead of
  folder name (folders sharing a name like "Movie" or "Specials" across trees were silently
  skipped, losing their episodes), an interrupted scan no longer wipes intros for seasons it
  has not reached yet (previous results are kept until each season is re-compared),
  intros.json is written atomically (readers can no longer see a half-written file), a fully
  cached scan shows real progress, and the Intros tab text no longer repeats the outdated
  "fingerprints whole episodes" claim about the official scanner.

- **3.0.2** — intro scan: compare episodes within their own directory instead of per
  "show folder", so a folder tree containing many shows (e.g. a whole NAS share mounted
  as one folder) can no longer cross-compare hundreds of unrelated episodes as one group.

- **3.0.1** — intro scan: skip re-walking folders that are an ancestor/descendant of another
  configured folder (e.g. listing both `/media/Series` and `/media/` used to cross-compare
  the same tree against itself as one giant group, stalling the scan for hours), and restore
  the per-file fingerprint cache preload that was lost in the per-season refactor.

- **3.0.0** — intro scanner production hardening: recursive episode enumeration (episodes in
  season subfolders are now found), ffmpeg resolution via `JELLYFIN_FFMPEG` (fixes Docker
  installs where ffmpeg is not on PATH), per-season incremental results, working Stop button
  and endpoint, fingerprint-cache pruning for deleted episodes, cached results parsing, and
  safer task cancellation. Bumped to 3.0.0 because the intro engine plus the 2.5 changes are
  a full feature overhaul.

- **2.5.0** — fast intro scanner: windowed chromaprint fingerprinting (first few minutes
  only), parallel decoding, per-file cache; results served as standard media segments
  (skippable intros) through the new **Intros** tab and the 8. scheduled task.
- **2.4.1** — Moonbase-style hero card on the Settings tab (status line, eyebrow, task chips).
- **2.4.0** — one Moonbase-style settings page (sidebar tabs, search, iOS toggles) in the
  Plugins section of the Dashboard sidebar; fixes the Shows page (audio-fallback dropdown
  never rendered) and the unreachable Sub Check page.
- **2.3.0** — dashboard sidebar entry with icon, navigation tabs on every page, card-style settings page.
- **2.2.0** — per-show convert button, page filters, notify webhook, duplicate resolver, audio fallback, garbage subtitle drop.
- **2.0.1** — subtitle filter fallback fix, .ass parser fix, verify isolation, audit root-file fix.
- **2.0.0** — library audit (duplicates + largest files), minimum-free-space guard, sub
  check auto-schedule, fixed signs/songs filter matching "subtitles", fixed .ass parsing,
  safer track extraction.
- **1.5.0** — subtitle check task + page, drop signs/songs tracks, re-convert task.
- **1.4.0** — five rename folders, Shows page with per-show subtitle/audio defaults.
- **1.3.0** — optional faststart (faster conversions on slow drives).
- **1.2.0** — five scan folders, convert report page.
- **1.1.0** — low-priority conversions, read-only folder skip, rename progress bar.
- **1.0.0** — first release: rename + lossless MKV→MP4 conversion.
