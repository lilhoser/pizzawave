# Building and recovering a recorder pair

[`scripts/native-dependencies.lock`](../scripts/native-dependencies.lock)
pins classic Trunk Recorder, the optional Trunk Recorder Pro fork and the
single Callstream revision used by both. A PizzaWave deployment copies the
build inputs. It never runs either recorder build or switches a service.

## Check the sources

Run from the PizzaWave repository root on Linux. Omit `--edition pro` for
classic. Add `--print-source-dir` to report just the path without preparing it.

```bash
bash scripts/prepare_trunk_recorder_source.sh --source-root "$HOME/recorder-src"
bash scripts/prepare_trunk_recorder_source.sh --source-root "$HOME/recorder-src" --edition pro
```

The helper verifies the detached commits, repositories, patch and
`pizzawave-native-source-provenance.json` before reuse. If verification
fails, keep the suspect directory for inspection and use a new source root.
Build outside the cache. Even ignored files can affect a build.

## Classic remains the Setup default

Setup's explicit source-build action uses `setup_trunk_recorder.sh --build`.
It installs build dependencies, compiles the recorder and C++ Callstream
plugin together, runs CTest, then installs both. The temporary, checksum-checked
core patch exposes `started_from_update`. The plugin receives `Call_Data_t`
by value, so a change to its size requires a matched rebuild. CMake rewrites
the plugin's temporary RUNPATH during installation. Keep the installed pair
and both records together.

- `/usr/local/bin/trunk-recorder.provenance.json`
- `/usr/local/lib/trunk-recorder/libcallstream.so.provenance.json`

## Stage Pro separately

Use an unprivileged Linux build account with Python 3.9 or newer,
Rust 1.99 or newer, Node 22 or newer, the `wasm32-unknown-unknown` target and the
`wasm-bindgen-cli` version matching the fork's `Cargo.lock`.
The fork already includes P25 assignment starts and retained transmission
ranges. Do not apply either Callstream patch again.

```bash
bash scripts/setup_trunk_recorder.sh --stage-pro "$HOME/recorder-candidate"
(cd "$HOME/recorder-candidate" && sha256sum -c SHA256SUMS)
```

This standalone command requires a new directory under an existing parent.
It tests the Python adapter, builds the embedded interface, tests the Rust
core and stages `trunk-pro`, executable `callstream.py`, its sibling
`callstream_archive.py`, `requirements-archive.txt`, source provenance and
checksums. It leaves system packages, configuration and services alone.
Archive transport stays disabled by default. Staging the requirements file
does not install the optional Python dependency or configure an archive.
See the [archive trial and recovery instructions](https://github.com/lilhoser/callstream/blob/a2b8a794d5c93b6e06fd41991febf50a74c498cd/pro/ARCHIVE.md)
for that adapter version.

## Verify a candidate

Run these offline checks from the repository root. The Linux fixture builds
throwaway Git repositories and substitutes test compilers. The PowerShell
check exercises real deployment input hashes and temporary files.

```sh
bash scripts/tests/test_prepare_trunk_recorder_source.sh
pwsh -NoProfile -File scripts/tests/test_deploy_pizzad_inputs.ps1
```

For the adapter, use the Pro source pair prepared above. Run with and
without the optional transport so a missing dependency cannot silently
skip the SFTP tests. The tests use a loopback server, synthetic calls and
ephemeral credentials. They require no recorder or archive account.

```bash
set -e
pro="$(bash scripts/prepare_trunk_recorder_source.sh --edition pro \
    --source-root "$HOME/recorder-src" --print-source-dir)"
adapter="$(dirname "$pro")/callstream/pro"
python3 -B -S -m unittest discover -s "$adapter"
venv="$(mktemp -d)"
python3 -m venv "$venv"
"$venv/bin/python" -m pip install -r "$adapter/requirements-archive.txt"
"$venv/bin/python" -B -c 'import paramiko'
"$venv/bin/python" -B -m unittest discover -s "$adapter" -v
```

## Acceptance and recovery

Keep the previous recorder, plugin or adapter files, configuration and
provenance as one rollback set in private storage. Only switch or restore
that set during an approved maintenance window.

Check Setup and System for the intended running recorder. Compare fresh
classic TR Health or native Pro RF status with new audio persisted in
PizzaWave. For Pro P25 calls with retained ranges, verify
`AudioMappingStatus=exact_reconstructed` and compare total transmission
samples with the WAV. Missing or invalid ranges leave the timeline
unavailable. If archiving is enabled, verify a new
[archive receipt and playback](archived-call-audio.md) separately.

Confirm recent `/api/v1/health` and Radio AOR observations at their original
source times. A pipeline report alone cannot confirm RF reception, the
running recorder's build identity or archive protection.
