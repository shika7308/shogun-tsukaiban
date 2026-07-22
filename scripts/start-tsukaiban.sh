#!/usr/bin/env bash
# Launch shogun-tsukaiban in its OWN tmux session (v1-spec §4): publish a
# self-contained binary when stale, run it in the foreground of the pane, and
# auto-respawn via remain-on-exit + pane-died.
#
# A dedicated session (not a window inside the shogun session) so the daemon
# never steals the active window the lord lands on when attaching to shogun.
# View it with: tmux attach -t tsukaiban  (or switch-client -t tsukaiban)
#
# Usage: bash scripts/start-tsukaiban.sh [--all-live | --live-agents a,b,...]
# Extra arguments are passed through to the daemon (default: shadow mode).
#
# BSD/macOS-compatible bash. Intended to be called from shutsujin_departure.sh
# or by hand.
set -uo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# Parent multi-agent-shogun checkout (this repo lives at tools/shogun-tsukaiban).
PARENT_ROOT="${TSUKAIBAN_PARENT_ROOT:-$(cd "$REPO_DIR/../.." && pwd)}"

SESSION="${TSUKAIBAN_SESSION:-tsukaiban}"
WINDOW="${TSUKAIBAN_WINDOW:-main}"
PUBLISH_DIR="$REPO_DIR/bin/publish"
BINARY="$PUBLISH_DIR/shogun-tsukaiban"

if [[ ! -d "$PARENT_ROOT/queue/inbox" ]]; then
    echo "ERROR: parent repo not found at $PARENT_ROOT (queue/inbox missing); set TSUKAIBAN_PARENT_ROOT" >&2
    exit 1
fi

# ── Publish when the binary is missing or older than any source file ──
needs_publish=0
if [[ ! -x "$BINARY" ]]; then
    needs_publish=1
else
    newer=$(find "$REPO_DIR/Tsukaiban.Core" "$REPO_DIR/shogun-tsukaiban" \
        -name '*.fs' -o -name '*.fsproj' 2>/dev/null | while read -r f; do
        [[ "$f" -nt "$BINARY" ]] && echo stale && break
    done)
    [[ -n "$newer" ]] && needs_publish=1
fi

if [[ "$needs_publish" -eq 1 ]]; then
    echo "[tsukaiban] publishing self-contained binary..."
    arch=$(uname -m)
    case "$(uname -s)-$arch" in
        Darwin-arm64) rid="osx-arm64" ;;
        Darwin-*) rid="osx-x64" ;;
        Linux-aarch64) rid="linux-arm64" ;;
        *) rid="linux-x64" ;;
    esac
    dotnet publish "$REPO_DIR/shogun-tsukaiban/shogun-tsukaiban.fsproj" \
        -c Release -r "$rid" --self-contained \
        -p:PublishSingleFile=true \
        -o "$PUBLISH_DIR" || {
        echo "ERROR: dotnet publish failed" >&2
        exit 1
    }
fi

# ── (Re)create the dedicated session running the daemon in the foreground ──
CMD="'$BINARY' --root '$PARENT_ROOT' $*"

if tmux has-session -t "$SESSION" 2>/dev/null; then
    tmux respawn-window -k -t "$SESSION:$WINDOW" "$CMD"
else
    tmux new-session -d -s "$SESSION" -n "$WINDOW" "$CMD"
fi

# Keep the corpse visible on crash, and auto-respawn after a short pause so a
# crash loop cannot spin hot. The pane shows the exit status either way.
# Both the option and the hook are scoped to the tsukaiban session only.
tmux set-option -w -t "$SESSION:$WINDOW" remain-on-exit on
tmux set-hook -t "$SESSION" pane-died \
    "run-shell 'sleep 3; tmux respawn-pane -k -t \"$SESSION:$WINDOW\" \"$CMD\"'"

echo "[tsukaiban] running in tmux session '$SESSION' (view: tmux attach -t $SESSION; args: ${*:-shadow mode})"
