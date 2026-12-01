# SSH access to the PizzaWave radio Pi

`radio-receiver` is the radio Pi, account `operator`, port 22, reached through the
existing Tailscale address `203.0.113.92`. It is separate from primary host and from
the disconnected `radio-receiver`. This change does not install Tailscale or create
another network route.

For attended Windows access, use PuTTY with the owner's existing Pageant or
KeeAgent identity. On analysis-host, `ssh radio-receiver` and `ssh radio-receiver` in a fresh
PowerShell session route to the pinned `radio-receiver` PuTTY session. You can also
invoke `plink -load radio-receiver` directly. KeePass and KeeAgent must have loaded
the owner key. The aliases in `.ssh/config` supply the connection details for
scripts. They are local to each machine.

For another client, configure the same destination and account using that
user's own authorized key and local agent. Do not copy a Windows Pageant pipe
name or another person's private key. An ordinary OpenSSH agent is also
supported; the deployment scripts do not require Pageant or KeePass itself.
Verify the server host key before trusting a new client connection.

The standard attended deployment command is:

```powershell
.\scripts\deploy_pizzad_tar.ps1 -HostName radio-receiver -Rid linux-arm64
```

For a Windows alias configured for Pageant, the helper reads the alias with
OpenSSH `-G`, pins fingerprints from the existing trusted known-host records,
and uses Plink for commands and PSCP for uploads. It uses the configured public
key selector when present. The frontend helper uses the same transport.
Native OpenSSH configurations and explicit OpenSSH private-key paths still use
`ssh` and `scp` with strict host-key checking. An explicitly supplied `.pub`
selector needs the corresponding private key loaded in the selected agent.
Unattended jobs require their own separately approved service identity.

The former `pizzapi_rpi_test_ed25519` identity is being retired under the
Example Site machine-by-machine key audit. Historical field notes may name it;
they are not current login instructions. The authoritative retirement evidence
is in `example-site/docs/infrastructure/backup-and-recovery.md`.
