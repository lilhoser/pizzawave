#!/usr/bin/env bash
# Offline. Real Git checkouts, a synthetic classic patch and stub Pro compilers.
set -euo pipefail
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/scripts/patches" "$work/tools"
cp "$scripts"/{prepare_trunk_recorder_source,setup_trunk_recorder}.sh "$work/scripts/"
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_ALLOW_PROTOCOL=file
export GIT_AUTHOR_NAME=Test GIT_AUTHOR_EMAIL=test@example.invalid
export GIT_COMMITTER_NAME="$GIT_AUTHOR_NAME" GIT_COMMITTER_EMAIL="$GIT_AUTHOR_EMAIL"
export GIT_AUTHOR_DATE='2020-01-01T00:00:00+00:00'
export GIT_COMMITTER_DATE="$GIT_AUTHOR_DATE"

reject() {
    local reason="$1"
    shift
    if "$@" > "$work/rejected" 2>&1 || ! grep -Fq -- "$reason" "$work/rejected"; then
        cat "$work/rejected" >&2
        echo "Expected failure containing '$reason' from $*" >&2
        exit 1
    fi
}

mkdir -p "$work/pro/web" "$work/plugin/pro"
echo locked > "$work/pro/Cargo.lock"
echo locked > "$work/pro/web/package-lock.json"
echo 'class Adapter: pass' > "$work/plugin/pro/callstream.py"
echo '# archive' > "$work/plugin/pro/callstream_archive.py"
echo '# optional' > "$work/plugin/pro/requirements-archive.txt"
cat > "$work/plugin/pro/test_callstream.py" <<'PY'
import unittest
import callstream
class TestAdapter(unittest.TestCase):
    def test_adapter(self):
        self.assertIsNotNone(callstream.Adapter())
PY
for dir in classic pro plugin; do
    git init -q "$work/$dir"
    echo "$dir" > "$work/$dir/data"
    echo '*.ignored' > "$work/$dir/.gitignore"
    git -C "$work/$dir" add .
    git -C "$work/$dir" commit -qm base
done
patch="$work/scripts/patches/classic.patch"
echo patched > "$work/classic/data"
git -C "$work/classic" diff --binary > "$patch"
git -C "$work/classic" restore data
lock="$work/scripts/native-dependencies.lock"
cat > "$lock" <<EOF
TRUNK_RECORDER_REPOSITORY="$work/classic"
TRUNK_RECORDER_COMMIT="$(git -C "$work/classic" rev-parse HEAD)"
TRUNK_RECORDER_PATCH="patches/classic.patch"
TRUNK_RECORDER_PATCH_SHA256="$(sha256sum < "$patch" | awk '{print $1}')"
TRUNK_RECORDER_PRO_REPOSITORY="$work/pro"
TRUNK_RECORDER_PRO_COMMIT="$(git -C "$work/pro" rev-parse HEAD)"
CALLSTREAM_REPOSITORY="$work/plugin"
CALLSTREAM_COMMIT="$(git -C "$work/plugin" rev-parse HEAD)"
EOF
root="$work/source cache"
prepare() { bash "$work/scripts/prepare_trunk_recorder_source.sh" --source-root "$root" "$@"; }
stage() { bash "$work/scripts/setup_trunk_recorder.sh" --stage-pro "$@"; }

classic="$(prepare --print-source-dir)"
pro="$(prepare --edition pro --print-source-dir)"
[[ ! -e "$root" && "$classic" != "$pro" ]]
[[ "$(prepare --edition classic --print-source-dir)" == "$classic" ]]
reject 'Usage:' prepare --edition invalid
cp "$lock" "$lock.original"
sed -i 's/^TRUNK_RECORDER_PRO_COMMIT=.*/TRUNK_RECORDER_PRO_COMMIT=main/' "$lock"
reject 'full 40-character' prepare --edition pro
cp "$lock.original" "$lock"
mkdir -p "$(dirname "$classic")"
touch "$(dirname "$classic")/keep"
reject 'parent already exists' prepare
[[ -f "$(dirname "$classic")/keep" ]]
root="$work/valid cache"
classic="$(prepare --print-source-dir)"
pro="$(prepare --edition pro --print-source-dir)"
prepare
prepare --edition classic
[[ "$(cat "$classic/data")" == patched && -d "$classic/user_plugins/callstream/.git" ]]
cp "$patch" "$patch.original"
echo tampered >> "$patch"
reject 'patch hash mismatch' prepare
prepare --edition pro
prepare --edition pro
adapter="$(dirname "$pro")/callstream"
[[ "$(cat "$pro/data")" == pro && -d "$adapter/.git" && ! -e "$pro/user_plugins" ]]
grep -q '"patchSha256": null' "$pro/pizzawave-native-source-provenance.json"
cp "$patch.original" "$patch"
prepare

# A different commit with identical content must invalidate either checkout.
for dir in "$pro" "$adapter"; do
    git -C "$dir" commit -qm wrong --allow-empty
    wrong="$(git -C "$dir" rev-parse HEAD)"
    reject 'Unexpected commit' prepare --edition pro
    [[ "$(git -C "$dir" rev-parse HEAD)" == "$wrong" ]]
    git -C "$dir" checkout -q --detach HEAD^
done
git -C "$adapter" remote set-url origin "$work/other"
reject 'Unexpected repository' prepare --edition pro
git -C "$adapter" remote set-url origin "$work/plugin"
echo modified >> "$adapter/data"
reject 'unstaged changes' prepare --edition pro
grep -q modified "$adapter/data"
git -C "$adapter" restore data
touch "$pro/new.ignored"
reject 'untracked files' prepare --edition pro
[[ -f "$pro/new.ignored" ]]
echo staged > "$classic/data"
git -C "$classic" add data
reject 'staged changes' prepare
[[ "$(git -C "$classic" show :data)" == staged ]]
echo changed >> "$classic/pizzawave-native-source-provenance.json"
reject 'changed source provenance' prepare

# No compilation, package downloads or service operations in this fixture.
cat > "$work/tools/npm" <<'SH'
#!/usr/bin/env bash
set -eu
echo "npm $*" >> "$TRACE"
if [[ "$*" == 'run wasm' && "${CHANGE_LOCK:-}" == 1 ]]; then echo changed >> ../Cargo.lock; fi
SH
cat > "$work/tools/cargo" <<'SH'
#!/usr/bin/env bash
set -eu
echo "cargo $*" >> "$TRACE"
if [[ "$1" == build ]]; then
    mkdir -p target/dist
    echo fixture > target/dist/trunk-pro
fi
SH
chmod +x "$work/tools/"*
export PATH="$work/tools:$PATH" TRACE="$work/commands"
out="$work/staged build"
reject 'Usage:' stage "$out" --service
ln -s "$work/missing" "$work/link"
reject 'already exists' stage "$work/link"
[[ ! -e "$TRACE" && -L "$work/link" ]]
CHANGE_LOCK=1 reject 'changed locked dependencies' stage "$out"
[[ ! -e "$out" ]]
stage "$out"
[[ -x "$out/trunk-pro" && -x "$out/callstream.py" ]]
for file in callstream.py callstream_archive.py requirements-archive.txt; do
    cmp "$work/plugin/pro/$file" "$out/$file"
done
grep -Fq 'cargo build --locked --profile dist -p trunk-pro' "$TRACE"
(cd "$out" && sha256sum -c SHA256SUMS && test "$(wc -l < SHA256SUMS)" -eq 5)
echo preserve > "$out/keep"
reject 'already exists' stage "$out"
[[ "$(cat "$out/keep")" == preserve ]]
echo 'PASS recorder source validation and isolated Pro staging'
