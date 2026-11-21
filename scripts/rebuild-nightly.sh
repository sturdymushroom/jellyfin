#!/bin/bash
# ---------------------------------------------------------------------------
# PXcache nightly rebuild (one command, idempotent)
#
#   RESTART=1 ./scripts/rebuild-nightly.sh      # build + deploy + restart :8097
#   ./scripts/rebuild-nightly.sh                # build + deploy only
#
# Pipeline: reset worktree to pinned 13.0 commit -> apply patches/01..11 ->
# dotnet publish (no PDBs) -> rsync deploy -> restore web/ServerSetupApp assets
# -> run scripts/verify-deploy.py.
#
# Production :8096 is never touched by this script.
# ---------------------------------------------------------------------------
set -euo pipefail

SRC="$HOME/src/jellyfin-13src"
PIN="797999fc9bd49a9f0853916e2933e3ad06173503"
DEPLOY="$HOME/src/jellyfin-nightly/jellyfin"
LOG="$HOME/src/jellyfin-nightly/instance"
RESTART="${RESTART:-0}"

echo "== [1/6] resetting worktree to pinned commit $PIN"
git -C "$SRC" reset --hard "$PIN" >/dev/null
# reset --hard leaves untracked files (previously generated patch-11 sources) in place;
# stale copies would defeat this run's patch content. Remove them before applying.
git -C "$SRC" clean -f -- Jellyfin.Server/PxPrimeHost.cs MediaBrowser.Controller/Streaming/PxPrimeProfiles.cs >/dev/null

echo "== [2/6] applying patch series"
git -C "$SRC" apply --3way \
    "$SRC/patches/01-transcode-preserve.diff" \
    "$SRC/patches/02-streaming-content-key.diff" \
    "$SRC/patches/03-dynamichls-rewrite-guard.diff" \
    "$SRC/patches/04-hls-version-stamp.diff" \
    "$SRC/patches/05-pxcache-lru-cap.diff" \
    "$SRC/patches/06-transcode-vod-size-wipe.diff" \
    "$SRC/patches/07-streaming-completions.diff" \
    "$SRC/patches/08-dynamichls-guard.diff" \
    "$SRC/patches/09-datalayer-fixes.diff" \
    "$SRC/patches/10-counts-session.diff" \
    "$SRC/patches/11-pxprime-host.diff"
git -C "$SRC" status --short | sed 's/^/    /'

echo "== [3/6] dotnet publish (Release, no PDBs)"
cd "$SRC"
dotnet publish Jellyfin.Server/Jellyfin.Server.csproj \
    -c Release --nologo -o publish \
    -p:DebugType=none -p:DebugSymbols=false

echo "== [4/6] rsync deploy + asset restoration"
rsync -a --delete publish/ "$DEPLOY/"
find "$DEPLOY" -name "*.pdb" -delete
rm -rf "$DEPLOY/jellyfin-web" "$DEPLOY/ServerSetupApp"
cp -R "$SRC/restore-assets/jellyfin-web" "$DEPLOY/jellyfin-web"
cp -R "$SRC/restore-assets/ServerSetupApp" "$DEPLOY/ServerSetupApp"

echo "== [5/6] verify deployed bits"
python3 "$SRC/scripts/verify-deploy.py"

echo "== [6/6] deploy done"

if [[ "$RESTART" == "1" ]]; then
    echo "== restarting :8097 nightly"
    pkill -f "src/jellyfin-nightly/jellyfin/jellyfin" || true
    sleep 3
    nohup "$DEPLOY/jellyfin" \
        --datadir "$LOG/data" \
        --configdir "$LOG/config" \
        --cachedir "$LOG/cache" \
        --logdir "$LOG/log" \
        --ffmpeg /opt/homebrew/bin/ffmpeg \
        >> "$LOG/jf-nightly.log" 2>&1 &
    for i in $(seq 1 40); do
        code=$(curl -s -o /dev/null -m 3 -w '%{http_code}' http://127.0.0.1:8097/System/Info/Public 2>/dev/null || echo 000)
        [[ "$code" == "200" ]] && break
        sleep 2
    done
    if [[ "$code" == "200" ]]; then
        echo "== :8097 back up (HTTP 200)"
    else
        echo "== WARNING: :8097 not healthy after 80s (last code $code) — check $LOG/jf-nightly.log"
        exit 2
    fi
fi

echo "== rebuild complete"
