# Receiver and transcription work handoff

This branch combines two independently tested changes. The deployed baseline
for this work is the tree of `1853818` (also the tree of `f0fbcf7`). A local
branch or a test pass does not establish deployment. Read the current private
site record before any field operation. This public note contains no live
settings or receiver identities.

## Two receivers listening to different systems

Use one recorder per device, a different state directory, service and status
port for each, and a distinct short name matching the correct catalog. The
ordinary Callstream listener can accept both. The system short name is part
of the call key. The two independent recorders can both use local system
number zero. Count delivery by system short name, time and call number. Keep
the diversity feature off in this topology. A second network can carry new
traffic but cannot recover a failed recording from the first network.

Check each receiver's direct station identity, advancing valid control
messages, rejected messages, sample drops, assigned unencrypted calls and
retained or delivered audio. Then verify independent application rows,
transcription outcomes and idle versus failed services. The primary radio
monitor alone cannot certify a separate recorder. A quiet group may offer
no opportunity. Never inject a synthetic call into production to prove it.

## Bandwidth candidate

Start with [remote transcription](remote-faster-whisper.md#lossless-uploads)
and [reporting](sdr-health-reporting.md). The server can advertise
`pcm16-zlib-v1` to a compatible client. Unsupported combinations retain WAV.
The client records each attempt, including fallbacks. Keep model and audio
fixed for comparisons. Measure whole requests, retries, queue pressure and
CPU separately from router traffic. The offline savings estimate is not a
live network measurement. Validate the server before a limited client release
and retain the original route for rollback. Any release needs normal site
approval. No credentials or devices are necessary to run the synthetic suite.

## Same-site diversity candidate

Use this only for two trusted, independent recordings of the **same**
physical site and policy. The port identifies the receiver. A radio source ID
identifies a transmitter. Matching local system numbers and short names
cannot prove two recorders were tuned to the same physical site. Verify
that separately. Two copies sent directly to the ordinary port can create
duplicate work. Do not route an unrelated second system to the auxiliary port.

Synthetic example for an isolated lab

```json
{
  "ingest": {
    "callstreamBind": "127.0.0.1",
    "callstreamPort": 19001,
    "maxConcurrentClients": 4,
    "diversity": {
      "mode": "shadow",
      "systemShortName": "example-site",
      "systemNumber": 0,
      "alternatePort": 19002
    }
  }
}
```

- `off` is the default. `shadow` observes candidates without delaying the
  primary. `select` can choose one complete alternate recording under the
  original primary key. Only a primary creates an application call. An
  unmatched alternate never creates a job. This does not provide failover
  during complete loss of the primary control channel.
- The current code looks for overlapping starts within one second on the same
  group, frequency, phase and slot. It requires compatible decoder spans and
  rejects conflicting known source IDs. Evidence checks use reported frames,
  timestamps and sample lengths. The quality thresholds are at least ten bad
  frames and five percent on the primary, and at least 25 frames, at most one
  percent bad and peak above 32 on the alternate. These indicators do not
  establish intelligibility or transcription accuracy.
- Healthy calls go straight through. Selection may hold a damaged primary for
  500 ms, leaving a primary client slot available. Use at least two client
  slots. The comparison cache is limited to 15 seconds, 256 entries and
  8 MiB. Verify the `receiverDiversity` counters, listener health, last
  evidence and actual delivery separately. Watch ambiguity, overflows,
  bypasses, missing peers, duplicate primaries and delivery errors.
- Before any selection release, reconcile the one-second code tolerance
  against the earlier 100 ms replay rule, verify unknown transmitter IDs and
  split calls on held-out data, test malformed metadata, and measure storage
  contention on the target class of machine. Compare with shadow decisions
  across weak and strong periods. Check recovered facts and lost facts,
  including ties and ungradable audio. Do not assume a net benefit.

## Reproduce the combined checks

From an isolated worktree with .NET 9 and the Python server test dependencies
including FastAPI, httpx and python-multipart installed, run

```powershell
dotnet restore .\pizzad.Tests\pizzad.Tests.csproj
dotnet test .\pizzad.Tests\pizzad.Tests.csproj --no-restore
python -B -m unittest discover -s scripts/tests -p test_remote_faster_whisper_server.py
```

The combined harness registers the same uploader dependency as the pipeline.
The tests exercise a temporary database, local synthetic socket traffic and an
in-process test recognizer. No model download, radio restart or historical
backfill is required. The original independent branches already contributed
their changes to this tree. Do not apply them again.
