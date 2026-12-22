"""Measure the v2 release backend on a real, isolated 200k+ file corpus."""
import argparse
from contextlib import contextmanager
from io import BytesIO
import json
import math
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile
from threading import Event, Thread
import time

from PIL import Image
from PIL.PngImagePlugin import PngInfo

from host import backend, request, wait_for
from v2_migration import _legacy_v144_backend, _wait_idle

ROOT = Path(__file__).resolve().parents[1]
COUNT = 201_600
AI_COUNT = COUNT // 20
BACKEND = "dist/Kokomi-AI-Image-Finder.app/Contents/Resources/Backend/Kokomi.Backend"


def report(phase, **metrics):
    print(json.dumps({"phase": phase, **metrics}, sort_keys=True), flush=True)


def legacy_build(home):
    checkout = home / "v144"
    checkout.mkdir()
    archive = home / "v144.tar"
    subprocess.run(["git", "archive", "-o", str(archive), "feat/macos-stabilization-v2"], cwd=ROOT, check=True)
    subprocess.run(["tar", "-xf", str(archive), "-C", str(checkout)], check=True)
    assert (checkout / "version.txt").read_text().strip() == "1.44"
    subprocess.run(["./scripts/build-macos.sh"], cwd=checkout, check=True,
                   env={**os.environ, "KOKOMI_CODESIGN_IDENTITY": "-", "KOKOMI_BUILD_HOST_TESTING": "0"})
    return checkout / BACKEND


def png_bytes(prompt=None):
    info = PngInfo()
    if prompt:
        info.add_text("Software", "NovelAI")
        info.add_text("Source", "nai-diffusion-4-5-full")
        info.add_text("Description", prompt)
        info.add_text("Comment", json.dumps({"prompt": prompt, "steps": 28, "seed": 12345, "scale": 5}))
    buf = BytesIO()
    Image.new("RGB", (16, 16), (40, 120, 200)).save(buf, format="PNG", pnginfo=info)
    return buf.getvalue()


def make_corpus(home):
    roots = []
    plain = png_bytes()
    ai = png_bytes("benchmark, blue sky")
    match = png_bytes("benchmark, placeholder_trial")
    qq = home / "Library/Containers/com.tencent.qq/Data/Library/Application Support/QQ"
    old = time.time() - 72 * 3600
    for account in range(2):
        pic = qq / f"nt_qq_benchmark{account}/nt_data/Pic"
        roots.append(pic)
        for month in range(1, 13):
            leaf = pic / f"2024-{month:02d}/Ori"
            leaf.mkdir(parents=True)
            start = (account * 12 + month - 1) * (COUNT // 24)
            for i in range(start, start + COUNT // 24):
                (leaf / f"{i + 1:032x}.png").write_bytes(
                    match if i % 40 == 0 else ai if i % 20 == 0 else plain
                )
            os.utime(leaf, (old, old))
    return roots, plain


@contextmanager
def sample_rss(process, phase):
    stop = Event()
    samples = []

    def sample():
        while not stop.is_set():
            value = subprocess.run(["ps", "-p", str(process.pid), "-o", "rss="],
                                   capture_output=True, text=True, check=False).stdout.strip()
            if value.isdecimal():
                samples.append(int(value))
            stop.wait(0.2)

    thread = Thread(target=sample)
    thread.start()
    try:
        yield
    finally:
        stop.set()
        thread.join()
        assert samples, phase
        report(phase + "_memory", peak_sampled_rss_kib=max(samples), rss_samples=len(samples))


def api_status(url):
    return request(url, "/api/scan_status", timeout=120)


def reconcile(url, phase):
    status = _wait_idle(url, timeout=600)
    telemetry = status["reconcile_telemetry"]
    assert status["total"] == COUNT and not status.get("scan_error"), status
    assert telemetry["first_queryable_ms"] >= 0
    assert telemetry["skipped_dirs"] == 24, telemetry
    report(phase, **telemetry)
    return status


def background(url):
    def ready():
        status = api_status(url)
        for key in ("tomato", "same", "recheck", "ph_params", "anim"):
            if status[key + "_running"] or status[key + "_done"] < status[key + "_total"]:
                return None
        return status if status["ph_params_done"] >= AI_COUNT else None

    started = time.monotonic()
    status = wait_for(ready, seconds=600)
    report("background_workers", wait_ms=(time.monotonic() - started) * 1000,
           **{f"{key}_done": status[f"{key}_done"] for key in ("tomato", "same", "recheck", "ph_params", "anim")})


def exercise_warm(url, roots, plain):
    status = reconcile(url, "warm_restart")
    telemetry = status["reconcile_telemetry"]
    assert telemetry["files_opened"] == telemetry["full_reproject_count"] == 0, telemetry

    arrived = roots[0] / "2024-12/Ori" / ("f" * 32 + ".png")
    started = time.monotonic()
    arrived.write_bytes(plain)

    def watcher_arrived():
        after = api_status(url)
        return after if after["watch_added"] == status["watch_added"] + 1 and after["stats"]["all"] == COUNT + 1 else None

    after = wait_for(watcher_arrived, seconds=90)
    full = after["full_reproject_count_total"] - status["full_reproject_count_total"]
    report("watcher_arrival", wall_ms=(time.monotonic() - started) * 1000, full_reproject_count=full)
    assert full == 0, after

    background(url)
    rule = {"id": "benchmark", "name": "Benchmark", "enabled": True,
            "conditions": [{"field": "positive", "op": "contains_any", "value": "placeholder_trial"}]}
    for name, body in (("ph_switch", {"on": True}), ("ph_rules", {"rules": [rule], "filter_on": True})):
        before = api_status(url)["ph_telemetry"]
        started = time.monotonic()
        result = request(url, "/api/" + name, body, timeout=120)
        elapsed = (time.monotonic() - started) * 1000
        report(name + "_foreground_http", wall_ms=elapsed)
        assert result.get("ok") and elapsed < 200, (name, elapsed, result)
        if name == "ph_rules":
            assert result["counting"], result

        def recount_done():
            quick = request(url, "/api/ph_rules?quick=1", timeout=120)
            telemetry = api_status(url)["ph_telemetry"]
            if quick["counting"] or telemetry["recount_running"]:
                return None
            return quick, telemetry

        quick, ph = wait_for(recount_done, seconds=600)
        report(name, **ph)
        assert ph["last_edit_full_reproject_count"] == ph["last_edit_files_opened"] == 0, ph
        if ph["recount_seq"] > before["recount_seq"]:
            assert ph["recount_files_opened"] == ph["recount_full_reproject_count"] == 0, ph
        if name == "ph_rules":
            assert ph["recount_seq"] > before["recount_seq"] and quick["matched"] == AI_COUNT // 2, (quick, ph)

    before = api_status(url)
    durations = []
    for index in range(60):
        source = ("all", "meta")[index % 2]
        spec = {"source": source, "page": 1 + index // 2, "page_size": 60, "sort": "new"}
        started = time.monotonic()
        response = request(url, "/api/query", spec, timeout=120)
        durations.append((time.monotonic() - started) * 1000)
        expected_total = (COUNT + 1 if source == "all" else AI_COUNT) - AI_COUNT // 2
        assert response["total"] == expected_total and len(response["items"]) == 60, (spec, response["total"])
    after = api_status(url)
    p95 = sorted(durations)[math.ceil(len(durations) * 0.95) - 1]
    acquisitions = after["query_lock_acquisitions"] - before["query_lock_acquisitions"]
    report("paged_queries", samples=len(durations), p95_ms=p95, max_ms=max(durations),
           query_lock_wait_ms=after["query_lock_wait_ms"] - before["query_lock_wait_ms"],
           query_lock_acquisitions=acquisitions)
    assert acquisitions == len(durations) and p95 < 100, p95


def benchmark(binary, v144_binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-benchmark-") as temp:
        home = Path(temp).resolve()
        old_binary = v144_binary or legacy_build(home)
        roots, plain = make_corpus(home)
        data = home / "state"
        data.mkdir()
        (data / "tiefsee_filter_config.json").write_text(json.dumps({
            "auto_check_update": False, "auto_sync_qce": False, "sim_index": False,
            "auto_watch_images": True, "fast_alpha_only": True,
        }), encoding="utf-8")
        report("corpus", files=COUNT, none=COUNT - AI_COUNT, metadata=AI_COUNT, accounts=len(roots), folders=24)
        with _legacy_v144_backend(old_binary, home, data) as (process, url, _), sample_rss(process, "v144"):
            assert request(url, "/api/scan", {"folder": "全部 QQ 账号", "kind": "qq_all",
                           "roots": list(map(str, roots)), "recursive": True, "dedupe": True,
                           "ai_only": False, "stealth": False})["ok"]
            old_status = _wait_idle(url, timeout=600)
            assert old_status["total"] == COUNT, old_status
        db = data / "tiefsee_filter_cache.sqlite"
        with sqlite3.connect(db) as conn:
            assert conn.execute("SELECT value FROM cache_meta WHERE key='schema_ext_ver'").fetchone() is None
            assert dict(conn.execute("SELECT source, COUNT(*) FROM file GROUP BY source")) == {
                "none": COUNT - AI_COUNT, "novelai": AI_COUNT,
            }
            assert conn.execute("SELECT COUNT(*) FROM dir_snapshot").fetchone()[0] == 24

        with backend(binary, home, data) as (process, url, _), sample_rss(process, "upgrade"):
            upgraded = reconcile(url, "upgrade_reconcile")["reconcile_telemetry"]
            assert upgraded["none_files_opened"] == 0 and upgraded["files_opened"] == AI_COUNT, upgraded
            assert Path(str(db) + ".pre-v2.bak").is_file()
            background(url)
            assert request(url, "/api/shutdown", {}, timeout=120)["ok"]
            assert process.wait(timeout=30) == 0

        with backend(binary, home, data) as (process, url, _), sample_rss(process, "warm"):
            exercise_warm(url, roots, plain)
            assert request(url, "/api/shutdown", {}, timeout=120)["ok"]
            assert process.wait(timeout=30) == 0
        log = data / "运行日志.log"
        errors = [line for line in log.read_text(encoding="utf-8-sig").splitlines() if "[ERROR]" in line]
        report("log", error_lines=len(errors))
        assert not errors, errors


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("backend", type=lambda value: Path(value).resolve(strict=True))
    parser.add_argument("--v144-binary", type=lambda value: Path(value).resolve(strict=True),
                        help="reuse a v1.44 backend built from feat/macos-stabilization-v2")
    args = parser.parse_args()
    benchmark(args.backend, args.v144_binary)
