#!/usr/bin/env python3
"""Syntax-check every inline JavaScript block from the upstream single-page UI."""
from html.parser import HTMLParser
from pathlib import Path
import subprocess
import tempfile


class InlineScripts(HTMLParser):
    def __init__(self):
        super().__init__()
        self.blocks = []
        self.active = False

    def handle_starttag(self, tag, attributes):
        if tag != "script":
            return
        attrs = dict(attributes)
        self.active = "src" not in attrs and attrs.get("type", "") in ("", "module", "text/javascript", "application/javascript")
        if self.active:
            self.blocks.append((".mjs" if attrs.get("type") == "module" else ".js", []))

    def handle_data(self, data):
        if self.active:
            self.blocks[-1][1].append(data)

    def handle_endtag(self, tag):
        if tag == "script":
            self.active = False


root = Path(__file__).resolve().parents[1]
pages = [root / "web/index.html", root / "web/mobile.html"]
total_blocks = 0
with tempfile.TemporaryDirectory(prefix="kokomi-js-") as temp:
    for page in pages:
        parser = InlineScripts()
        parser.feed(page.read_text(encoding="utf-8-sig"))
        if not parser.blocks:
            raise SystemExit(f"No inline JavaScript found in {page.relative_to(root)}")
        for index, (extension, lines) in enumerate(parser.blocks, start=1):
            script = Path(temp, f"{page.stem}_{index}{extension}")
            script.write_text("".join(lines), encoding="utf-8")
            subprocess.run(["node", "--check", str(script)], check=True, timeout=15)
        total_blocks += len(parser.blocks)
print(f"PASS node --check ({total_blocks} inline JavaScript block(s) across {len(pages)} page(s))")
