# UPGRADES — production 12.4 line (audit 12-04)

Scope: local 12.4 production source, canonical lineage = optimize-124z
(tip c552af6928), promoted assemblies live on :8096. Nightly-only code
(13.0 r19, prime host) is referenced as the proven source of portable fixes.

IMPLEMENTED 12-04/05 (this file's sections 1 + 3, per "do 1+3"): see the
"E2E-verified implementation" section at the end. Verification ran on the
spare :8099; production :8096 is still untouched.

PARKED-TREE WARNING: ~/src/jellyfin (12.4 mod sources) now DIFFERS from
optimize-124z in all 3 modded files — it is stale. Only edit the
~/src/jellyfin-124z lineage.

## 1. BUG port (top priority): flat-layout cap blindness + eviction leak
Nightly r19 fixed this (H2, "both trees" bug) — production 124z still carries it:
- TranscodeManager.cs:769-789  PxVodContentSize() walks DirectoryInfo("<key>/")
  — never exists in flat layout (segments are <key><NN>.ts beside <key>.m3u8).
- TranscodeManager.cs:910-914  PxMarkCompletedVod records "ticks|size" using
  that walk, so NEW sidecars persist undercounted sizes (~playlist KB, real
  footprint ~100 MB). Measured on nightly 12-03: 98 MB seen as 4 KB.
- TranscodeManager.cs:807-822  PxVodSize() legacy fallback walks the same
  missing directory — legacy-sidecar sizing equally blind.
- TranscodeManager.cs:867-884  eviction deletes sidecar + playlist + segDir
  only; flat segments leak as orphans until boot wipe (sidecar is gone by
  then, so wipe deletes them — leak bounded by restart, but bytes linger and
  the cap under-triggers meanwhile).
- Consequence: PXcache cap (default 5 GiB; PXCACHE_MAX_GB not set in the
  launchd plist) cannot trigger on real byte pressure in the flat layout.
Proven fix code to port (all in local-base:patches/01-pxprime-all-r19.diff):
- PxSegmentFilesFor()            diff lines ~2293 (top-level <key>* files,
  digits-only tail, legacy <key>/ dir still honored)
- PxSegmentOwnedBy()             ~2348 (progressive digit-stripped ownership,
  first existing sidecar wins — sibling rendition never evicted by mistake)
- flat eviction sweep + log      ~2450-2480 ("evicted {N} flat segment file(s)")
- use PxSegmentFilesFor in BOTH PxVodContentSize and PxVodSize; keep the
  "ticks|size" fast path (it stays correct once the walk is fixed).
Verification chain: rebuild on the spare (:8097 pattern, ~/src/jellyfin-spare-124z),
fake-plant flat segments + sidecar, watch eviction log, then idle-gated promote.
Effort: small-medium (two statics + 3 call sites). Risk: low (all best-effort paths).

## 2. Feature port: keep watched/resume state on media-file upgrade
feat/keep-watched-on-upgrade (b4810f3aaa). When a scan removes a gone file and
a replacement item resolves in the same refresh pass, copies PlayCount/Played/
PlaybackPositionTicks/LastPlayedDate/Likes/Favorite/rating for every user.
Highest real-world payoff for this workflow (remux/bitrate upgrades of library
files silently reset watched state today).
Port cautions:
- Branch sits on the 13.0-nightly lineage ("live 11-20 base" 3e8e3f906f) — NOT
  mergeable into optimize-124z; needs a file-level port (merge-file 3-way for
  churned files works well).
- The commit also fixes analyzer errors in PxPrimeProfiles.cs and JobLogger.cs
  (13.0-only files) — exclude those hunks from the port.
- ApplicationHost.cs +1 line, BaseItem.cs +2, Folder.cs +10 visible in stat —
  get the full file list with `git show --stat b4810f3aaa`.
Effort: medium. Risk: medium (touchest refresh/delete path — test on spare with
a synthetic replace cycle).

## 3. Cheap wins (small, low risk)
a) Replay-hit observability: streamingHelpers pxshort path (line 388 builds
   keys, replays serve from sidecar) logs NOTHING on a hit. Add one
   LogInformation("PXcache: pxvod replay: {Path}") when a replay is served from
   a pxvod sidecar — makes the reuse feature visible in prod logs with zero
   behavior change.
b) feat/flatten-single-season (fd345ab537): per-library LibraryOptions bool;
   Series.cs +45 / LibraryOptions.cs +8. Clean, trivial port, nice click-depth
   QoL on Wholphin.
c) Budget parser unification: TranscodeManager.cs:758-767 is int-only GB.
   Port PxCacheBudget() double-parse (fractional OK) from r19 diff ~2029-2043
   — only matters if you ever set PXCACHE_MAX_GB to a fractional value (panel
   is nightly-only, so pure hardening). Optional.

## 4. Bigger candidates (assess before porting)
a) feat/fuzzy-search (56a17d9fc4): bounded Damerau-Levenshtein fallback after
   sparse exact search (<=10 results, >=3 chars, 5000-row prefilter cap, top
   20, scaled 0.4). Good QoL for TV-remote typing; has unit tests. Search code
   drifted between 12.4/13.0 — expect adaptation. Effort: medium.
b) feat/bitrate-ladder (2f687a5b56): configurable HLS variant ladder via
   Transcoding:Ladder appsettings (DynamicHlsHelper + BitrateLadder.cs + tests).
   CAUTION: variant sub-playlists carry their own VideoBitrate, which changes
   pxshort- cache keys → one VOD per ladder entry → cache-pressure multiplier;
   must be design-reviewed against the PXcache scheme before promoting.
   Effort: medium-high with PXcache interplay.
c) Boot wipe at startup (M3 analog): production wipe runs in the
   TranscodeManager ctor, first resolved on the first transcode request —
   garbage between boots only clears on first play. Porting needs a change in
   the Jellyfin.Server source project — note the production publish has NO
   Jellyfin.Server.dll: the entry deploys as jellyfin.dll (deps target
   "jellyfin/12"). Rebuild + promote that dll; version-stamp ceremony applies
   (check its AssemblyVersion before deploy, same trap class as Jellyfin.Api).

## 5. Not recommended / deferred
- feat/scheduled-backup (04ba5e8395): duplicates the launchd 03:30 backup
  regime, AND its task copies live jellyfin.db + wal + shm in one pass instead
  of sqlite3 .backup — an inconsistent snapshot unless writes are quiesced.
  If ever promoted, switch the DB copy to the SQLite Online Backup API.
- Prime host / parity counter / item dedupe: those are nightly-lineage code
  (Jellyfin.Server + MediaBrowser.Controller prime files do not exist in the
  124z tree); porting prime is a feature project, not an upgrade.
- Already-triaged skips (11-19 audit, do not revisit): AuthorizationContext
  per-request user fetch, GetQueryFiltersLegacy 4x re-enum, StorageHelper
  <2GiB boot abort (kept fatal deliberately).

## Order of attack (recommendation)
1) #1 bug port + #3a replay log (ship together on one spare cycle)
2) #2 keep-watched-on-upgrade
3) #3b flatten-single-season (+ #3c parser if touching TxManager anyway)
4) decide #4a/#4b/#c by appetite; #5 stays out

## E2E-verified implementation (12-04/05, sections 1 + 3)

Changed files (optimize-124z working tree, uncommitted):
- MediaBrowser.MediaEncoding/Transcoding/TranscodeManager.cs — fractional
  PxMaxCacheBytes parser (PXCACHE_MAX_GB: double, invariant; 0 disables
  eviction; negative/unparseable → 5 GiB default); PxVodContentSize +
  PxVodSize legacy fallback rewritten over new PxSegmentFilesFor();
  new PxSegmentOwnedBy(); eviction loop sweeps flat segments with count log.
  BEYOND r19: the .m3u8 guard in PxSegmentFilesFor — without it a sibling
  playlist (<key>5.m3u8) collateral-dies when its parent key is evicted
  (hex keys can end in digits; r19 accepted this, 124z does not).
- MediaBrowser.Model/Configuration/LibraryOptions.cs — FlattenSingleSeasonShows.
- MediaBrowser.Controller/Entities/TV/Series.cs — flatten in GetSeasons.
- Jellyfin.Api/Controllers/DynamicHlsController.cs — replay-hit log moved to
  GetDynamicSegment: 12.4 renders variant playlists in memory
  (GetVariantPlaylistInternal, no disk state), so the original serve-or-start
  plan was off-path; the log lives on the first segment of a completed VOD
  (segmentId==0 && sidecar) → exactly one line per replay.
- Jellyfin.Api/Controllers/TvShowsController.cs — BEYOND the 13.0 feat port:
  12.4 /Shows/{id}/Seasons bypasses the entity layer (controller builds its
  own DB query); routed it through item.GetSeasons(user, dtoOptions) so
  flatten engages. /Users/{uid}/Items?ParentId= stays seasonal — same scope
  as 13.0's server change. isMissing/isSpecialSeason/adjacentTo query params
  are inert on this endpoint now.

Bench evidence (spare ~/src/jellyfin-spare-124z on :8099, prod untouched):
- Flat accounting: 30s 320x240 VOD → sidecar recorded 1,670,606 bytes =
  playlist 226 + segments 924,396 + 745,984 (old code would record 226).
- Replay: variant→segment-0 replay 200 in 0.03s, 885 KB, zero ffmpeg,
  log line "PXcache: replay hit (pxvod): <key>.m3u8" present after restart.
- Cap + eviction: planted 6.5 GiB recorded fake oldest → mark evicted it with
  "evicted 2 flat segment file(s)" + sidecar/playlist/segments gone; sibling
  K5 set (sidecar + 2 segments) fully preserved (ownership + m3u8 guard).
- Fractional budget: PXCACHE_MAX_GB=0.001 boot evicted oldest-first down to
  1 MB (300 MB fake, 5 KB sibling, 1.67 MB real — three sweeps logged);
  a 5 GiB fallback would have evicted nothing.
- Flatten: option flip persisted to options.xml; after controller wiring,
  /Shows/{id}/Seasons returns 2 Episode dtos (was 1 Season).
- Boot wipe on restart: "scanned 9, preserved 6" — plants + real VOD survive.
- ad-hoc verification script (source consistency + built-dll utf16 literal +
  metadata-symbol evidence): 15 PASS / 0 FAIL; build via dotnet publish clean.

Promote checklist to :8096 (NOT done): idle-gate prod, back up living dlls,
swap Jellyfin.Api.dll + MediaBrowser.MediaEncoding.dll +
MediaBrowser.Controller.dll + MediaBrowser.Model.dll (+ TvShowsController is
inside Jellyfin.Api.dll), restart prod per RESUME.md, watch first boot-wipe
log line, confirm replay + eviction lines, keep dll-backups for rollback.

## 6. Promoted 12-21 ("r14" update): backports + boot-wipe + panel
Status: all of the below is LIVE on prod :8096 (bench-verified on :8099 spare
first, same dll set). Rollback = dll-backups-r14pre (jellyfin,
MediaBrowser.Controller, Jellyfin.Drawing.Skia).

From release-12.z tip 771691e58e (both applied clean, tested on the Mac):
- #18570 SVG data-URI validation hardening —
  src/Jellyfin.Drawing.Skia/SvgSecurityValidator.cs (+33/−11). 21/21
  SvgSecurity tests pass.
- #18579 VideoToolbox autoscale filter fix —
  MediaBrowser.Controller/MediaEncoding/EncodingHelper.cs (+21) +
  tests/Jellyfin.Controller.Tests/MediaEncoding/EncodingHelperVideoToolboxTests.cs
  (+168). 7/7 VideoToolbox tests pass.

12.4-ported from the 13.0 nightly r19 line (no prime — see the parity note):
- PxCacheBootWipe: hosted service in Jellyfin.Server resolving
  ITranscodeManager at startup, so the cache wipe runs at boot (previously the
  ctor wipe waited for the first transcode request). Live evidence: prod log
  19:55:37 "startup boot wipe complete (TranscodeManager resolved)" — the
  wipe now runs right after boot instead of on first play.
- PxCacheUi: GET /PXcache (HTML panel) + GET /PXcache/Inventory (JSON),
  loopback-only (non-loopback source verified 403), reading
  config.GetTranscodePath() sidecars + the PXCACHE_MAX_GB parser contract
  (fractional, 0 disables, 5 GiB default). JSON has no prime rows; a literal
  "prime":"disabled (not ported to 12.4)" marks the delta.

Deliberately NOT promoted (still true, unchanged by 12-21):
- Parity counter: it counts prime-host completions against replay requests;
  with no prime host on 12.4 it would be a dead 0-forever counter. It comes
  only with the prime port (UPGRADES #5 still defers prime).
- Flat-cap blindness fix: note for the record — this was ALREADY promoted in
  the do13 swap (12-04 21:41, sections 1+3 above; verified in the live dll by
  utf16 literals "flat segment file"/"evicted" on 12-21). Earlier session
  notes claiming prod "still carries the r19-era flat-cap gap" are wrong.

## 7. Promoted 12-22 ("r15" update): items 1-3 — keep-watched, fuzzy, full-scan avoidance
Status: LIVE on prod :8096 (bench-verified on :8099 spare first; the campaign
followed the standing law: fix + prove on spare 12.4, then final changes on
the main server). Rollback = dll-backups-r15pre/ (old dlls + md5s-old.txt).

Sources (file-level ports, none mergeable — feat branches ride the 13.0 base):
- keep-watched-on-upgrade (b4810f3aaa, 7 files): BaseItem UserManager static +
  ApplicationHost resolve + Folder.cs removal-loop hook +
  NEW MediaBrowser.Controller/Entities/ReplacementUserDataPreservation.cs.
  CHANGED FROM UPSTREAM: two-phase capture/apply. Upstream writes user data
  before DeleteItem; on this SQLite schema that INSERT violates the
  UserData->BaseItems FK (the replacement item is unpersisted until
  LibraryManager.CreateItems after the removal loop) and rolls back. Fix:
  CaptureUserDataForReplacement() snapshots in memory pre-delete;
  ApplyCapturedUserData() persists post-CreateItems with per-snapshot
  try/catch (a failed write logs an error, never kills the scan).
- fuzzy search (56a17d9fc4): NEW Jellyfin.Server.Implementations/Item/
  FuzzySearchService.cs + SearchManager fallback (exact < 10 results &&
  term >= MinSearchTermLength, Levenshtein candidates, scores scaled 0.4
  below the exact tier).
- full-scan avoidance (7ea2828de3): FileRefresher movie-folder change no
  longer schedules a whole-library scan.

Commits (optimize-124z): c883e0f8c8 keep-watched + FK split,
0f8fa9551c FileRefresher, a45d357a99 fuzzy, 1d22c16671 StyleCop cleanup of
PXcache files, 13be1e1f63 UPGRADES. Fork mirror:
https://github.com/sturdymushroom/jellyfin (user-ordered 12-21) — branches
optimize-124z + the five feat/* pushed there for mod tracking.

Deployed set = 6 dll md5-verified (== publish == bench):
jellyfin daccebf2ee3af6312de7a8cb3455fd3e,
Emby.Server.Implementations 88e9e564941c9a0586f39463004eec05,
MediaBrowser.Controller 08591e245edb717f37b43217c8e3b8b5,
Jellyfin.Server.Implementations 43f190a0130c62e2defc5f272bf8f4b7,
MediaBrowser.MediaEncoding 74f4166bb2d84b51d37538404c2437e6,
Jellyfin.Api 796841903710c0dee4b7ce81e596d384.
(Skia.dll untouched — r14 dll stays.)

Test evidence on the final committed tree: publish rc=0; RUDP 12/12,
fuzzy 8/8, SvgSecurity 21/21, VideoToolbox 7/7 (VideoToolbox tests live in
Jellyfin.Controller.Tests — filtering the wrong project returns an empty
run, not a pass).

Bench E2E (spare :8099, ApiKey auth — X-Emby-Token is the device path, 401):
- mark played (debug-tf2) -> rename PXWatch (2020) [1080p].mkv ->
  [2160p].mkv -> library refresh -> old item deleted, NEW item id, hook log
  "Carried watched/resume state onto replacement PXWatch (user debug-tf2)",
  PlayCount=1 + Played=True + LastPlayedDate carried.
- fuzzy: /Search/Hints?SearchTerm=PXWach (typo) resolves the item.
- FileRefresher runtime behavior NOT observable on this instance: the
  realtime monitor emits zero events (no LibraryMonitor/FileRefresher log
  lines ever, incl. after a live file touch) — port is source+deploy
  verified; live behavioral claim scoped out.

Promote (12-22 05:13 EST): idle-gated (0 sessions in 10 min, 0 running
scheduled tasks, no Jellyfin ffmpeg children), dlls swapped via mv-backup
(safe for the running process), kill -9 10791 -> launchd respawn pid 40928,
health 200 ~3s, startup boot wipe line 05:13:28, /PXcache 200 loopback +
403 LAN, /System/Info/Public id unchanged a83d9bff. Prod deps.json pins
(Jellyfin.Api/12.0.0, Emby.Server.Implementations/12.0.0,
Jellyfin.Server.Implementations/12.0.0, MediaBrowser.MediaEncoding/12.0.0,
MediaBrowser.Controller/12.4.0.0) = identical to the bench's; bench boot
proves binding before every promote.
