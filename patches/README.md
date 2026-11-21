# PXcache patch series (nightly 13.0.0 @ 797999fc9bd49a9f0853916e2933e3ad06173503)

Ordered series — `git apply --3way patches/01-…11-…` in number order against the
pristine pinned worktree (`scripts/rebuild-nightly.sh` does this automatically).
Targets deploy dir `~/src/jellyfin-nightly/jellyfin/` (the :8097 instance). The
production 12.4.0 tray server (:8096) is never touched.

| # | Diff | File(s) | What it does |
|---|------|---------|--------------|
| 01 | `01-transcode-preserve.diff` | MediaBrowser.MediaEncoding/Transcoding/TranscodeManager.cs | Completed short-item HLS sessions (runtime ≤ 20 min, ffmpeg exit 0, `#EXT-X-ENDLIST`) get a `.pxvod` sidecar and are skipped by `DeleteHlsPartialStreamFiles` — trailers/THX/prerolls stop being deleted after each play. |
| 02 | `02-streaming-content-key.diff` | Jellyfin.Api/Helpers/StreamingHelpers.cs | ≤ 20-min items hash the transcode folder from content (`pxshort-{path}-{mtime}{rendition…}`) instead of per-session keys — any client/session playing the same item + rendition resolves to the SAME byte-identical cache folder; source replacement changes the mtime → key changes → re-encode. |
| 03 | `03-dynamichls-rewrite-guard.diff` | Jellyfin.Api/Controllers/DynamicHlsController.cs | When an in-place HLS rewrite (seek/rewind) rewrites an existing playlist, the stale `.pxvod` sidecar is deleted first so a truncated playlist can never masquerade as a preserved VOD. |
| 04 | `04-hls-version-stamp.diff` | src/Jellyfin.MediaEncoding.Hls/Jellyfin.MediaEncoding.Hls.csproj | Stamps the HLS assembly version `12.0.0.0` inside the 13.0 build for client version-compatibility on Streamyfin/streaming paths. |
| 05 | `05-pxcache-lru-cap.diff` | MediaBrowser.MediaEncoding/Transcoding/TranscodeManager.cs | Byte-budget LRU for preserved VODs: after each successful preserve, oldest sidecar+playlist+segment dirs beyond the budget are evicted. Default 5 GB; override with env `PXCACHE_MAX_GB` (0 disables). |
| 06 | `06-transcode-vod-size-wipe.diff` | MediaBrowser.MediaEncoding/Transcoding/TranscodeManager.cs | Parity port of the 12.4z fixset (7cc8918d/7aa16efa/243b5c8): sidecar format `ticks\|size` (cap accounting stops walking the fs), deferred eviction via `Task.Run`, 1 KB tail-read completion check, boot wipe that preserves sidecar VODs (flat + subdir layouts, digit-stripped key resolution) with scanned/preserved diagnostics, ffmpeg log retention (7 days, never when logs sit in the transcode path). |
| 07 | `07-streaming-completions.diff` | Jellyfin.Api/Helpers/StreamingHelpers.cs | Same fixset: playlist completions resolved from a 1 KB playlist tail + pxshort key conventions carried into the completion path. |
| 08 | `08-dynamichls-guard.diff` | Jellyfin.Api/Controllers/DynamicHlsController.cs | Same fixset: in-place rewrite guard refinements from 7cc8918d. |
| 09 | `09-datalayer-fixes.diff` | BaseItemRepository.QueryBuilding.cs, UserViewBuilder.cs, TranscodingJob.cs, JobLogger.cs | Same fixset: random-sort materialization (`AsSplitQuery`), studio/genre id filters resolved to name sets once per query (not one `GetItemById` per id per candidate item), ffmpeg kill hygiene in `TranscodingJob` (shorter soft-exit window, tree-kill + reap), `JobLogger` skips lines that make no progress. |
| 10 | `10-counts-session.diff` | Emby.Server.Implementations/Session/SessionManager.cs, Jellyfin.Server.Implementations/Item/ItemCountService.cs | Parity port of c552af69: 30 s TTL cache for `/Items/Counts` (JSON-string values, serialized-filter key, `PxCountsCacheTtlSeconds=30`, `PxCountsCacheMaxEntries=256`) + session DTO transcode-info scrub clone (`ToSessionInfoDto(scrubTranscodingInfo)` + `PxCloneTranscodingInfoWithoutAccel`) — non-admin viewers no longer see/mutate the live session transcode acceleration state. |
| 11 | `11-pxprime-host.diff` | Jellyfin.Server/PxPrimeHost.cs (new), MediaBrowser.Controller/Streaming/PxPrimeProfiles.cs (new), Jellyfin.Server/Startup.cs, MediaBrowser.MediaEncoding/Transcoding/TranscodeManager.cs | PXcache prime (option B): a hosted idle-gated scheduler (`PXPRIME_DISABLED=1` off, `PXPRIME_TICK_SECONDS`, `PXPRIME_MAX_ITEMS`) that, when no session is playing, pre-generates the HLS rendition the most recently active device actually received — for each user's latest-played video items (self-HTTP master.m3u8 → pull all segments → server's own completion pipeline marks + sides the VOD). Self-correcting TV profile: `TranscodeManager.PxMarkCompletedVod` records the device's exact rendition params (`DeviceId → codec/bitrate/height`) to `<DataPath>/pxprime/profiles.json`; the prime replicates the freshest captured profile, falling back to the baseline h265/aac/800k/128k/360 route. |

## Refuted in the 12.4z→13.0 port

- `SubtitleEncoder` stale-cache retry (12.4 fixset): 13.0's subtitle cache redesign re-extracts stale entries per path on every `GetReadableFile` call (meta sidecars + per-path locks) — the fix is already upstream semantics; nothing to port.

## Ops

- Rebuild + deploy (no restart): `~/src/jellyfin-13src/scripts/rebuild-nightly.sh`
- Rebuild + deploy + restart :8097: `RESTART=1 ~/src/jellyfin-13src/scripts/rebuild-nightly.sh`
- Post-deploy verification: `python3 scripts/verify-deploy.py`
  (pdb count 0, utf-16-le PXcache literals in deployed DLLs, Hls `12.0.0.0`
  stamp, web/ServerSetupApp restored)
- `restore-assets/` holds the tarball-only `jellyfin-web/` + `ServerSetupApp/`
  that `rsync --delete` would otherwise wipe.
- Build log from the original Nov 15 build: `docs/build-2026-11-15.log`
- Deploy method note: full `rsync -a --delete` + manual PDB delete + asset
  restoration. Verification never trusts `strings` on .NET DLLs.
