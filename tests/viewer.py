"""Verify native viewer discovery and launches, inode order, and real FAT fallback."""
from io import BytesIO
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

from PIL import Image

from host import backend, request, wait_for
from images import picture, scan
from library import query
from volumes import volume


def queue(url, **body):
    return request(url, "/api/open_filtered_tiefsee", body)


def _capture_running_viewers():
    try:
        out = subprocess.check_output(
            ["osascript", "-e", 'tell application "System Events" to return {(exists process "Preview"), (exists process "Pixea")}'],
            text=True, timeout=15, stderr=subprocess.DEVNULL,
        ).strip().lower()
        parts = [p.strip() == "true" for p in out.split(",")]
        if len(parts) == 2:
            return parts[0], parts[1]
    except Exception:
        pass
    return True, True


def _close_fixture_windows(was_running, home_tokens, viewer_tokens):
    preview_was_running, pixea_was_running = was_running
    script = '''
on matchesTokens(txt, tokList)
  if txt is "" then return false
  repeat with t in tokList
    if txt contains (t as text) then return true
  end repeat
  return false
end matchesTokens

on dismissSafeDialogButtons(procName)
  set safeLabels to {"忽略更改", "不存储", "好", "确定", "Don't Save", "Discard Changes", "OK", "Close"}
  tell application "System Events"
    if not (exists process procName) then return
    try
      tell process procName
        repeat 6 times
          set dlgs to (windows whose subrole is "AXDialog")
          if (count of dlgs) = 0 then exit repeat
          set clicked to false
          set d to item 1 of dlgs
          repeat with lbl in safeLabels
            try
              click button (lbl as text) of d
              set clicked to true
              exit repeat
            end try
          end repeat
          if not clicked then
            try
              click (first button of d whose subrole is "AXCloseButton")
              set clicked to true
            end try
          end if
          if not clicked then exit repeat
          delay 0.15
        end repeat
      end tell
    end try
  end tell
end dismissSafeDialogButtons

on hasOnlyWelcomeOrNoDocs(appName, tokList)
  tell application "System Events"
    if not (exists process appName) then return true
    try
      tell process appName
        repeat with w in (windows whose subrole is "AXStandardWindow")
          set wn to (name of w as text)
          if wn is not appName then
            set matched to my matchesTokens(wn, tokList)
            if not matched then
              try
                set docAttr to (value of attribute "AXDocument" of w) as text
                if my matchesTokens(docAttr, tokList) then set matched to true
              end try
            end if
            if not matched then return false
          end if
        end repeat
        return true
      end tell
    end try
  end tell
  return false
end hasOnlyWelcomeOrNoDocs

on closeMatchingWindows(appName, wasRunning, tokList)
  tell application "System Events"
    if not (exists process appName) then return
    try
      tell process appName
        set winCount to count of windows
        repeat with idx from winCount to 1 by -1
          set w to window idx
          set matched to false
          try
            if my matchesTokens((name of w as text), tokList) then set matched to true
          end try
          if not matched then
            try
              set docAttr to (value of attribute "AXDocument" of w) as text
              if my matchesTokens(docAttr, tokList) then set matched to true
            end try
          end if
          if matched then
            try
              click (first button of w whose subrole is "AXCloseButton")
            on error
              try
                perform action "AXPress" of (first button of w whose subrole is "AXCloseButton")
              end try
            end try
            delay 0.15
            my dismissSafeDialogButtons(appName)
          end if
        end repeat
      end tell
    end try
  end tell
  if not wasRunning then
    delay 0.25
    my dismissSafeDialogButtons(appName)
    if my hasOnlyWelcomeOrNoDocs(appName, tokList) then
      try
        tell application appName to quit
      end try
      delay 0.4
      if my hasOnlyWelcomeOrNoDocs(appName, tokList) then
        tell application "System Events"
          if exists process appName then
            try
              set procPid to unix id of process appName
              do shell script ("kill -TERM " & procPid)
            end try
          end if
        end tell
      end if
    end if
  end if
end closeMatchingWindows

on run argv
  set previewWas to (item 1 of argv) is "1"
  set pixeaWas to (item 2 of argv) is "1"
  set homeCount to (item 3 of argv) as integer
  set homeTokens to items 4 thru (3 + homeCount) of argv
  set viewerTokens to items (4 + homeCount) thru (count of argv) of argv
  tell application "System Events"
    if exists process "Finder" then
      try
        tell application "Finder"
          set fCount to count of Finder windows
          repeat with idx from fCount to 1 by -1
            set w to Finder window idx
            set matched to false
            try
              if my matchesTokens((name of w as text), homeTokens) then set matched to true
            end try
            if not matched then
              try
                set tPath to POSIX path of (target of w as alias)
                if my matchesTokens(tPath, homeTokens) then set matched to true
              end try
            end if
            if matched then
              try
                close w
              end try
            end if
          end repeat
        end tell
      end try
    end if
  end tell
  my closeMatchingWindows("Preview", previewWas, viewerTokens)
  my closeMatchingWindows("Pixea", pixeaWas, viewerTokens)
end run
'''
    try:
        time.sleep(0.6)
        h_toks = [t for t in home_tokens if t]
        v_toks = [t for t in (h_toks + list(viewer_tokens)) if t]
        args = [
            "osascript", "-e", script, "--",
            "1" if preview_was_running else "0",
            "1" if pixea_was_running else "0",
            str(len(h_toks)),
            *h_toks,
            *v_toks,
        ]
        subprocess.run(args, timeout=25, check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    except Exception:
        pass


def test(binary):
    was_running = _capture_running_viewers()
    with tempfile.TemporaryDirectory(prefix="kokomi-viewer-") as temp:
        home = Path(temp)
        try:
            a = home / "阅览"
            a.mkdir()
            private_root = a / ".tiefsee_filter_view"
            private_root.mkdir()
            existing = private_root / "keep.txt"
            existing.write_text("existing user file fixture")
            image = picture()
            for i, name in enumerate(("中文.png", "choose.png", "last.png")):
                path = a / name
                image.save(path)
                os.utime(path, (1700000100 + i, 1700000100 + i))

            with backend(binary, home, home / "data", env={"KOKOMI_DESKTOP_BACKGROUND": "1"}) as (process, url, data):
                found = request(url, "/api/tiefsee_detect")
                assert found.get("ok"), found
                previews = [Path(x["path"]) for x in found["candidates"] if Path(x["path"]).name == "Preview.app"]
                preview, = previews
                assert not found["current_ok"] and preview.is_dir()
                pixea = next((Path(x["path"]) for x in found["candidates"] if Path(x["path"]).name == "Pixea.app"), None)
                if Path("/Applications/Pixea.app").is_dir():
                    assert pixea is not None, found
                preview_icon = Image.open(BytesIO(request(url, "/api/tiefsee_icon")))
                assert preview_icon.format == "PNG" and preview_icon.size == (64, 64)
                print("PASS Launch Services viewer discovery and fallback 64×64 Preview icon")

                items = scan(url, a)
                item = items["choose.png"]
                single = request(url, "/api/open_tiefsee", {"id": item["id"], "use_tiefsee": True})
                assert single.get("ok") and not single["used_tiefsee"], single
                first = queue(url, sort="old", selected_id=item["id"])
                assert first.get("ok") and first["linked"] == 3 and first["copied"] == 0, first
                assert first["opened_name"] == "choose.png" and first["viewer_app"] == str(preview), first
                first_dir = Path(first["queue_dir"])
                for position, item_name in enumerate(query(url, sort="old"), start=1):
                    source = a / item_name
                    linked = first_dir / f"{position:06d}_{item_name}"
                    assert os.path.samestat(source.stat(), linked.stat()), (source, linked)

                chosen = pixea or preview
                assert request(url, "/api/tiefsee_set", {"path": str(chosen)})["ok"]
                bound = Image.open(BytesIO(request(url, "/api/tiefsee_icon")))
                assert bound.format == "PNG" and bound.size == (64, 64) and bound.convert("RGBA").getbbox()
                single_bound = request(url, "/api/open_tiefsee", {"id": item["id"], "use_tiefsee": True})
                assert single_bound.get("ok") and single_bound["used_tiefsee"], single_bound
                second = queue(url, sort="old", ids=[items["last.png"]["id"], item["id"]], selected_id=item["id"])
                assert second.get("ok") and second["linked"] == 2 and second["viewer_app"] == str(chosen), second
                assert [p.name for p in sorted(Path(second["queue_dir"]).glob("*"))] == ["000001_choose.png", "000002_last.png"]
                wait_for(lambda: not first_dir.exists())
                assert existing.read_text() == "existing user file fixture"
                print(f"PASS Preview and bound {chosen.stem} opens, checked order, matched APFS inodes and old queue removal")

                with volume(home, "MS-DOS FAT32", size="96m") as disk:
                    folder = disk / "fat-fixtures"
                    folder.mkdir()
                    for i in range(301):
                        shutil.copyfile(a / "中文.png", folder / f"entry-{i:03d}.png")
                    (folder / "._entry-000.png").write_bytes(bytes.fromhex("0005160700020000"))
                    scan(url, folder)
                    assert request(url, "/api/query", {})["total"] == 301
                    limited = queue(url, sort="old")
                    assert "300" in limited.get("error", "") and "301" in limited["error"], limited
                    assert not list((folder / ".tiefsee_filter_view").rglob("*.png"))
                    checked = query(url, page_size=1000)["entry-300.png"]
                    fallback = queue(url, ids=[checked["id"]])
                    assert fallback.get("ok") and fallback["linked"] == 0 and fallback["copied"] == 1, fallback
                    copy, = Path(fallback["queue_dir"]).glob("[0-9]*.png")
                    assert not os.path.samestat(copy.stat(), (folder / checked["name"]).stat())
                    assert copy.read_bytes() == (folder / checked["name"]).read_bytes()
                    print("PASS FAT32 hardlink rejection, byte-identical bounded copy and rejected 301-file queue")
                    assert request(url, "/api/shutdown", {})["ok"]
                    assert process.wait(timeout=12) == 0
                    assert not Path(fallback["queue_dir"]).exists()
                    assert not Path(second["queue_dir"]).exists()
                    assert existing.is_file() and len(list(a.glob("*.png"))) == 3
                print("PASS shutdown removes only owned queue files on both volumes")
        finally:
            _close_fixture_windows(
                was_running,
                [str(home), str(home.resolve()), home.name, "fat-fixtures"],
                ["choose.png", "中文.png", "last.png", "000001_", "000002_", "000003_", "entry-300.png", "阅览"],
            )


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
