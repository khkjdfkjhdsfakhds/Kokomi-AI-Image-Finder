# AGENTS.md — Kokomi AI Image Finder (macOS Port)

## Project Overview

macOS port (fork) of `kokomichanchan/Kokomi-AI-Image-Finder` delivering full feature and UX parity on Apple Silicon (`osx-arm64`) using .NET 10, SkiaSharp, the single-file `web/index.html` UI, and a native AppKit/WebKit desktop host with a companion menu bar item.

Keep portable C# business logic in `src/` and `web/index.html` closely aligned with upstream so future upstream changes remain easy to merge/rebase.

## Iron Rules & Guardrails

1. **GPL-3.0 Compliance**: Preserve the `GPL-3.0` license. Any NuGet or native dependency added MUST be GPL-3.0 compatible (MIT/Apache/BSD such as `SkiaSharp` + `SkiaSharp.NativeAssets.macOS`; NEVER commercial split-licensed libraries like SixLabors.ImageSharp v2+). Keep upstream author attribution and note that Kokomi character artwork (`assets/` icon & `docs/images/`) remains copyrighted by the original author outside GPL-3.0.
2. **Data Separation**: Never write mutable runtime state (`tiefsee_filter_config.json`, `tiefsee_filter_cache.jsonl`, `thumb_cache`, `image_hashes.tsv`, `qce_synced_files.json`, logs) inside the `.app` bundle or executable directory. Always default to `~/Library/Application Support/Kokomi-AI-Image-Finder` on macOS and honor `--data-dir=<path>` for isolated testing.
3. **Upstream Parity & Thin Platform Adapters**: Keep the existing `/api/*` HTTP contracts and portable `src/` core logic intact. Isolate macOS-specific behaviors (imaging, pasteboard, pickers, Finder reveal, viewer discovery/launch, NTQQ paths, POSIX atomic replace/hardlinks, TCP port owner lookup) behind clean macOS adapter boundaries.
4. **Privacy & Safety**: Automated tests MUST use synthetic fixtures in temporary directories and an isolated `--data-dir`. NEVER scan, read, or mutate the user's real personal QQ folders or personal image libraries during tests. Keep log redaction active for QQ numbers, group IDs/names, and macOS usernames.
5. **No Fake Verification**: Never claim completion based solely on builds or mocked unit checks. Verify against real HTTP endpoints, real synthetic image/QQ/QCE fixtures, `node --check` on `web/index.html` inline scripts, native pasteboard readback, and the packaged `.app` lifecycle.
6. **Format & Encoding Hygiene**: All JSON/config/map readers (including streaming readers) MUST tolerate UTF-8 BOM (`0xEF 0xBB 0xBF`) and be covered by BOM-prefixed tests. Preserve each modified file's original LF or CRLF line endings; run `git -c core.whitespace=cr-at-eol diff --check` before committing.
7. **No Silent QCE History Truncation**: QCE export MUST NEVER mark a group's history complete after a short fallback truncation on `2004000` / `2004007`; track explicit per-group checkpoints (`earliest_done`, `latest_done`, `history_complete`).
8. **TDD & Zero-Error Real-Data Verification**: Implement each ticket red-green (failing regression/feature test first, then minimal implementation). Real-data benchmark/acceptance runs MUST report `0` `[ERROR]` lines in `运行日志.log`. Never push, file issues, or comment on `upstream` (`kokomichanchan/Kokomi-AI-Image-Finder`).

## Build & Verification Commands

- Build the signed app with `./scripts/build-macos.sh`. Output is `dist/Kokomi-AI-Image-Finder.app`.
- Run the complete synthetic HTTP, native and browser verification with `./scripts/verify-macos.sh`. Completion requires a signed bundle launch, healthy backend, clean quit and complete HTTP route coverage.
- The full verification run builds only in a private `/tmp` directory, uses synthetic QQ/QCE trees and an ephemeral loopback QCE service, and includes the signed WebKit QCE flow. Fixture processes may be signaled only after their executable and explicit `--data-dir` match the fixture.
- Check inline JavaScript with `python3 scripts/check-web-js.py`.
- For installation, CLI flags, and verification commands, read [docs/macos.md](docs/macos.md). Use its signed host test entry point for embedded WebKit and Launch Services changes.

## Agent skills

### Issue tracker

GitHub Issues on `khkjdfkjhdsfakhds/Kokomi-AI-Image-Finder` (never file issues against upstream `kokomichanchan/Kokomi-AI-Image-Finder`). See `docs/agents/issue-tracker.md`.

### Triage labels

Canonical 5-label vocabulary (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context layout (`GLOSSARY.md` + `docs/adr/`). See `docs/agents/domain.md`.
