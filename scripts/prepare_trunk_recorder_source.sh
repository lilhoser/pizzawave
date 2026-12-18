#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LOCK_FILE="$SCRIPT_DIR/native-dependencies.lock"
SOURCE_ROOT=""
EDITION=classic
PRINT_SOURCE_DIR=0

usage() {
    cat <<'EOF'
Usage: prepare_trunk_recorder_source.sh --source-root PATH [--edition classic|pro] [--print-source-dir]

Prepare or verify a pinned recorder and Callstream pair. Classic (the default)
uses a checked patch and nested C++ plugin. Pro uses the patched fork and a
sibling Callstream checkout. --print-source-dir only reports the recorder path.
EOF
}

fail() {
    echo "Error: $*" >&2
    exit 1
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --source-root) shift; SOURCE_ROOT="${1:-}" ;;
        --edition) shift; EDITION="${1:-}" ;;
        --print-source-dir) PRINT_SOURCE_DIR=1 ;;
        -h|--help) usage; exit 0 ;;
        *) usage >&2; exit 2 ;;
    esac
    shift
done
[[ -n "$SOURCE_ROOT" ]] || { usage >&2; exit 2; }
[[ -f "$LOCK_FILE" ]] || fail "Native dependency lock not found: $LOCK_FILE"
# shellcheck source=native-dependencies.lock
source "$LOCK_FILE"

require_commit() {
    [[ "$2" =~ ^[0-9a-f]{40}$ ]] || fail "$1 must be a full 40-character lowercase Git commit ID."
}

require_commit CALLSTREAM_COMMIT "$CALLSTREAM_COMMIT"
case "$EDITION" in
    classic)
        require_commit TRUNK_RECORDER_COMMIT "$TRUNK_RECORDER_COMMIT"
        RECORDER=trunk-recorder
        REPOSITORY="$TRUNK_RECORDER_REPOSITORY"
        COMMIT="$TRUNK_RECORDER_COMMIT"
        CALLSTREAM_PATH="$RECORDER/user_plugins/callstream"
        PATCH="$SCRIPT_DIR/$TRUNK_RECORDER_PATCH"
        [[ "$TRUNK_RECORDER_PATCH_SHA256" =~ ^[0-9a-f]{64}$ ]] || fail "Invalid patch SHA-256."
        [[ -f "$PATCH" ]] || fail "Patch not found: $PATCH"
        [[ "$(sha256sum < "$PATCH" | awk '{print $1}')" == "$TRUNK_RECORDER_PATCH_SHA256" ]] ||
            fail "Trunk Recorder patch hash mismatch."
        PATCH_KEY="-${TRUNK_RECORDER_PATCH_SHA256:0:12}"
        PATCH_JSON="\"$TRUNK_RECORDER_PATCH\""
        HASH_JSON="\"$TRUNK_RECORDER_PATCH_SHA256\""
        ;;
    pro)
        require_commit TRUNK_RECORDER_PRO_COMMIT "$TRUNK_RECORDER_PRO_COMMIT"
        RECORDER=trunk-recorder-pro
        REPOSITORY="$TRUNK_RECORDER_PRO_REPOSITORY"
        COMMIT="$TRUNK_RECORDER_PRO_COMMIT"
        CALLSTREAM_PATH=callstream
        PATCH_KEY=""
        PATCH_JSON=null
        HASH_JSON=null
        ;;
    *) usage >&2; exit 2 ;;
esac

SOURCE_KEY="v5-$EDITION-${COMMIT:0:12}-${CALLSTREAM_COMMIT:0:12}$PATCH_KEY"
SOURCE_PARENT="$SOURCE_ROOT/$SOURCE_KEY"
if [[ $PRINT_SOURCE_DIR -eq 1 ]]; then
    printf '%s\n' "$SOURCE_PARENT/$RECORDER"
    exit 0
fi

# The complete lock record doubles as the managed-tree marker. Recreate it
# from the lock on reuse rather than trusting digests stored in the checkout.
PROVENANCE=pizzawave-native-source-provenance.json
source_provenance() {
    cat <<EOF
{
  "edition": "$EDITION",
  "trunkRecorder": {
    "repository": "$REPOSITORY",
    "commit": "$COMMIT",
    "patch": $PATCH_JSON,
    "patchSha256": $HASH_JSON
  },
  "callstream": {
    "repository": "$CALLSTREAM_REPOSITORY",
    "commit": "$CALLSTREAM_COMMIT",
    "patch": null,
    "patchSha256": null
  }
}
EOF
}

# Compute the only permitted classic index from the locked commit and patch.
# Use a separate index so a rejected tree keeps all staged and unstaged work.
classic_tree() (
    local index_dir
    index_dir="$(mktemp -d)" || exit 1
    trap 'rm -rf -- "$index_dir"' EXIT
    export GIT_INDEX_FILE="$index_dir/index"
    git -C "$1" read-tree "$COMMIT" &&
        git -C "$1" apply --cached "$PATCH" &&
        git -C "$1" write-tree
)

verify_checkout() {
    local dir="$1" repository="$2" commit="$3" expected="$3" unexpected
    local excludes=()
    [[ -d "$dir/.git" && ! -L "$dir" && ! -L "$dir/.git" ]] || fail "Missing managed checkout: $dir"
    [[ "$(git -C "$dir" config --get remote.origin.url)" == "$repository" ]] ||
        fail "Unexpected repository: $dir"
    [[ "$(git -C "$dir" rev-parse HEAD)" == "$commit" ]] ||
        fail "Unexpected commit: $dir"
    if git -C "$dir" symbolic-ref -q HEAD >/dev/null; then
        fail "Expected a detached checkout: $dir"
    fi
    if [[ "$dir" == "$SOURCE_DIR" ]]; then
        excludes+=("--exclude=/$PROVENANCE")
        if [[ "$EDITION" == classic ]]; then
            excludes+=("--exclude=/user_plugins/callstream/")
            expected="$(classic_tree "$dir")"
        fi
    fi
    git -C "$dir" diff --cached --quiet "$expected" -- || fail "Unexpected staged changes: $dir"
    git -C "$dir" diff --quiet -- || fail "Unexpected unstaged changes: $dir"
    # Include ignored files as well. Builds must use a separate scratch tree.
    unexpected="$(git -C "$dir" ls-files --others "${excludes[@]}")"
    [[ -z "$unexpected" ]] || fail "Unexpected untracked files: $dir"
}

verify_pair() {
    local record="$SOURCE_DIR/$PROVENANCE"
    [[ -f "$record" && ! -L "$record" ]] && source_provenance | cmp -s - "$record" ||
        fail "Missing or changed source provenance. Move the tree aside and retry: $SOURCE_DIR"
    verify_checkout "$SOURCE_DIR" "$REPOSITORY" "$COMMIT"
    verify_checkout "$PLUGIN_DIR" "$CALLSTREAM_REPOSITORY" "$CALLSTREAM_COMMIT"
}

SOURCE_DIR="$SOURCE_PARENT/$RECORDER"
PLUGIN_DIR="$SOURCE_PARENT/$CALLSTREAM_PATH"
if [[ -e "$SOURCE_PARENT" || -L "$SOURCE_PARENT" ]]; then
    [[ -d "$SOURCE_DIR" && ! -L "$SOURCE_PARENT" ]] || fail "Managed source parent already exists: $SOURCE_PARENT"
    verify_pair
    printf 'Verified pinned native source tree: %s\n' "$SOURCE_DIR"
    exit 0
fi

mkdir -p -- "$SOURCE_ROOT"
PREPARE_PARENT="$(mktemp -d "$SOURCE_ROOT/.prepare.$SOURCE_KEY.XXXXXXXX")"
trap 'rm -rf -- "$PREPARE_PARENT"' EXIT
SOURCE_DIR="$PREPARE_PARENT/$RECORDER"
PLUGIN_DIR="$PREPARE_PARENT/$CALLSTREAM_PATH"
git clone --filter=blob:none --no-checkout -- "$REPOSITORY" "$SOURCE_DIR"
git -C "$SOURCE_DIR" checkout --detach "$COMMIT"
if [[ "$EDITION" == classic ]]; then
    git -C "$SOURCE_DIR" apply --index "$PATCH"
    git -C "$SOURCE_DIR" diff --cached --check
fi
git clone --filter=blob:none --no-checkout -- "$CALLSTREAM_REPOSITORY" "$PLUGIN_DIR"
git -C "$PLUGIN_DIR" checkout --detach "$CALLSTREAM_COMMIT"
source_provenance > "$SOURCE_DIR/$PROVENANCE"
verify_pair

mv -Tn -- "$PREPARE_PARENT" "$SOURCE_PARENT"
[[ ! -e "$PREPARE_PARENT" ]] || fail "Managed source parent already exists: $SOURCE_PARENT"
trap - EXIT
printf 'Prepared pinned native source tree: %s\n' "$SOURCE_PARENT/$RECORDER"
