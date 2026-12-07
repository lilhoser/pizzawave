# Agent Instructions

## Task follow-through and NEXT

- Carry out every available, authorized step that advances the user's request,
  including verification and any required closeout. Continue through routine
  decisions, recoverable failures, and obvious next actions without waiting for
  the user to prompt you again. Make reasonable, reversible assumptions when
  they let you proceed.
- Pause only when an essential decision, explicit authorization, credential,
  physical action, or external dependency prevents further progress. Finish
  independent work first. End the final reply with `NEXT` and state the exact
  action needed, who must take it, and what result to report when applicable.
  If the task is complete, end with `NEXT` and say that no action is needed.
- Preserve existing safety, authorization, and deployment requirements.

## Questions and chat communication

- Ask all questions in the actual chat conversation.
- Never open a Codex pop-up chat, question dialog, option picker, onboarding
  panel, or separate input window to ask for clarification, preferences,
  permission, or confirmation.
- Do not use `request_user_input`, `request_user_input_async`,
  `request_onboarding_input`, `request_option_picker`, or
  `request_environment_input` to ask questions. Write a normal chat message
  instead and wait for the user's reply when an answer is required.


## Browser and computer-use policy

- Do not use the `computer-use` skill, native desktop automation, or native
  mouse/keyboard control unless the user explicitly requests that method.
- For websites and web applications, use ChatGPT/Codex's built-in browser and
  browser tools instead.
- A request to inspect a dashboard, screenshot, or website does not authorize
  the computer-use skill or native desktop control.
- If the built-in browser cannot complete the task, explain the limitation in
  normal chat. Do not fall back to computer use without an explicit user request.


This repository contains the PizzaWave engine, web UI, Setup tooling, RF
validation workflow, deployment scripts, and operational documentation.

## Worktree Rule

Always create a local git worktree before doing repo work.

- Do not make changes directly in a user's existing checkout.
- Use a branch name with a clear prefix, such as `codex/`, `claude/`, or
  `agent/`.
- Prefer a sibling directory under `C:\projects`, for example:

```powershell
git worktree add C:\projects\pizzawave-my-task -b codex/my-task <base-branch>
```

- If a task must continue in an existing worktree, first run `git status` and
  identify unrelated dirty changes. Do not overwrite or revert user work.

## Build And Test

- Backend tests:

```powershell
dotnet test C:\projects\pizzawave\pizzad.Tests\pizzad.Tests.csproj --no-restore
```

- Web UI lives under `pizzad/web`.
- Built web assets are checked into `pizzad/wwwroot`.
- If web source changes, rebuild the UI before committing generated assets.

## Deployment Helpers

- Use the automatic direct-deploy helper for development deployments:

```powershell
.\scripts\deploy_pizzad_tar.ps1 -HostName radio-receiver -Rid linux-arm64
```

- `radio-receiver` resolves to the radio Pi. The owner's managed personal key must
  be available in the configured agent. See [SSH access](docs/ssh-access.md)
  for the attended Windows shortcut and other client choices.
  Do not recreate the retired PizzaWave test key or use a human vault as an
  unattended service credential.
- The helper hashes deployable inputs and compares them with the live manifest.
  It performs only a health check when nothing changed, automatically uses a
  no-restart web-only deployment for frontend changes, and publishes/restarts
  only for backend changes. Do not manually choose a full deployment for a UI
  change.
- `-WebOnly` and `-BackendOnly` remain explicit overrides. `-ForceBuild`
  invalidates local build caches; `-ForceDeploy` repeats the smallest valid
  deployment. Use `-BackendOnly -ForceDeploy` only when a full reinstall is
  genuinely required.
- The helper prints per-stage timing and must fail on any build, archive,
  upload, remote-install, or health-check error.
- Do not restart `trunk-recorder` as part of deploy verification unless the user
  explicitly asks. Verify `pizzad` health with `/api/v1/health`.

## Attended SSH client on Windows

- Use PuTTY Plink and PSCP with the existing Pageant/KeeAgent identity for
  attended Windows SSH and uploads. OpenSSH may read the host configuration
  with `-G` to resolve aliases. A failed OpenSSH login does not establish that
  the owner key is unavailable.
- Use `-batch -agent` with a reviewed saved session or explicit user, host and
  port. Pin an already trusted host key or use a verified PuTTY cache. Never
  accept an unfamiliar key automatically or bypass host-key checks.
- Preserve credentials, agent ownership and deployment authorization. Keep
  non-Windows clients and separately approved unattended identities on their
  existing arrangements.

## Repo Map

- `pizzad/`: engine, API server, AI incident logic, Setup, RF validation, TR health,
  transcription, embeddings, and web hosting.
- `pizzad.Tests/`: .NET test suite.
- `pizzad/web/`: React/Vite web UI source.
- `scripts/`: deployment, setup, diagnostics, and replay helpers.
- `docs/`: operator docs, status docs, architecture notes, and field notes.

## Public repository

- Keep deployment hostnames, addresses, credentials, live diagnostics, and
  recovery records in private deployment storage. Use synthetic examples in
  public docs, fixtures, and generated assets.

## Setup And RF Diagnostics

- Treat [docs/rf-path-survey-mode.md](docs/rf-path-survey-mode.md) as the
  canonical Setup RF validation workflow reference.
- For field antenna comparisons, use the deployment's private field runbook
  and evidence record.
- Prefer PizzaWave API endpoints for Setup, TR health, and RF analysis.
  Do not use old user-local Codex RF diagnostic skills or standalone scripts as
  the primary workflow.
- For 30-minute antenna A/B baselines, record exact Unix start/end timestamps
  and use the troubleshooting/RF analysis API for that fixed window. Do not use
  `control_channel_quality` for 30-minute A/B evidence because that experiment
  is intentionally capped at 900 seconds.

## Engineering Rules

- Prefer existing services and patterns over new abstractions.
- Keep changes scoped to the requested task.
- Do not mutate production data, rerun backfills, purge history, or restart
  unrelated services unless the user explicitly asks.
- Treat RAG and embeddings as retrieval aids, not proof of incident membership.
- For incident architecture work, prefer side-by-side replay or shadow telemetry
  before changing live persistence.
- When diagnosing AI completion endpoints, do not assume a service calling
  `localhost` means the model is physically loaded on that same host. LM Studio
  LMLink can expose a local OpenAI-compatible endpoint that forwards to a model
  running on another machine. In this repo's operating environment, local
  `localhost:1234` completion calls may be normal when LM Studio/LMLink is in
  use. Verify the LM Studio/LMLink topology and generation health before calling
  this an anomaly.

## Durable Design

Whenever capabilities, services, or dependencies are added, changed, or removed,
review the affected health metrics and Radio AOR reporting before declaring the
task complete. Reuse existing assessors, verify useful operation and source
freshness, revisit protection/coverage, and record remaining gaps. Keep detailed
rules here and bounded area summaries upstream. This review does not authorize
new machine dependencies, credentials, or live changes; obtain explicit approval
for those additions and follow the deployment rules.

- Prefer durable architectural fixes over narrow special-case patches.
- Avoid regex-driven fixes when a structured parser, schema, typed model,
  database constraint, replay test, or server-side evidence contract would solve
  the problem more generally.
- Regex is acceptable for low-level extraction and normalization, such as
  addresses, route markers, spoken numbers, 10-codes, punctuation cleanup, and
  obvious status tags.
- Keep any remaining regex behind named helpers with focused tests. Do not let
  scattered regex checks become the authority for product behavior.
- When fixing a bug, look for the ownership boundary that should prevent the
  whole class of failure, not just the observed input string.

## Git Hygiene

- Commit focused changes with a clear message.
- Before integrating a task branch into `main`, always squash its task commits
  into one cohesive commit. Do not add merge commits or preserve incremental
  experiment/checkpoint commits on `main` unless the user explicitly requests
  their history be retained.
- Do not include temporary artifacts, local telemetry dumps, or unrelated
  generated files unless they are intentionally part of the task.
- Before committing, run `git status --short` and review the exact file list.
- Push only when the user asks or when the task explicitly includes publishing.
