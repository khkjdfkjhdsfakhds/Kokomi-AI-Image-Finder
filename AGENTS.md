# AGENTS.md — Kokomi AI Image Finder (macOS Port)

## Project Overview & Key Paths

macOS port (fork) of `kokomichanchan/Kokomi-AI-Image-Finder` delivering feature and UX parity on Apple Silicon (`osx-arm64`) using .NET 10, SkiaSharp, the single-file `web/index.html` UI, and a native AppKit/WebKit desktop host with a companion menu bar item.

- **Repo workspace**: `~/Documents/Agents/Kokomi-AI-Image-Finder`
- **Installed app**: `/Applications/Kokomi-AI-Image-Finder.app`
- **Runtime data dir**: `~/Library/Application Support/Kokomi-AI-Image-Finder`
- **Branch state**: Active macOS development is on `feat/macos-port` (based on `upstream/main` `v1.42` / `ea5619c`). `main` (`b898d7e`) currently holds only the initial agent-docs scaffold and does not yet include Phases 1–3.

Keep portable C# business logic in `src/` and `web/index.html` closely aligned with upstream so future upstream merges stay clean.

## Before Starting Any Task (Read First)

Read these project docs before investigating code, editing files, building, or running QCE/QQ flows:

1. `.codex-local/PROJECT_CONTEXT.md` (gitignored local state, real-machine snapshot, audit notes, and runbooks).
2. [docs/handoff/README.md](docs/handoff/README.md) (sanitized repo handoff, verified defect backlog, test blind spots, and open user decisions).
3. [docs/BUGS.md](docs/BUGS.md) (consolidated bug ledger: current status, root causes, verified fixes, and anti-regression checklist — keep updated whenever bugs are discovered, fixed, or re-verified).
4. [GLOSSARY.md](GLOSSARY.md) and [docs/macos.md](docs/macos.md).

**Verification rule**: Never trust prior conversation conclusions, handoff notes, or docs at face value. Independently re-verify source code (`file:line`), git state, installed app behavior, live HTTP endpoints, and runtime files with commands before acting or reporting.

## Iron Rules & Guardrails

1. **GPL-3.0 Compliance**: Preserve the `GPL-3.0` license. Any NuGet or native dependency added MUST be GPL-3.0 compatible (MIT/Apache/BSD such as `SkiaSharp` + `SkiaSharp.NativeAssets.macOS`; NEVER commercial split-licensed libraries like SixLabors.ImageSharp v2+). Keep upstream author attribution and note that Kokomi character artwork (`assets/` icon & `docs/images/`) remains copyrighted by the original author outside GPL-3.0.
2. **Data Separation**: Never write mutable runtime state (`tiefsee_filter_config.json`, `tiefsee_filter_cache.sqlite`, `-wal`/`-shm`, `image_sources.tsv`, `image_hashes.tsv`, `image_anim.tsv`, `tomato_checked.tsv`, `qq_map.json`, `qce_export_state.json`, `qce_synced_files.json`, `viewer_queues.json`, `thumb_cache`, `drag-cache`, logs) inside the `.app` bundle or executable directory. Legacy `tiefsee_filter_cache.jsonl` is deprecated post-migration. Always default to `~/Library/Application Support/Kokomi-AI-Image-Finder` on macOS and honor `--data-dir=<path>` for isolated testing.
3. **Upstream Parity & Thin Platform Adapters**: Keep the existing `/api/*` HTTP contracts and portable `src/` core logic intact. Isolate macOS-specific behaviors (imaging, pasteboard, pickers, Finder reveal, viewer discovery/launch, NTQQ paths, POSIX atomic replace/hardlinks, TCP port owner lookup, SQLite cache) behind clean macOS adapter boundaries.
4. **Privacy & Safety**: Automated tests MUST use synthetic fixtures in temporary directories and an isolated `--data-dir`. NEVER scan, read, or mutate the user's real personal QQ folders or personal image libraries during tests. Keep log redaction active, and **NEVER post real QQ numbers, QQ group IDs/names, or macOS usernames in public GitHub issues/comments, commits, PRs, or tracked docs** (`khkjdfkjhdsfakhds/Kokomi-AI-Image-Finder` is public). Keep `~/.qq-chat-exporter/resources` strictly at `0` files / `0 B`.
5. **No Fake Verification**: `./scripts/verify-macos.sh` alone is NOT sufficient for release claims because it skips `--release` (`KOKOMI_BUILD_HOST_TESTING=0`), `--keyboard`, real TCC/Finder drag, and large-scale/real QCE behavior. Never claim completion based solely on builds or mocked unit checks; verify real HTTP endpoints, synthetic fixtures, `node --check` on `web/index.html`, native pasteboard readback, and packaged `.app` behavior, and explicitly disclose unverified boundaries.
6. **Format & Encoding Hygiene**: All JSON/config/map readers (including `JsonCompatibility` string overloads and streaming readers) MUST tolerate UTF-8 BOM (`0xEF 0xBB 0xBF`) and be covered by BOM-prefixed tests. Preserve each modified file's original LF or CRLF line endings; run `git -c core.whitespace=cr-at-eol diff --check` before committing.
7. **No Silent QCE History Truncation**: QCE export MUST NEVER mark `history_complete: true` after a short fallback truncation on `2004000` / `2004007` OR when only a recent `qce_new_group_days` window was exported. Track explicit per-account/per-session checkpoints (`earliest_done`, `latest_done`, `pending_gap`, `history_complete`).
8. **TDD, Zero-Error Real-Data Verification & Small-Slice Delivery**: Implement each ticket red-green (failing test first, then minimal fix). Real-data benchmark/acceptance runs MUST report `0` `[ERROR]` lines in `运行日志.log`. Work in focused, reviewable slices; clean up temporary `.app` builds without leaving full `.app` backups; NEVER push, file issues, or comment on `upstream` (`kokomichanchan/Kokomi-AI-Image-Finder`).

## Build, Verification & Upgrade Commands

- Build signed app: `./scripts/build-macos.sh` -> outputs `dist/Kokomi-AI-Image-Finder.app`.
- Run isolated synthetic verification suite: `./scripts/verify-macos.sh` (builds in `/tmp`, uses synthetic QQ/QCE fixtures and an ephemeral loopback QCE server; fixture processes may be signaled only after executable + `--data-dir` match).
- Verify production (non-test-hook) bundle and keyboard responder chain separately:
  - `python3 -u tests/app.py dist/Kokomi-AI-Image-Finder.app --release`
  - `python3 -u tests/app.py dist/host-test/Kokomi-AI-Image-Finder.app --keyboard` (built with `KOKOMI_BUILD_HOST_TESTING=1`)
- Check inline JavaScript: `python3 scripts/check-web-js.py`.
- Check whitespace and line endings: `git -c core.whitespace=cr-at-eol diff --check`.
- See [docs/macos.md](docs/macos.md) for installation, CLI flags, and desktop/QCE test entry points.

## Agent skills

### Issue tracker

GitHub Issues on `khkjdfkjhdsfakhds/Kokomi-AI-Image-Finder` (never file issues against upstream `kokomichanchan/Kokomi-AI-Image-Finder`; never include real QQ/group IDs or usernames). See `docs/agents/issue-tracker.md`.

### Triage labels

Canonical 5-label vocabulary (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context layout (`GLOSSARY.md` + `docs/adr/`, noting `docs/adr/` is not yet populated). See `docs/agents/domain.md`.
