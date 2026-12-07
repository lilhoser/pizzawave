# Archived call playback

PizzaWave can play a call from a Callstream archive when its local WAV has
been removed. For an archived call, PizzaWave looks up a verified recording
receipt, opens the original packet over host-key-pinned SFTP, and compares
the call identity and PCM SHA-256 before returning WAV audio. Full-call
playback supports byte ranges, and transmission playback uses the sample
offsets in the call database.

An operator enables archive playback by supplying the
`pizzawave-archive-audio.json` service credential. It carries the archive
host, port, root, account, host-key fingerprint, and the path to a separate
SQLite receipt catalog. Store the credential through the deployment's
protected secret mechanism.

The catalog's `verified_audio` table maps `call_id` and `audio_path` to
`archive_path`, `packet_bytes`, `sample_rate`, `samples`, and the binary
`pcm_sha256` digest. Commit the receipt after verifying the archive packet
and local PCM, before expiring a recorded WAV. Keep the catalog with the
call database and application configuration in the recovery workflow.
