"""v2.0 T3 (#26) verification suite: expanded AI metadata, SkiaSharp dual pixel contracts,
AVIF/VP8L, Tomato embedded metadata authority, and fd-bound row_rev-CAS MetaRecheck."""
from io import BytesIO
import gzip
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import struct
import subprocess
import sys
import tempfile
import time
from urllib.parse import quote
from urllib.request import Request, urlopen
import zlib

from PIL import Image, ImageDraw
from PIL.PngImagePlugin import PngInfo

from host import backend, record_api_access, request, wait_for


def _wait_idle(url, seconds=15):
    def finished():
        st = request(url, "/api/scan_status")
        assert not st.get("scan_error"), st
        if not st.get("scanning") and not st.get("reconciling"):
            return st
        return None
    return wait_for(finished, seconds=seconds)


def _scan(url, folder, **options):
    assert request(url, "/api/scan", {"folder": str(folder), **options})["ok"]
    _wait_idle(url)
    res = request(url, "/api/query", {"source": "all", "page_size": 200})
    return {it["name"]: it for it in res["items"]}


def _drop(url, path, name=None):
    req = Request(
        url + "/api/inspect_drop?name=" + quote(name or path.name),
        path.read_bytes(),
        {"Origin": url, "Content-Type": "application/octet-stream"},
    )
    with urlopen(req, timeout=10) as res:
        payload = json.load(res)
    assert payload["ok"], payload
    record_api_access("/api/inspect_drop")
    return payload["item"]


def _base_img(w=64, h=64, seed=1):
    im = Image.new("RGB", (w, h), ((seed * 37) % 200 + 30, (seed * 73) % 200 + 30, (seed * 19) % 200 + 30))
    draw = ImageDraw.Draw(im)
    draw.rectangle((4, 4, max(8, w - 5), max(8, h - 5)), outline=(20, 40, 80))
    draw.ellipse((w // 6, h // 6, max(w // 2, w // 6 + 6), max(h // 2, h // 6 + 6)), fill=(220, 90, 50))
    return im


def _save_png(path, chunks, w=64, h=64, seed=1):
    info = PngInfo()
    for k, v in chunks.items():
        if v is None:
            continue
        if any(ord(c) > 127 for c in v):
            info.add_itxt(k, v)
        else:
            info.add_text(k, v)
    _base_img(w, h, seed).save(path, format="PNG", pnginfo=info)


def _embed_stealth(image, params_dict, alpha=True):
    im = image.convert("RGBA" if alpha else "RGB")
    px = im.load()
    payload = gzip.compress(json.dumps(params_dict, ensure_ascii=False).encode("utf-8"), mtime=0)
    header = b"stealth_pngcomp" if alpha else b"stealth_rgbcomp"
    msg = header + struct.pack(">I", 8 * len(payload)) + payload
    channels = (3,) if alpha else (0, 1, 2)
    bit_idx = 0
    for byte in msg:
        for shift in range(7, -1, -1):
            bit = (byte >> shift) & 1
            pixel_idx, ch_idx = divmod(bit_idx, len(channels))
            x, y = divmod(pixel_idx, im.height)
            val = list(px[x, y])
            ch = channels[ch_idx]
            val[ch] = (val[ch] & 0xFE) | bit
            px[x, y] = tuple(val)
            bit_idx += 1
    return im


def _assert_zero_errors(log_path):
    if not log_path.exists():
        return
    txt = log_path.read_text(encoding="utf-8-sig")
    errs = [ln for ln in txt.splitlines() if "[ERROR]" in ln]
    assert not errs, "Unexpected [ERROR] lines in log:\n" + "\n".join(errs[:20])


# ---------------------------------------------------------------------------
# Slice 1: Expanded AI Metadata Parsers, NAI Gen Modes, PhParams.Gen Tri-State,
#          \uXXXX Unescaping, [主提示词] Alignment, and Lifted Stealth Floor
# ---------------------------------------------------------------------------
def test_slice1_expanded_metadata_and_nai_gen(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-meta-s1-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib_s1"
        lib.mkdir()

        # 1) SwarmUI
        _save_png(lib / "swarm.png", {
            "parameters": json.dumps({
                "sui_image_params": {
                    "prompt": "silver hair, moonlit shrine",
                    "negativeprompt": "lowres, blurry",
                    "model": "illustriousXL_v20.safetensors",
                    "steps": 28,
                    "cfgscale": 6.5,
                    "seed": 123456,
                    "sampler": "euler_ancestral",
                    "width": 1024,
                    "height": 1536,
                }
            })
        }, seed=1)

        # 2) Fooocus
        _save_png(lib / "fooocus.png", {
            "parameters": json.dumps({
                "prompt": "cozy library, warm lantern",
                "negative_prompt": "watermark",
                "base_model": "juggernautXL_v8.safetensors",
                "steps": 30,
                "guidance_scale": 7.0,
                "seed": 654321,
                "sampler": "dpmpp_2m_sde_gpu",
                "resolution": "(896, 1152)",
            })
        }, seed=2)

        # 3a) InvokeAI new JSON
        _save_png(lib / "invoke_new.png", {
            "invokeai_metadata": json.dumps({
                "positive_prompt": "cyberpunk rooftop, rain",
                "negative_prompt": "bad hands",
                "model": {"name": "novaAnimeXL_v5"},
                "steps": 25,
                "cfg_scale": 5.5,
                "seed": 998877,
                "scheduler": "euler_a",
                "width": 1024,
                "height": 1024,
            })
        }, seed=3)

        # 3b) InvokeAI 2.x JSON + Dream format
        _save_png(lib / "invoke_dream.png", {
            "Dream": '"starry meadow [ugly, cropped]" -s 24 -W 768 -H 512 -C 7.5 -S 424242 -A k_euler_a'
        }, seed=4)

        # 4) Draw Things (XMP-style / PNG iTXt or UserComment JSON with c/uc)
        _save_png(lib / "drawthings.png", {
            "XML:com.adobe.xmp": (
                '<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">'
                '<rdf:Description xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:exif="http://ns.adobe.com/exif/1.0/">'
                '<dc:description><rdf:Alt><rdf:li xml:lang="x-default">crystal lake, pastel sky\n-oversaturated</rdf:li></rdf:Alt></dc:description>'
                '<exif:UserComment><rdf:Alt><rdf:li xml:lang="x-default">'
                '{"c":"crystal lake, pastel sky","uc":"oversaturated","model":"flux_dev_q8p.ckpt","steps":20,"scale":4.5,"seed":7777,"sampler":"Euler A Trailing","size":"832x1216"}'
                '</rdf:li></rdf:Alt></exif:UserComment>'
                '</rdf:Description></rdf:RDF></x:xmpmeta>'
            )
        }, seed=5)

        # 5) Easy Diffusion (individual PNG chunks)
        _save_png(lib / "easydiff.png", {
            "prompt": "autumn forest path",
            "negative_prompt": "extra fingers",
            "use_stable_diffusion_model": "animagine-xl-3.1.safetensors",
            "num_inference_steps": "26",
            "guidance_scale": "7.5",
            "seed": "334455",
            "sampler_name": "euler_a",
        }, seed=6)

        # 6) Midjourney
        _save_png(lib / "midjourney.png", {
            "Description": "floating citadel above clouds, golden hour --ar 16:9 --v 6.1 --stylize 250 Job ID: 11223344-5566-7788-99aa-bbccddeeff00"
        }, seed=7)

        # 7) NovelAI generation modes + Takoma + [主提示词] alignment + \uXXXX unescaping
        _save_png(lib / "nai_txt2img.png", {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V4.5 C02D4F98",
            "Description": "legacy description essay",
            "Comment": json.dumps({
                "prompt": "legacy description essay",
                "uc": "lowres",
                "steps": 28,
                "scale": 5.0,
                "seed": 11111,
                "v4_prompt": {
                    "caption": {"base_caption": "actual main prompt sakura", "char_captions": []}
                },
                "v4_negative_prompt": {
                    "caption": {"base_caption": "extra limbs", "char_captions": []}
                },
            }),
        }, seed=8)

        _save_png(lib / "nai_i2i_vibe_ref_takoma.png", {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V4.5 C02D4F98",
            "Title": "AI generated image",
            "Description": "\\u9752\\u7a7a, takoma test",
            "Takoma": "1",
            "Comment": json.dumps({
                "request_type": "Img2ImgRequest",
                "prompt": "青空, takoma test",
                "uc": "bad anatomy",
                "steps": 28,
                "scale": 6.0,
                "seed": 22222,
                "strength": 0.65,
                "noise": 0.1,
                "reference_image_multiple": ["dummy_vibe"],
                "director_reference_images": ["dummy_ref"],
            }),
        }, seed=9)

        _save_png(lib / "nai_enhance.png", {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V4.5 C02D4F98",
            "Description": "enhance crystal",
            "Comment": json.dumps({
                "request_type": "NativeImg2ImgRequest",
                "prompt": "enhance crystal",
                "uc": "blurry",
                "steps": 28,
                "scale": 5.0,
                "seed": 33333,
                "strength": 0.4,
                "extra_noise_seed": 44444,
                "upscaled_enhance": True,
            }),
        }, seed=10)

        _save_png(lib / "nai_inpaint.png", {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V4.5 Inpainting C02D4F98",
            "Description": "inpaint ribbon",
            "Comment": json.dumps({
                "request_type": "NativeInfillingRequest",
                "prompt": "inpaint ribbon",
                "uc": "artifact",
                "steps": 28,
                "scale": 5.0,
                "seed": 55555,
                "strength": 0.7,
            }),
        }, seed=11)

        # 8) Lifted Stealth PNG floor: small 200x200 (<512px and <100KB) alpha & RGB stealth PNGs
        small_alpha = _embed_stealth(_base_img(200, 200, seed=12), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "small lifted alpha stealth",
            "Comment": json.dumps({"prompt": "small lifted alpha stealth", "uc": "fog", "seed": 8881}),
        }, alpha=True)
        small_alpha.save(lib / "small_stealth_alpha.png", compress_level=9)
        assert (lib / "small_stealth_alpha.png").stat().st_size < 100 * 1024

        small_rgb = _embed_stealth(_base_img(200, 200, seed=13), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "small lifted rgb stealth",
            "Comment": json.dumps({"prompt": "small lifted rgb stealth", "uc": "haze", "seed": 8882}),
        }, alpha=False)
        small_rgb.save(lib / "small_stealth_rgb.png", compress_level=9)
        assert (lib / "small_stealth_rgb.png").stat().st_size < 100 * 1024

        with backend(binary, home, data, env={"KOKOMI_TEST_PRM_DELAY_MS": "200"}) as (_, url, _):
            items = _scan(url, lib, fast_alpha=False, wait=True)

            # Verify all 6 foreign AI tools recognized as other_ai with proper model/detail
            for fname, expected_pos, expected_neg, expected_model_sub in [
                ("swarm.png", "silver hair", "lowres", "illustriousXL_v20"),
                ("fooocus.png", "cozy library", "watermark", "juggernautXL_v8"),
                ("invoke_new.png", "cyberpunk rooftop", "bad hands", "novaAnimeXL_v5"),
                ("invoke_dream.png", "starry meadow", "ugly, cropped", ""),
                ("drawthings.png", "crystal lake", "oversaturated", "flux_dev_q8p"),
                ("easydiff.png", "autumn forest path", "extra fingers", "animagine-xl-3.1"),
                ("midjourney.png", "floating citadel above clouds", "", "Midjourney"),
            ]:
                assert fname in items, (fname, list(items.keys()))
                it = items[fname]
                assert it["source"] == "other_ai", (fname, it)
                if expected_model_sub:
                    assert expected_model_sub.lower() in (it.get("model") or "").lower(), (fname, it)
                detail = request(url, f"/api/prompt_detail?id={it['id']}")
                assert expected_pos in (detail.get("positive") or ""), (fname, detail)
                if expected_neg:
                    assert expected_neg in (detail.get("negative") or ""), (fname, detail)

            # Verify [主提示词] alignment on nai_txt2img.png
            nai_txt = items["nai_txt2img.png"]
            assert nai_txt["source"] == "novelai", nai_txt
            q_main = request(url, "/api/query", {"source": "novelai", "prompt": "actual main prompt sakura"})
            assert any(x["name"] == "nai_txt2img.png" for x in q_main["items"]), q_main
            det_txt = request(url, f"/api/prompt_detail?id={nai_txt['id']}")
            assert "[主提示词]" in (det_txt.get("raw") or ""), det_txt

            # Verify \uXXXX unescaping on nai_i2i_vibe_ref_takoma.png
            nai_k = items["nai_i2i_vibe_ref_takoma.png"]
            assert nai_k["source"] == "novelai", nai_k
            det_k = request(url, f"/api/prompt_detail?id={nai_k['id']}")
            assert "青空" in (det_k.get("positive") or "") and "\\u9752" not in (det_k.get("raw") or ""), det_k
            assert "k" in (det_k.get("gen") or "") and "i" in (det_k.get("gen") or "") and "v" in (det_k.get("gen") or "") and "r" in (det_k.get("gen") or ""), det_k

            # Verify lifted Stealth PNG floor (<512px and <100KB)
            assert items["small_stealth_alpha.png"]["source"] == "novelai", items["small_stealth_alpha.png"]
            assert items["small_stealth_rgb.png"]["source"] == "novelai", items["small_stealth_rgb.png"]

            # Wait for PrmIndex background indexing to populate prm_gen_ver = 2
            def prm_done():
                q_tak = request(url, "/api/query", {"source": "takoma"})["items"]
                q_enh = request(url, "/api/query", {"source": "nai_e"})["items"]
                q_inp = request(url, "/api/query", {"source": "nai_m"})["items"]
                q_ref = request(url, "/api/query", {"source": "nai_r"})["items"]
                q_vib = request(url, "/api/query", {"source": "nai_v"})["items"]
                q_i2i = request(url, "/api/query", {"source": "nai_i"})["items"]
                if (
                    {x["name"] for x in q_tak} == {"nai_i2i_vibe_ref_takoma.png"}
                    and {x["name"] for x in q_enh} == {"nai_enhance.png"}
                    and {x["name"] for x in q_inp} == {"nai_inpaint.png"}
                    and {x["name"] for x in q_ref} == {"nai_i2i_vibe_ref_takoma.png"}
                    and {x["name"] for x in q_vib} == {"nai_i2i_vibe_ref_takoma.png"}
                    and {x["name"] for x in q_i2i} >= {"nai_i2i_vibe_ref_takoma.png"}
                ):
                    return True
                return None

            wait_for(prm_done, seconds=15)

        # Verify SQLite persistence of CurrentModelVer=6 and PhParams.Gen tri-state (prm_gen_ver = 2)
        db = data / "tiefsee_filter_cache.sqlite"
        with sqlite3.connect(f"file:{db}?mode=ro", uri=True) as conn:
            mvs = dict(conn.execute("SELECT path, model_ver FROM file").fetchall())
            assert mvs[str((lib / "swarm.png").resolve())] == 6, mvs
            gen_rows = {
                Path(p).name: (g, gv)
                for p, g, gv in conn.execute(
                    "SELECT f.path, fa.prm_gen, fa.prm_gen_ver FROM file f JOIN file_analysis fa ON fa.file_id = f.file_id"
                ).fetchall()
            }
            assert gen_rows["nai_txt2img.png"] == ("", 2), gen_rows["nai_txt2img.png"]
            assert gen_rows["nai_i2i_vibe_ref_takoma.png"][1] == 2 and "k" in gen_rows["nai_i2i_vibe_ref_takoma.png"][0], gen_rows["nai_i2i_vibe_ref_takoma.png"]
            assert gen_rows["nai_enhance.png"][1] == 2 and "e" in gen_rows["nai_enhance.png"][0], gen_rows["nai_enhance.png"]
            assert gen_rows["nai_inpaint.png"][1] == 2 and "m" in gen_rows["nai_inpaint.png"][0], gen_rows["nai_inpaint.png"]

        # Verify legacy prm_gen_ver = 1 row is usable immediately AND backfills to prm_gen_ver = 2 (picking up Takoma 'k')
        with sqlite3.connect(str(db)) as conn:
            conn.execute(
                "UPDATE file_analysis SET prm_gen = 'irv', prm_gen_ver = 1 WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                (str((lib / "nai_i2i_vibe_ref_takoma.png").resolve()),),
            )
            conn.execute(
                "UPDATE library_image SET prm_gen = 'irv', prm_gen_ver = 1 WHERE rep_path = ?;",
                (str((lib / "nai_i2i_vibe_ref_takoma.png").resolve()),),
            )
            conn.commit()

        with backend(binary, home, data, env={"KOKOMI_TEST_PRM_DELAY_MS": "200"}) as (_, url, _):
            _wait_idle(url)
            wait_for(lambda: {x["name"] for x in request(url, "/api/query", {"source": "takoma"})["items"]} == {"nai_i2i_vibe_ref_takoma.png"}, seconds=15)

        with sqlite3.connect(f"file:{db}?mode=ro", uri=True) as conn:
            row = conn.execute(
                "SELECT fa.prm_gen, fa.prm_gen_ver, li.prm_gen, li.prm_gen_ver "
                "FROM file f JOIN file_analysis fa ON fa.file_id = f.file_id "
                "JOIN library_image li ON li.rep_file_id = f.file_id "
                "WHERE f.path = ?;",
                (str((lib / "nai_i2i_vibe_ref_takoma.png").resolve()),),
            ).fetchone()
            assert row is not None and row[1] == 2 and row[3] == 2 and "k" in (row[0] or "") and "k" in (row[2] or ""), row

        _assert_zero_errors(data / "运行日志.log")
    print("PASS Slice 1: expanded AI metadata parsers, NAI gen modes, PhParams.Gen tri-state, \\uXXXX, [主提示词], lifted Stealth floor")


def _make_avif_from_png(src_png_path, out_avif_path, exif_user_comment=None):
    script = r'''
import Foundation
import ImageIO
import CoreGraphics

let args = CommandLine.arguments
let srcUrl = URL(fileURLWithPath: args[1])
let dstUrl = URL(fileURLWithPath: args[2])
let comment = args.count > 3 ? args[3] : ""

guard let src = CGImageSourceCreateWithURL(srcUrl as CFURL, nil),
      let img = CGImageSourceCreateImageAtIndex(src, 0, nil) else {
    fputs("Failed to read source PNG\n", stderr)
    exit(2)
}
let out = NSMutableData()
guard let dest = CGImageDestinationCreateWithData(out, "public.avif" as CFString, 1, nil) else {
    fputs("Failed to create AVIF destination\n", stderr)
    exit(3)
}
var props: [CFString: Any] = [:]
if !comment.isEmpty {
    props[kCGImagePropertyExifDictionary] = [kCGImagePropertyExifUserComment: comment]
}
CGImageDestinationAddImage(dest, img, props as CFDictionary)
guard CGImageDestinationFinalize(dest) else {
    fputs("Failed to finalize AVIF\n", stderr)
    exit(4)
}
try out.write(to: dstUrl)
'''
    cmd = ["swift", "-e", script, str(src_png_path), str(out_avif_path)]
    if exif_user_comment:
        cmd.append(exif_user_comment)
    subprocess.run(cmd, check=True)


def _make_png_chunk(ctype: bytes, data: bytes) -> bytes:
    crc = zlib.crc32(ctype + data) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + ctype + data + struct.pack(">I", crc)


def _make_interlaced_giant_png_header(w: int, h: int) -> bytes:
    # Interlace=1 forces ReadStealthDirect to return false and fall back to LoadStealthBgra.
    # Tiny minimal IDAT so file is < 100 bytes while IHDR claims w x h!
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 1)
    idat = zlib.compress(b"\x00" * 16)
    return b"\x89PNG\r\n\x1a\n" + _make_png_chunk(b"IHDR", ihdr) + _make_png_chunk(b"IDAT", idat) + _make_png_chunk(b"IEND", b"")


def _make_giant_vp8l_header(w: int, h: int) -> bytes:
    # Valid RIFF WEBP VP8L header declaring w x h (14-bit width-1, 14-bit height-1, alpha=1, version=0)
    bits = ((w - 1) & 0x3FFF) | (((h - 1) & 0x3FFF) << 14) | (1 << 28)
    vp8l = b"\x2f" + struct.pack("<I", bits) + b"\x00" * 16
    chunk = b"VP8L" + struct.pack("<I", len(vp8l)) + vp8l
    return b"RIFF" + struct.pack("<I", 4 + len(chunk)) + b"WEBP" + chunk


# ---------------------------------------------------------------------------
# Slice 2: SkiaSharp Dual Pixel Contracts, Pre-Allocation Caps, AVIF ImageIO
#          Fallback, Lossless WebP (VP8L) Stealth, and Slow-Write/Corrupt Safety
# ---------------------------------------------------------------------------
def test_slice2_avif_vp8l_caps_and_corrupt(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-meta-s2-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib_s2"
        lib.mkdir()

        # 1) Genuine AVIF with EXIF metadata + PNG twin for similarity hash parity
        twin_im = _base_img(256, 192, seed=21)
        twin_png = lib / "avif_twin.png"
        twin_im.save(twin_png, format="PNG")
        avif_path = lib / "scene.avif"
        _make_avif_from_png(
            twin_png,
            avif_path,
            "avif emerald shrine\nNegative prompt: oversaturated\nSteps: 24, Sampler: Euler a, CFG scale: 6.5, Seed: 9090, Size: 256x192, Model: avifModelV1",
        )

        # 2) Lossless WebP (VP8L) with Alpha Stealth & RGB Stealth
        vp8l_alpha = _embed_stealth(_base_img(256, 256, seed=22), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "vp8l alpha moonlight",
            "Comment": json.dumps({"prompt": "vp8l alpha moonlight", "uc": "fog", "seed": 4101}),
        }, alpha=True)
        vp8l_alpha.save(lib / "stealth_alpha.webp", format="WEBP", lossless=True)

        vp8l_rgb = _embed_stealth(_base_img(256, 256, seed=23), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "vp8l rgb starlight",
            "Comment": json.dumps({"prompt": "vp8l rgb starlight", "uc": "grain", "seed": 4102}),
        }, alpha=False)
        vp8l_rgb.save(lib / "stealth_rgb.webp", format="WEBP", lossless=True)

        # 3) Truncated / slow-write files (must NOT crash, zero [ERROR], NOT cached as verified none!)
        full_png_bytes = BytesIO()
        pinfo = PngInfo()
        pinfo.add_text("Software", "NovelAI")
        pinfo.add_text("Source", "NovelAI Diffusion V5")
        pinfo.add_text("Description", "completed after slow write")
        pinfo.add_text("Comment", json.dumps({"prompt": "completed after slow write", "uc": "lowres", "seed": 5500}))
        _base_img(128, 128, seed=24).save(full_png_bytes, format="PNG", pnginfo=pinfo)
        full_png_raw = full_png_bytes.getvalue()
        # Truncate right after IHDR + partial IDAT (before tEXt/IEND — simulates slow writer!)
        ihdr_end = full_png_raw.find(b"IHDR") + 4 + 13 + 4
        slow_png = lib / "slow_writing.png"
        slow_png.write_bytes(full_png_raw[:ihdr_end] + struct.pack(">I", 65536) + b"IDAT\x78\x9c")

        # Truncated AVIF & truncated WebP
        (lib / "corrupt_trunc.avif").write_bytes(avif_path.read_bytes()[:28])
        (lib / "corrupt_trunc.webp").write_bytes((lib / "stealth_alpha.webp").read_bytes()[:20])

        # 4) Wide >4096px streaming PNG Stealth (height=180 < 512, width=4200 > 4096)
        wide_stealth = _embed_stealth(_base_img(4200, 180, seed=25), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "wide streaming stealth 4200px",
            "Comment": json.dumps({"prompt": "wide streaming stealth 4200px", "uc": "blur", "seed": 6601}),
        }, alpha=True)
        wide_stealth.save(lib / "wide_streaming_stealth.png", format="PNG", compress_level=1)

        with backend(binary, home, data) as (_, url, _):
            # First scan with fast_alpha=True: AVIF, VP8L alpha, wide streaming PNG recognized; VP8L RGB not yet
            items1 = _scan(url, lib, fast_alpha=True, wait=True)
            assert "scene.avif" in items1 and items1["scene.avif"]["source"] == "other_ai", items1.get("scene.avif")
            assert "avifmodelv1" in items1["scene.avif"]["model"].lower(), items1["scene.avif"]
            assert items1["stealth_alpha.webp"]["source"] == "novelai", items1.get("stealth_alpha.webp")
            assert items1["stealth_rgb.webp"]["source"] == "none", items1.get("stealth_rgb.webp")
            assert items1["wide_streaming_stealth.png"]["source"] == "novelai", items1.get("wide_streaming_stealth.png")

            # AVIF dims, thumb, prompt_detail, export_meta_png, inspect_drop
            avif_id = items1["scene.avif"]["id"]
            assert request(url, f"/api/img_dims?id={avif_id}") == {"w": 256, "h": 192}
            avif_thumb = Image.open(BytesIO(request(url, f"/api/thumb?id={avif_id}")))
            assert avif_thumb.size[0] > 0 and avif_thumb.size[1] > 0
            avif_det = request(url, f"/api/prompt_detail?id={avif_id}")
            assert "avif emerald shrine" in avif_det["positive"] and "oversaturated" in avif_det["negative"], avif_det
            exported_avif = request(url, f"/api/export_meta_png?id={avif_id}")
            assert exported_avif[:4] == b"\x89PNG"
            exp_path = home / "exported_from_avif.png"
            exp_path.write_bytes(exported_avif)
            drop_avif = _drop(url, avif_path)
            assert drop_avif["source"] == "other_ai", drop_avif

            # AVIF similarity hash matches PNG twin!
            twin_id = items1["avif_twin.png"]["id"]
            sim_res = wait_for(
                lambda: (r := request(url, "/api/query", {"similar_to": twin_id, "similar_threshold": 85}))
                and (r if "scene.avif" in {x["name"] for x in r["items"]} else None),
                seconds=20,
            )
            assert "scene.avif" in {x["name"] for x in sim_res["items"]}, sim_res

            # VP8L dims, thumb, prompt_detail
            vp8l_id = items1["stealth_alpha.webp"]["id"]
            assert request(url, f"/api/img_dims?id={vp8l_id}") == {"w": 256, "h": 256}
            vp8l_det = request(url, f"/api/prompt_detail?id={vp8l_id}")
            assert "vp8l alpha moonlight" in vp8l_det["positive"], vp8l_det

            # Verify slow_writing.png, corrupt_trunc.avif, corrupt_trunc.webp were NOT cached as verified none in SQLite!
            db = data / "tiefsee_filter_cache.sqlite"
            with sqlite3.connect(f"file:{db}?mode=ro", uri=True) as conn:
                cached_paths = {r[0] for r in conn.execute("SELECT path FROM file").fetchall()}
            assert str(slow_png.resolve()) not in cached_paths, "Truncated slow-write PNG must NOT be cached as verified none!"
            assert str((lib / "corrupt_trunc.webp").resolve()) not in cached_paths, "Truncated WebP must NOT be cached as verified none!"
            assert str((lib / "corrupt_trunc.avif").resolve()) not in cached_paths, "Truncated AVIF must NOT be cached as verified none!"

            # Complete slow_writing.png write and re-scan with fast_alpha=False: recovers BOTH slow_writing.png AND stealth_rgb.webp!
            slow_png.write_bytes(full_png_raw)
            items2 = _scan(url, lib, fast_alpha=False, wait=True)
            assert items2["slow_writing.png"]["source"] == "novelai", items2.get("slow_writing.png")
            assert items2["stealth_rgb.webp"]["source"] == "novelai", items2.get("stealth_rgb.webp")
            det_rgb = request(url, f"/api/prompt_detail?id={items2['stealth_rgb.webp']['id']}")
            assert "vp8l rgb starlight" in det_rgb["positive"], det_rgb

        _assert_zero_errors(data / "运行日志.log")

        # 5) Direct SkiaSharp Dual Pixel Contract & Pre-Allocation Cap verification (--selftest-imaging)
        cap_dir = home / "caps"
        cap_dir.mkdir()
        giant_png = cap_dir / "giant_5000_interlaced.png"
        giant_png.write_bytes(_make_interlaced_giant_png_header(5000, 5000))
        giant_vp8l = cap_dir / "giant_5000.webp"
        giant_vp8l.write_bytes(_make_giant_vp8l_header(5000, 5000))
        giant_same = cap_dir / "giant_8000_same.png"
        giant_same.write_bytes(_make_interlaced_giant_png_header(8000, 8000))
        tiny_png = cap_dir / "tiny_6x6.png"
        _base_img(6, 6, seed=30).save(tiny_png, format="PNG")

        # Large JPEG for 1/8 subsampling parity vs small PNG twin
        big_src = _base_img(2800, 2800, seed=31)
        big_jpg = cap_dir / "big_2800.jpg"
        big_src.save(big_jpg, format="JPEG", quality=88)
        small_twin = cap_dir / "small_400.png"
        big_src.resize((400, 400), Image.Resampling.LANCZOS).save(small_twin, format="PNG")

        # Transparent PNG with alpha=0 pixels carrying RGB!=0 to verify:
        # (a) LoadStealthBgra uses UNPREMUL (preserving exact LSBs even at alpha=0/1!)
        # (b) DecodeSameThumb uses PREMUL (alpha=0 pixels premultiplied to 0 + Al != null)
        alpha_im = Image.new("RGBA", (64, 64), (255, 255, 255, 0))
        alpha_draw = ImageDraw.Draw(alpha_im)
        alpha_draw.rectangle((16, 16, 48, 48), fill=(120, 200, 80, 255))
        alpha_png = cap_dir / "alpha_contract.png"
        alpha_im.save(alpha_png, format="PNG")

        # EXIF orientation=6 (700x500 raw -> displayed 500x700): DecodeSameThumb MUST keep raw 700x500!
        ori_im = _base_img(700, 500, seed=32)
        exif_obj = ori_im.getexif()
        exif_obj[274] = 6
        ori_jpg = cap_dir / "oriented_700x500.jpg"
        ori_im.save(ori_jpg, format="JPEG", exif=exif_obj)

        # Multi-frame animated GIF (2 frames)
        anim_gif = cap_dir / "two_frames.gif"
        f1 = Image.new("RGB", (64, 64), (220, 40, 60))
        f2 = Image.new("RGB", (64, 64), (40, 180, 220))
        f1.save(anim_gif, format="GIF", save_all=True, append_images=[f2], duration=100, loop=0)

        spec_path = cap_dir / "spec.json"
        spec_path.write_text(json.dumps({
            "giant_png": str(giant_png),
            "giant_vp8l": str(giant_vp8l),
            "giant_same": str(giant_same),
            "tiny_png": str(tiny_png),
            "big_jpg": str(big_jpg),
            "small_twin": str(small_twin),
            "alpha_png": str(alpha_png),
            "ori_jpg": str(ori_jpg),
            "anim_gif": str(anim_gif),
            "avif": str(avif_path),
            "avif_twin": str(twin_png),
            "wide_stealth": str(lib / "wide_streaming_stealth.png"),
        }), encoding="utf-8")

        out = subprocess.check_output([str(binary), f"--selftest-imaging={spec_path}"], text=True, timeout=15)
        rep = json.loads(out)
        assert rep["giant_png_stealth_ok"] is False, rep
        assert rep["giant_vp8l_stealth_ok"] is False, rep
        assert rep["giant_same_is_null"] is True, rep
        assert rep["tiny_same_w"] == 6 and rep["tiny_same_h"] == 6 and rep["tiny_same_px_null"] is True, rep
        assert rep["big_jpg_subsampled_same"] is True, rep
        assert rep["alpha_unpremul_preserved_rgb"] is True, rep
        assert rep["alpha_same_premul_zero"] is True and rep["alpha_same_has_al"] is True, rep
        assert rep["ori_same_w"] == 700 and rep["ori_same_h"] == 500, rep
        assert rep["anim_same_frames"] == 2 and rep["static_same_frames"] == 1, rep
        assert rep["avif_same_matches_twin"] is True, rep
        assert rep["wide_streaming_direct_ok"] is True and "wide streaming stealth 4200px" in rep["wide_streaming_payload"], rep

    print("PASS Slice 2: AVIF ImageIO fallback, VP8L stealth, pre-allocation caps, Dual Pixel Contracts (Unpremul vs Premul), and slow-write safety")


def _hilbert_xy(n, order):
    x = y = 0
    size = 1
    while size < n:
        rx = (order // 2) & 1
        ry = (order ^ (order // 2)) & 1
        if ry == 0:
            if rx == 1:
                x, y = size - 1 - x, size - 1 - y
            x, y = y, x
        x += size * rx
        y += size * ry
        order //= 4
        size *= 2
    return x, y


def _scramble_square(im):
    n = im.width
    assert im.width == im.height and (n & (n - 1)) == 0
    curve = [_hilbert_xy(n, i) for i in range(n * n)]
    offset = round(len(curve) * (5 ** 0.5 - 1) / 2)
    out = Image.new(im.mode, im.size)
    src, dst = im.load(), out.load()
    for i, pt in enumerate(curve):
        dst[curve[(i + offset) % len(curve)]] = src[pt]
    return out


def _rich_square(size=512, seed=40):
    im = Image.new("RGB", (size, size), (200 + (seed % 30), 210, 195))
    draw = ImageDraw.Draw(im)
    for i in range(28):
        x = (i * 97 + seed * 13) % (size - 80)
        y = (i * 173 + seed * 7) % (size - 90)
        color = ((i * 47 + 30 + seed) % 256, (i * 91 + 55) % 256, (i * 21 + 117) % 256)
        draw.ellipse((x, y, x + 53 + i % 33, y + 73), fill=color)
    draw.polygon([(5, 4), (90, 200), (230, 40)], fill=(31, 39, 81))
    draw.rectangle((198, 369, 423, 480), fill=(110, 22, 56))
    return im


# ---------------------------------------------------------------------------
# Slice 3: Tomato Embedded Metadata Authority, Metadata-Only Backfill,
#          Layer 2 Overlay, Source Invalidation, Unmarking & Restored PNG Meta
# ---------------------------------------------------------------------------
def test_slice3_tomato_embedded_metadata_authority(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-meta-s3-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        lib = home / "lib_s3"
        lib.mkdir()

        # 1) Scrambled NAI Alpha-Stealth PNG (512x512, >30KB)
        nai_plain = _embed_stealth(_rich_square(512, seed=41), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "tomato moonlit blossoms",
            "Comment": json.dumps({"prompt": "tomato moonlit blossoms", "uc": "fog", "steps": 28, "scale": 5.5, "seed": 7101}),
        }, alpha=True)
        scrambled_nai = lib / "scrambled_nai.png"
        _scramble_square(nai_plain).save(scrambled_nai, format="PNG", compress_level=0)
        assert scrambled_nai.stat().st_size >= 30 * 1024

        # 2) Scrambled PNG carrying PNG tEXt chunk (A1111 parameters)
        text_info = PngInfo()
        text_info.add_text(
            "parameters",
            "scrambled text chunk garden\nNegative prompt: blurry\nSteps: 20, Sampler: Euler a, CFG scale: 7, Seed: 123, Size: 512x512, Model: chunkKeepV1",
        )
        scrambled_text = lib / "scrambled_text_chunk.png"
        _scramble_square(_rich_square(512, seed=42)).save(scrambled_text, format="PNG", compress_level=0, pnginfo=text_info)

        # 3) Plain unscrambled PNG with A1111 text chunk for /api/copy_tomato preservation test
        plain_text = lib / "plain_with_text.png"
        _rich_square(512, seed=43).save(plain_text, format="PNG", compress_level=0, pnginfo=text_info)

        with backend(binary, home, data) as (_, url, _):
            _scan(url, lib, fast_alpha=True, wait=True)

            # Wait for Tomato detection + Layer 2 metadata extraction on BOTH scrambled_nai & scrambled_text_chunk
            def tomato_ready():
                q_all = {it["name"]: it for it in request(url, "/api/query", {"source": "all", "page_size": 50})["items"]}
                sn = q_all.get("scrambled_nai.png")
                st = q_all.get("scrambled_text_chunk.png")
                if sn and sn.get("tomato") and sn.get("source") == "novelai" and st and st.get("tomato") and st.get("source") == "other_ai":
                    return q_all
                return None

            q_all = wait_for(tomato_ready, seconds=25)
            sn = q_all["scrambled_nai.png"]
            st = q_all["scrambled_text_chunk.png"]

            # Layer 2 source truth table: scrambled_nai appears under novelai, meta, tomato, NOT none!
            for src_code, want in [("novelai", True), ("meta", True), ("tomato", True), ("none", False)]:
                names = {it["name"] for it in request(url, "/api/query", {"source": src_code, "page_size": 50})["items"]}
                assert ("scrambled_nai.png" in names) is want, (src_code, names)

            # Search finds Layer 2 Tomato prompt!
            q_search = {it["name"] for it in request(url, "/api/query", {"source": "meta", "prompt": "tomato moonlit blossoms"})["items"]}
            assert "scrambled_nai.png" in q_search, q_search

            # /api/prompt_detail returns restored Stealth metadata!
            det_sn = request(url, f"/api/prompt_detail?id={sn['id']}")
            assert "tomato moonlit blossoms" in det_sn["positive"] and "fog" in det_sn["negative"], det_sn

            # /api/tomato_flags returns ids + updated items
            flags = request(url, "/api/tomato_flags", {"ids": [sn["id"], st["id"]]})
            assert sn["id"] in flags["ids"] and st["id"] in flags["ids"], flags
            assert any(it["id"] == sn["id"] and it["source"] == "novelai" for it in flags.get("items", [])), flags

            # Restored PNG download (/api/img) preserves text chunks on scrambled_text_chunk AND stealth on scrambled_nai!
            restored_text_bytes = request(url, f"/api/img?id={st['id']}")
            rt_path = home / "restored_text.png"
            rt_path.write_bytes(restored_text_bytes)
            rt_drop = _drop(url, rt_path)
            assert rt_drop["source"] == "other_ai" and not rt_drop.get("untomato"), rt_drop
            rt_det = request(url, f"/api/prompt_detail?id={rt_drop['id']}")
            assert "scrambled text chunk garden" in rt_det["positive"] and "blurry" in rt_det["negative"], rt_det

            restored_nai_bytes = request(url, f"/api/img?id={sn['id']}")
            rn_path = home / "restored_nai.png"
            rn_path.write_bytes(restored_nai_bytes)
            rn_drop = _drop(url, rn_path)
            assert rn_drop["source"] == "novelai" and not rn_drop.get("untomato"), rn_drop

            # /api/export_meta_png on Tomato record exports RESTORED unscrambled image + metadata
            exp_sn = request(url, f"/api/export_meta_png?id={sn['id']}")
            assert Image.open(BytesIO(exp_sn)).convert("RGBA").tobytes() == nai_plain.convert("RGBA").tobytes()

            # /api/copy_tomato preserves embedded PNG text chunks on scrambled copy (only call when DesktopBridge is present to keep 0 [ERROR] logs)
            if (binary.parent / "Kokomi.DesktopBridge").exists():
                plain_id = q_all["plain_with_text.png"]["id"]
                ct_res = request(url, "/api/copy_tomato", {"id": plain_id})
                assert ct_res.get("ok"), ct_res
                copied_files = list((data / "drop_cache/scrambled").rglob("*_混淆.png"))
                assert copied_files, "Expected generated scrambled PNG in drop_cache/scrambled"
                copied_drop = _drop(url, copied_files[0])
                assert copied_drop["source"] == "other_ai" and copied_drop.get("untomato"), copied_drop

            # Dropping scrambled_text_chunk.png directly also unscrambles AND preserves text chunks!
            direct_drop = _drop(url, scrambled_text)
            assert direct_drop["source"] == "other_ai" and direct_drop.get("untomato"), direct_drop

        # Verify SQLite authority: Layer 1 file.source == 'none' untouched, file_analysis.tomato_meta_* populated, library_image.has_tomato_meta == 1
        db = data / "tiefsee_filter_cache.sqlite"
        with sqlite3.connect(f"file:{db}?mode=ro", uri=True) as conn:
            row = conn.execute(
                "SELECT f.source, fa.tomato_state, fa.tomato_meta_state, fa.tomato_meta_src, fa.tomato_meta_model_ver, "
                "li.source, li.has_tomato_meta "
                "FROM file f JOIN file_analysis fa ON fa.file_id = f.file_id "
                "JOIN library_image li ON li.rep_file_id = f.file_id "
                "WHERE f.path = ?;",
                (str(scrambled_nai.resolve()),),
            ).fetchone()
            assert row is not None and row[0] == "none" and row[1] == 1 and row[2] == 1 and row[3] == "novelai" and row[4] == 6 and row[5] == "novelai" and row[6] == 1, row

        # 4) Existing tomato_state = 1 with tomato_meta_state = -1 MUST backfill automatically!
        with sqlite3.connect(str(db)) as conn:
            conn.execute(
                "UPDATE file_analysis SET tomato_meta_state = -1, tomato_meta_src = '', tomato_meta_model = '', "
                "tomato_meta_family = '', tomato_meta_prompt = '', tomato_meta_model_ver = 0 "
                "WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                (str(scrambled_nai.resolve()),),
            )
            conn.execute(
                "UPDATE library_image SET source = 'none', model = '', family = '', has_tomato_meta = 0 "
                "WHERE rep_path = ?;",
                (str(scrambled_nai.resolve()),),
            )
            conn.commit()

        with backend(binary, home, data) as (_, url, _):
            _wait_idle(url)
            backfilled = wait_for(
                lambda: next(
                    (it for it in request(url, "/api/query", {"source": "novelai", "page_size": 50})["items"]
                     if it["name"] == "scrambled_nai.png" and it.get("tomato")),
                    None,
                ),
                seconds=20,
            )
            assert backfilled["source"] == "novelai" and backfilled.get("tomato") is True, backfilled

            # 5) Manual unmark (MarkTomato false) clears Layer 2 overlay immediately!
            unmark = request(url, "/api/tomato_mark", {"id": backfilled["id"], "tomato": False})
            assert unmark.get("ok") and unmark.get("item", {}).get("source") == "none" and not unmark.get("item", {}).get("tomato"), unmark
            none_names = {it["name"] for it in request(url, "/api/query", {"source": "none", "page_size": 50})["items"]}
            nov_names = {it["name"] for it in request(url, "/api/query", {"source": "novelai", "page_size": 50})["items"]}
            tom_names = {it["name"] for it in request(url, "/api/query", {"source": "tomato", "page_size": 50})["items"]}
            assert "scrambled_nai.png" in none_names and "scrambled_nai.png" not in nov_names and "scrambled_nai.png" not in tom_names

        # 6) External restoration source replacement invalidates cached Tomato metadata immediately!
        qq_lib = home / "qq_tomato_src_replace"
        md5_q = hashlib.md5(b"tomato-src-replace-fixture").hexdigest()
        (qq_lib / "2026-11" / "Ori").mkdir(parents=True)
        (qq_lib / "2026-11" / "Thumb").mkdir(parents=True)
        src1_img = _embed_stealth(_rich_square(512, seed=45), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "first source prompt alpha",
            "Comment": json.dumps({"prompt": "first source prompt alpha", "uc": "fog", "seed": 9101}),
        }, alpha=True)
        thumb_src = qq_lib / "2026-11" / "Thumb" / f"{md5_q}_720.png"
        _scramble_square(src1_img).save(thumb_src, format="PNG", compress_level=0)
        ori_shrunk = qq_lib / "2026-11" / "Ori" / f"{md5_q}.png"
        Image.open(thumb_src).resize((256, 256), Image.Resampling.BILINEAR).save(ori_shrunk, format="PNG", compress_level=0)

        with backend(binary, home, data) as (_, url, _):
            _scan(url, qq_lib, fast_alpha=True, wait=True)
            first_hit = wait_for(
                lambda: next(
                    (it for it in request(url, "/api/query", {"source": "novelai", "page_size": 50})["items"]
                     if it["name"] == f"{md5_q}.png" and it.get("tomato")),
                    None,
                ),
                seconds=25,
            )
            det1 = request(url, f"/api/prompt_detail?id={first_hit['id']}")
            assert "first source prompt alpha" in det1["positive"], det1

            # Replace the external Thumb restoration source file (new content, new size & mtime)!
            src2_img = _embed_stealth(_rich_square(512, seed=46), {
                "Software": "NovelAI",
                "Source": "NovelAI Diffusion V5",
                "Description": "replaced source prompt beta unique_token_999",
                "Comment": json.dumps({"prompt": "replaced source prompt beta unique_token_999", "uc": "haze", "seed": 9102}),
            }, alpha=True)
            _scramble_square(src2_img).save(thumb_src, format="PNG", compress_level=0)
            os.utime(thumb_src, (time.time() + 5, time.time() + 5))

            _scan(url, qq_lib, fast_alpha=True, wait=True)
            replaced_hit = wait_for(
                lambda: next(
                    (it for it in request(url, "/api/query", {"source": "novelai", "prompt": "unique_token_999", "page_size": 50})["items"]
                     if it["name"] == f"{md5_q}.png" and it.get("tomato")),
                    None,
                ),
                seconds=25,
            )
            det2 = request(url, f"/api/prompt_detail?id={replaced_hit['id']}")
            assert "replaced source prompt beta unique_token_999" in det2["positive"], det2

        _assert_zero_errors(data / "运行日志.log")
    print("PASS Slice 3: Tomato embedded metadata authority, backfill, Layer 2 overlay, source invalidation, unmarking & restored PNG preservation")


# ---------------------------------------------------------------------------
# Slice 4: Fd-Bound, row_rev-CAS Background MetaRecheck
# ---------------------------------------------------------------------------
def _make_same_size_png(path, target_size, chunks=None, seed=1):
    """Create a valid PNG padded via a benign tEXt filler chunk to exact target_size bytes."""
    info = PngInfo()
    for k, v in (chunks or {}).items():
        info.add_text(k, v)
    buf = BytesIO()
    _base_img(64, 64, seed).save(buf, format="PNG", pnginfo=info)
    raw = buf.getvalue()
    if len(raw) == target_size:
        path.write_bytes(raw)
        return
    # Add a padding tEXt chunk ("Pad\0" + 'x'*n) before IEND (last 12 bytes)
    overhead = 12 + len(b"Pad\x00")
    assert len(raw) + overhead <= target_size, (len(raw), target_size)
    pad_len = target_size - len(raw) - overhead
    pad_chunk = _make_png_chunk(b"tEXt", b"Pad\x00" + b"x" * pad_len)
    out = raw[:-12] + pad_chunk + raw[-12:]
    assert len(out) == target_size, (len(out), target_size)
    path.write_bytes(out)


def test_slice4_meta_recheck_fd_cas_and_modes(binary):
    with tempfile.TemporaryDirectory(prefix="kokomi-v2-meta-s4-") as tmp:
        home = Path(tmp).resolve()
        data = home / "state"
        qq_lib = home / "nt_qq" / "nt_data"
        # Use historical NTQQ Pic month directory (nt_qq/nt_data/Pic/2025-01/{Ori,Thumb}) with >24h mtime so dir_snapshot skips unchanged dirs!
        ori_dir = qq_lib / "Pic" / "2025-01" / "Ori"
        thumb_dir = qq_lib / "Pic" / "2025-01" / "Thumb"
        ori_dir.mkdir(parents=True)
        thumb_dir.mkdir(parents=True)

        # 1) Create fixture files
        swarm_old = ori_dir / "swarm_old_none.png"
        _save_png(swarm_old, {
            "parameters": json.dumps({
                "sui_image_params": {
                    "prompt": "recheck swarm dragon castle",
                    "negativeprompt": "blurry",
                    "model": "swarmRecheckXL.safetensors",
                    "steps": 24,
                }
            })
        }, seed=11)

        avif_src = home / "avif_rc_src.png"
        _base_img(96, 96, seed=12).save(avif_src, format="PNG")
        avif_old = ori_dir / "avif_old_none.avif"
        _make_avif_from_png(avif_src, avif_old, "recheck avif aurora\nNegative prompt: fog\nSteps: 20, Sampler: Euler a, Model: avifRecheck")

        vp8l_old = ori_dir / "vp8l_old_none.webp"
        _embed_stealth(_base_img(128, 128, seed=13), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "recheck vp8l alpha stealth",
            "Comment": json.dumps({"prompt": "recheck vp8l alpha stealth", "uc": "lowres"}),
        }, alpha=True).save(vp8l_old, format="WEBP", lossless=True)

        small_stealth_old = ori_dir / "small_stealth_old_none.png"
        _embed_stealth(_base_img(256, 256, seed=14), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "recheck small stealth floor",
            "Comment": json.dumps({"prompt": "recheck small stealth floor", "uc": "bad"}),
        }, alpha=True).save(small_stealth_old, format="PNG", compress_level=9)

        plain_none = ori_dir / "plain_none.png"
        _base_img(64, 64, seed=15).save(plain_none, format="PNG")

        rgb_stealth = ori_dir / "rgb_stealth.png"
        _embed_stealth(_base_img(256, 256, seed=16), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "recheck rgb full stealth upgrade",
            "Comment": json.dumps({"prompt": "recheck rgb full stealth upgrade", "uc": "noise"}),
        }, alpha=False).save(rgb_stealth, format="PNG", compress_level=0)

        vp8l_rgb_stealth = ori_dir / "vp8l_rgb_stealth.webp"
        _embed_stealth(_base_img(128, 128, seed=17), {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": "recheck vp8l rgb full stealth upgrade",
            "Comment": json.dumps({"prompt": "recheck vp8l rgb full stealth upgrade", "uc": "noise"}),
        }, alpha=False).save(vp8l_rgb_stealth, format="WEBP", lossless=True)

        unicode_esc = ori_dir / "unicode_escaped.png"
        _save_png(unicode_esc, {
            "Software": "NovelAI",
            "Source": "NovelAI Diffusion V5",
            "Description": r"night sky, \u6708\u4eae",
            "Comment": r'{"prompt": "night sky, \u6708\u4eae", "uc": "fog", "seed": 42}',
        }, seed=18)

        # Deduped QQ pair: Ori plain JPEG (wins when both are 'none') vs Thumb SwarmUI PNG (wins once rechecked to AI!)
        md5_rep = hashlib.md5(b"recheck-rep-upgrade-pair").hexdigest()
        pair_ori = ori_dir / f"{md5_rep}.jpg"
        _base_img(64, 64, seed=19).save(pair_ori, format="JPEG", quality=85)
        pair_thumb = thumb_dir / f"{md5_rep}_0.png"
        _save_png(pair_thumb, {
            "parameters": json.dumps({
                "sui_image_params": {
                    "prompt": "thumb beats ori after recheck",
                    "model": "thumbWinXL.safetensors",
                    "steps": 22,
                }
            })
        }, seed=20)

        # Active trash_file exclusion fixture
        trashed_swarm = ori_dir / "trashed_swarm.png"
        _save_png(trashed_swarm, {
            "parameters": json.dumps({"sui_image_params": {"prompt": "must skip trashed file", "steps": 18}})
        }, seed=21)

        # Permission-denied fixture
        denied_none = ori_dir / "denied_none.png"
        _save_png(denied_none, {
            "parameters": json.dumps({"sui_image_params": {"prompt": "recovered after chmod", "steps": 19}})
        }, seed=22)

        # Preserved-timestamp inode-replacement fixture (exact 8192 bytes)
        replaced_same_ts = ori_dir / "replaced_same_ts.png"
        _make_same_size_png(replaced_same_ts, 8192, chunks=None, seed=23)

        # Set >24h historical mtime on dirs so dir_snapshot captures and skips unchanged dirs on warm restart
        old_dir_ts = int(time.time()) - 72 * 3600
        for d in (ori_dir, thumb_dir):
            os.utime(d, (old_dir_ts, old_dir_ts))
        try:
            # Initial scan populates SQLite with exact (st_dev, st_ino, mtime, size) and dir_snapshot
            with backend(binary, home, data, env={"KOKOMI_TEST_RECHECK_DELAY_MS": "60000"}) as (_, url, _):
                _scan(url, qq_lib, fast_alpha=True, dedupe=True, wait=True)
            # Warm restart verifies dir_snapshot exists for historical month dirs
            with backend(binary, home, data, env={"KOKOMI_TEST_RECHECK_DELAY_MS": "60000"}) as (_, url, _):
                st_snap = _wait_idle(url)
                assert st_snap["reconcile_telemetry"]["skipped_dirs"] == 2, st_snap["reconcile_telemetry"]

            db = data / "tiefsee_filter_cache.sqlite"
            # Downgrade rows in SQLite to simulate v1.44-cached state BEFORE v2.0 MetaRecheck runs!
            all_old_nones = [
                swarm_old, avif_old, vp8l_old, small_stealth_old, plain_none,
                rgb_stealth, vp8l_rgb_stealth, pair_thumb, trashed_swarm, denied_none, replaced_same_ts,
            ]
            with sqlite3.connect(str(db)) as conn:
                for p in all_old_nones:
                    sp = str(p.resolve())
                    conn.execute(
                        "UPDATE file SET source = 'none', model = '', family = '', cache_ver = 11, model_ver = 5 WHERE path = ?;",
                        (sp,),
                    )
                    conn.execute(
                        "UPDATE file_payload SET prompt = '', prompt_lower = '', neg_start = -1 "
                        "WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                        (sp,),
                    )
                    conn.execute(
                        "UPDATE file_analysis SET recheck_algo_ver = 0, recheck_mode = 0 "
                        "WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                        (sp,),
                    )
                # Downgrade unicode_escaped.png to model_ver=5 with raw \u6708\u4eae in prompt
                sp_uni = str(unicode_esc.resolve())
                conn.execute("UPDATE file SET model_ver = 5 WHERE path = ?;", (sp_uni,))
                conn.execute(
                    "UPDATE file_payload SET prompt = ? WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                    (r"night sky, \u6708\u4eae", sp_uni),
                )
                # Re-elect pair_ori as rep_file_id for md5_rep since both Ori and Thumb are now 'none'
                ori_row = conn.execute("SELECT file_id, path, mtime, size FROM file WHERE path = ?;", (str(pair_ori.resolve()),)).fetchone()
                assert ori_row is not None
                conn.execute(
                    "UPDATE library_image SET rep_file_id = ?, rep_path = ?, rep_mtime = ?, rep_size = ?, source = 'none', model = '', family = '' "
                    "WHERE qq_media_key = ?;",
                    (ori_row[0], ori_row[1], ori_row[2], ori_row[3], md5_rep),
                )
                # Also downgrade library_image rows for the downgraded single files
                for p in [swarm_old, avif_old, vp8l_old, small_stealth_old, plain_none, rgb_stealth, vp8l_rgb_stealth, trashed_swarm, denied_none, replaced_same_ts]:
                    conn.execute(
                        "UPDATE library_image SET source = 'none', model = '', family = '' WHERE rep_path = ?;",
                        (str(p.resolve()),),
                    )
                # Mark trashed_swarm.png as active in trash_item + trash_file!
                tr_row = conn.execute(
                    "SELECT file_id, path, st_dev, st_ino, mtime, size FROM file WHERE path = ?;",
                    (str(trashed_swarm.resolve()),),
                ).fetchone()
                assert tr_row is not None
                conn.execute(
                    "INSERT INTO trash_item(rec_id, display_path, qq_media_key, account_id, is_group, trashed_at_ms, expires_at_ms, status, last_error, snapshot_json) "
                    "VALUES (9999, ?, '', '', 0, 1700000000000, 1700086400000, 'active', '', '{}');",
                    (tr_row[1],),
                )
                tid = conn.execute("SELECT last_insert_rowid();").fetchone()[0]
                conn.execute(
                    "INSERT INTO trash_file(trash_id, file_id, path, mount_root, fsid_lo, fsid_hi, st_dev, st_ino, mtime, size, staging_path, state, is_offline, last_error) "
                    "VALUES (?, ?, ?, '/', 1, 1, ?, ?, ?, ?, '', 'active', 0, '');",
                    (tid, tr_row[0], tr_row[1], tr_row[2], tr_row[3], tr_row[4], tr_row[5]),
                )
                pair_lib_id_before = conn.execute(
                    "SELECT id FROM library_image WHERE qq_media_key = ?;", (md5_rep,)
                ).fetchone()[0]
                before_revs = dict(conn.execute("SELECT path, row_rev FROM file;").fetchall())
                conn.commit()

            # Replace replaced_same_ts.png with a NEW inode of the EXACT same size (8192) & EXACT same mtime!
            orig_st = replaced_same_ts.stat()
            repl_tmp = home / "replaced_tmp.png"
            _make_same_size_png(repl_tmp, orig_st.st_size, chunks={
                "parameters": json.dumps({"sui_image_params": {"prompt": "replaced inode must be rejected", "steps": 15}})
            }, seed=24)
            os.utime(repl_tmp, ns=(orig_st.st_atime_ns, orig_st.st_mtime_ns))
            os.replace(repl_tmp, replaced_same_ts)
            new_st = replaced_same_ts.stat()
            assert new_st.st_ino != orig_st.st_ino and new_st.st_size == orig_st.st_size and new_st.st_mtime_ns == orig_st.st_mtime_ns

            # chmod 000 denied_none.png (permission denied -> must NOT be stamped verified_none!)
            os.chmod(denied_none, 0)

            # Restore >24h historical mtime on ori_dir/thumb_dir and sync dir_snapshot so foreground reconcile skips them,
            # proving ALL verification and preserved-timestamp inode rejection happens strictly inside MetaRecheck!
            for d in (ori_dir, thumb_dir):
                os.utime(d, (old_dir_ts, old_dir_ts))
            with sqlite3.connect(str(db)) as conn:
                for d in (ori_dir, thumb_dir):
                    dst = d.stat()
                    ticks = 621355968000000000 + dst.st_mtime_ns // 100
                    conn.execute("UPDATE dir_snapshot SET dir_mtime = ? WHERE dir_path = ?;", (ticks, str(d.resolve())))
                conn.commit()

            # Run 1 (fast_alpha = True, requiredMode = 11): trigger MetaRecheck quickly!
            with backend(binary, home, data, env={"KOKOMI_TEST_RECHECK_DELAY_MS": "200"}) as (_, url, _):
                _wait_idle(url)

                def recheck_done_r1():
                    st = request(url, "/api/scan_status")
                    # Wait until swarm_old & unicode_esc & pair_thumb are upgraded and recheck stops running
                    if st.get("recheck_running"):
                        return None
                    q = {it["name"]: it for it in request(url, "/api/query", {"source": "all", "page_size": 200})["items"]}
                    if (
                        q.get("swarm_old_none.png", {}).get("source") == "other_ai"
                        and q.get("avif_old_none.avif", {}).get("source") == "other_ai"
                        and q.get("vp8l_old_none.webp", {}).get("source") == "novelai"
                        and q.get("small_stealth_old_none.png", {}).get("source") == "novelai"
                        and q.get(f"{md5_rep}_0.png", {}).get("source") == "other_ai"
                    ):
                        return (st, q)
                    return None

                st1, q1 = wait_for(recheck_done_r1, seconds=25)
                assert "recheck_running" in st1 and "recheck_done" in st1 and "recheck_total" in st1 and "recheck_found" in st1, st1
                assert st1["recheck_found"] >= 6, st1

                # Verify \uXXXX unescaped in unicode_escaped.png!
                uni_det = request(url, f"/api/prompt_detail?id={q1['unicode_escaped.png']['id']}")
                assert "月亮" in uni_det["positive"] and r"\u6708" not in uni_det["positive"], uni_det

                # Verify deduped QQ rep_file_id re-elected to Thumb while preserving library_image.id!
                assert q1[f"{md5_rep}_0.png"]["id"] == pair_lib_id_before, (q1[f"{md5_rep}_0.png"], pair_lib_id_before)
                assert f"{md5_rep}.jpg" not in q1, q1

            # Inspect SQLite after Run 1
            with sqlite3.connect(f"file:{db}?mode=ro", uri=True) as conn:
                rows1 = {
                    r[0]: r[1:]
                    for r in conn.execute(
                        "SELECT f.path, f.source, f.cache_ver, f.model_ver, f.row_rev, "
                        "COALESCE(fa.recheck_algo_ver, 0), COALESCE(fa.recheck_mode, 0) "
                        "FROM file f LEFT JOIN file_analysis fa ON fa.file_id = f.file_id;"
                    ).fetchall()
                }
            # Upgraded metadata_found rows
            for p, want_src, want_mode in [
                (swarm_old, "other_ai", 11),
                (avif_old, "other_ai", 10),
                (vp8l_old, "novelai", 11),
                (small_stealth_old, "novelai", 11),
                (pair_thumb, "other_ai", 11),
            ]:
                sp = str(p.resolve())
                src, cv, mv, rev, ralgo, rmode = rows1[sp]
                assert src == want_src and cv == want_mode + 10 and mv == 6 and rev == before_revs[sp] + 1 and ralgo == 1 and rmode == want_mode, (p.name, rows1[sp], before_revs[sp])

            # plain_none, rgb_stealth, vp8l_rgb_stealth -> verified_none at mode 11 (cache_ver=21, row_rev+1)
            for p in (plain_none, rgb_stealth, vp8l_rgb_stealth):
                sp = str(p.resolve())
                src, cv, mv, rev, ralgo, rmode = rows1[sp]
                assert src == "none" and cv == 21 and rev == before_revs[sp] + 1 and ralgo == 1 and rmode == 11, (p.name, rows1[sp], before_revs[sp])

            # unicode_escaped -> model_ver=6, row_rev+1
            sp_uni = str(unicode_esc.resolve())
            assert rows1[sp_uni][2] == 6 and rows1[sp_uni][3] == before_revs[sp_uni] + 1, (rows1[sp_uni], before_revs[sp_uni])

            # trashed_swarm -> skipped completely!
            sp_tr = str(trashed_swarm.resolve())
            assert rows1[sp_tr][0] == "none" and rows1[sp_tr][3] == before_revs[sp_tr] and rows1[sp_tr][4] == 0, (rows1[sp_tr], before_revs[sp_tr])

            # denied_none (chmod 000) -> NOT stamped verified!
            sp_den = str(denied_none.resolve())
            assert rows1[sp_den][0] == "none" and rows1[sp_den][1] == 11 and rows1[sp_den][3] == before_revs[sp_den] and rows1[sp_den][4] == 0, (rows1[sp_den], before_revs[sp_den])

            # replaced_same_ts (different inode, same size & mtime) -> rejected by fstat(fd)!
            sp_rep = str(replaced_same_ts.resolve())
            assert rows1[sp_rep][0] == "none" and rows1[sp_rep][1] == 11 and rows1[sp_rep][3] == before_revs[sp_rep] and rows1[sp_rep][4] == 0, (rows1[sp_rep], before_revs[sp_rep])

            # Restore chmod 644 on denied_none and verify Run 2 retries it AND skips already-verified plain_none!
            os.chmod(denied_none, 0o644)
            plain_rev_after_r1 = rows1[str(plain_none.resolve())][3]
            with backend(binary, home, data, env={"KOKOMI_TEST_RECHECK_DELAY_MS": "200"}) as (_, url, _):
                _wait_idle(url)
                wait_for(
                    lambda: next(
                        (it for it in request(url, "/api/query", {"source": "other_ai", "page_size": 200})["items"]
                         if it["name"] == "denied_none.png"),
                        None,
                    ),
                    seconds=20,
                )
                wait_for(lambda: not request(url, "/api/scan_status").get("recheck_running"), seconds=15)

            with sqlite3.connect(f"file:{db}?mode=ro", uri=True) as conn:
                plain_rev_after_r2 = conn.execute("SELECT row_rev FROM file WHERE path = ?;", (str(plain_none.resolve()),)).fetchone()[0]
                assert plain_rev_after_r2 == plain_rev_after_r1, "Already-verified plain_none must NOT be re-queued at same mode"

            # Run 3: Mode upgrade alpha-only (21) -> full (12/22) via config fast_alpha_only=False on cached dir_snapshot!
            cfg_path = data / "tiefsee_filter_config.json"
            cfg = json.loads(cfg_path.read_text(encoding="utf-8-sig"))
            cfg["fast_alpha_only"] = False
            cfg_path.write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
            with sqlite3.connect(str(db)) as conn:
                # Keep dir_snapshot fresh so foreground reconcile skips ori_dir, proving MetaRecheck performs the 21->22 mode upgrade!
                for d in (ori_dir, thumb_dir):
                    dst = d.stat()
                    ticks = 621355968000000000 + dst.st_mtime_ns // 100
                    conn.execute("UPDATE dir_snapshot SET dir_mtime = ?, target_cache_ver = 12 WHERE dir_path = ?;", (ticks, str(d.resolve())))
                conn.commit()

            with backend(binary, home, data, env={"KOKOMI_TEST_RECHECK_DELAY_MS": "200"}) as (_, url, _):
                _wait_idle(url)

                def mode_upgraded():
                    st = request(url, "/api/scan_status")
                    if st.get("recheck_running"):
                        return None
                    q = {it["name"]: it for it in request(url, "/api/query", {"source": "novelai", "page_size": 200})["items"]}
                    if "rgb_stealth.png" in q and "vp8l_rgb_stealth.webp" in q:
                        return q
                    return None

                q3 = wait_for(mode_upgraded, seconds=25)
                assert q3["rgb_stealth.png"]["source"] == "novelai" and q3["vp8l_rgb_stealth.webp"]["source"] == "novelai"

            with sqlite3.connect(f"file:{db}?mode=ro", uri=True) as conn:
                for p in (rgb_stealth, vp8l_rgb_stealth):
                    cv, rmode = conn.execute(
                        "SELECT f.cache_ver, fa.recheck_mode FROM file f JOIN file_analysis fa ON fa.file_id = f.file_id WHERE f.path = ?;",
                        (str(p.resolve()),),
                    ).fetchone()
                    assert cv == 22 and rmode == 12, (p.name, cv, rmode)
                cv_plain, rmode_plain = conn.execute(
                    "SELECT f.cache_ver, fa.recheck_mode FROM file f JOIN file_analysis fa ON fa.file_id = f.file_id WHERE f.path = ?;",
                    (str(plain_none.resolve()),),
                ).fetchone()
                assert cv_plain == 22 and rmode_plain == 12, (cv_plain, rmode_plain)

            # Run 4: Deterministic row_rev CAS rollback test on BOTH verified_none AND metadata_found
            # (concurrent watcher commits to the EXACT same file_id, st_dev, st_ino, mtime, size!)
            cas_dir = home / "cas_lib"
            cas_dir.mkdir()
            cas_none = cas_dir / "cas_verified_none.png"
            _base_img(64, 64, seed=31).save(cas_none, format="PNG")
            cas_found = cas_dir / "cas_metadata_found.png"
            _save_png(cas_found, {
                "parameters": json.dumps({"sui_image_params": {"prompt": "recheck cas loser prompt", "steps": 21}})
            }, seed=32)

            with backend(binary, home, data, env={"KOKOMI_TEST_RECHECK_DELAY_MS": "60000"}) as (_, url, _):
                _scan(url, cas_dir, fast_alpha=True, wait=True)

            # Reset both CAS files to recheck-eligible none rows (row_rev = 5)
            with sqlite3.connect(str(db)) as conn:
                for p in (cas_none, cas_found):
                    sp = str(p.resolve())
                    conn.execute(
                        "UPDATE file SET source = 'none', model = '', family = '', cache_ver = 11, model_ver = 5, row_rev = 5 WHERE path = ?;",
                        (sp,),
                    )
                    conn.execute(
                        "UPDATE file_payload SET prompt = '', prompt_lower = '', neg_start = -1 "
                        "WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                        (sp,),
                    )
                    conn.execute(
                        "UPDATE file_analysis SET recheck_algo_ver = 0, recheck_mode = 0 "
                        "WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                        (sp,),
                    )
                    conn.execute(
                        "UPDATE library_image SET source = 'none', model = '', family = '' WHERE rep_path = ?;",
                        (sp,),
                    )
                conn.commit()

            gate_base = home / "recheck_cas_gate"
            gate_ready = Path(str(gate_base) + ".ready")
            gate_go = Path(str(gate_base) + ".go")
            with backend(binary, home, data, env={
                "KOKOMI_TEST_RECHECK_DELAY_MS": "200",
                "KOKOMI_TEST_RECHECK_GATE_FILE": str(gate_base),
            }) as (_, url, _):
                _wait_idle(url)
                # Wait until MetaRecheck has finished fd-reading BOTH files and paused right before SQLite CAS!
                wait_for(lambda: gate_ready.exists(), seconds=20)

                # Simulate concurrent watcher commit on the EXACT same (file_id, st_dev, st_ino, mtime, size)!
                with sqlite3.connect(str(db)) as conn:
                    for p in (cas_none, cas_found):
                        sp = str(p.resolve())
                        conn.execute(
                            "UPDATE file SET source = 'comfyui', model = 'watcher_winner', family = 'ComfyUI', "
                            "cache_ver = 22, model_ver = 6, row_rev = row_rev + 1 WHERE path = ?;",
                            (sp,),
                        )
                        conn.execute(
                            "UPDATE file_payload SET prompt = 'watcher concurrent prompt', prompt_lower = 'watcher concurrent prompt' "
                            "WHERE file_id = (SELECT file_id FROM file WHERE path = ?);",
                            (sp,),
                        )
                    conn.commit()

                # Release MetaRecheck into its CAS commit!
                gate_go.write_text("go", encoding="utf-8")
                wait_for(lambda: not request(url, "/api/scan_status").get("recheck_running"), seconds=20)
                time.sleep(0.3)

            with sqlite3.connect(f"file:{db}?mode=ro", uri=True) as conn:
                for p in (cas_none, cas_found):
                    sp = str(p.resolve())
                    row = conn.execute(
                        "SELECT f.source, f.model, f.cache_ver, f.row_rev, fp.prompt, COALESCE(fa.recheck_algo_ver, 0) "
                        "FROM file f JOIN file_payload fp ON fp.file_id = f.file_id "
                        "LEFT JOIN file_analysis fa ON fa.file_id = f.file_id "
                        "WHERE f.path = ?;",
                        (sp,),
                    ).fetchone()
                    assert row == ("comfyui", "watcher_winner", 22, 6, "watcher concurrent prompt", 0), (p.name, row)

            _assert_zero_errors(data / "运行日志.log")
        finally:
            try:
                if denied_none.exists():
                    os.chmod(denied_none, 0o644)
            except OSError:
                pass
    print("PASS Slice 4: MetaRecheck fd-bound O_NOFOLLOW+fstat, row_rev CAS (both outcomes), mode upgrade 21->22, trash exclusion & rep_file_id re-election")


def main():
    if len(sys.argv) < 2:
        raise SystemExit("Usage: python3 tests/v2_metadata.py <backend-binary>")
    binary = Path(sys.argv[1]).resolve()
    test_slice1_expanded_metadata_and_nai_gen(binary)
    test_slice2_avif_vp8l_caps_and_corrupt(binary)
    test_slice3_tomato_embedded_metadata_authority(binary)
    test_slice4_meta_recheck_fd_cas_and_modes(binary)


if __name__ == "__main__":
    main()
