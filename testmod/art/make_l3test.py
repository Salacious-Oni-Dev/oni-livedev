#!/usr/bin/env python3
"""Builds the test kanim for the L3 keyframe-edit check: testmod/anim/assets/livedev_l3test/.

Two symbols drawn here in code (a grey base square and an orange arm), one looping bank "spin"
of 12 frames in which the arm turns 30 degrees per frame. The check edits one element's
transform on a held frame, so the kanim only needs several frames, several elements per frame
and art nobody else owns.

Usage: KANIMAL_CLI=<path to kanimal-cli> python3 testmod/art/make_l3test.py
The SCML goes through `kanimal-cli kanim`; its atlas is shipped as livedev_l3test_0.png, the
numbered page name the game's mod loader expects.
"""
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from xml.sax.saxutils import quoteattr

from PIL import Image, ImageDraw

NAME = "livedev_l3test"
BANK = "spin"
FRAMES = 12
INTERVAL_MS = 33
OUT = Path(__file__).resolve().parent.parent / "anim" / "assets" / NAME


def draw(work: Path):
    base = Image.new("RGBA", (64, 64), (0, 0, 0, 0))
    d = ImageDraw.Draw(base)
    d.rectangle([2, 2, 61, 61], fill=(120, 124, 130, 255), outline=(40, 42, 46, 255), width=3)
    base.save(work / "base_0.png")
    arm = Image.new("RGBA", (16, 56), (0, 0, 0, 0))
    d = ImageDraw.Draw(arm)
    d.rectangle([1, 1, 14, 54], fill=(230, 140, 40, 255), outline=(90, 50, 10, 255), width=2)
    arm.save(work / "arm_0.png")


def scml() -> str:
    files = [("base_0.png", 64, 64), ("arm_0.png", 16, 56)]
    out = ['<spriter_data scml_version="1.0" generator="livedev-l3test" generator_version="v1">', '  <folder id="0">']
    for i, (f, w, h) in enumerate(files):
        out.append(f'    <file id="{i}" name={quoteattr(f)} width="{w}" height="{h}" pivot_x="0.5" pivot_y="0.5" />')
    out.append("  </folder>")
    out.append(f'  <entity id="0" name={quoteattr(NAME)}>')
    out.append(f'    <animation id="0" name={quoteattr(BANK)} length="{FRAMES * INTERVAL_MS}" interval="{INTERVAL_MS}">')
    out.append("      <mainline>")
    for k in range(FRAMES):
        out.append(f'        <key id="{k}" time="{k * INTERVAL_MS}">')
        out.append(f'          <object_ref id="0" timeline="0" key="{k}" z_index="1" />')
        out.append(f'          <object_ref id="1" timeline="1" key="{k}" z_index="2" />')
        out.append("        </key>")
    out.append("      </mainline>")
    out.append('      <timeline id="0" name="base_0">')
    for k in range(FRAMES):
        out.append(f'        <key id="{k}" time="{k * INTERVAL_MS}">')
        out.append('          <object folder="0" file="0" x="0" y="32" angle="0" scale_x="1" scale_y="1" a="1" />')
        out.append("        </key>")
    out.append("      </timeline>")
    out.append('      <timeline id="1" name="arm_0">')
    for k in range(FRAMES):
        out.append(f'        <key id="{k}" time="{k * INTERVAL_MS}">')
        out.append(f'          <object folder="0" file="1" x="0" y="64" angle="{(k * 30) % 360}" scale_x="1" scale_y="1" a="1" />')
        out.append("        </key>")
    out.append("      </timeline>")
    out.append("    </animation>")
    out.append("  </entity>")
    out.append("</spriter_data>")
    return "\n".join(out) + "\n"


def main():
    cli = os.environ.get("KANIMAL_CLI")
    if not cli or not Path(cli).exists():
        sys.exit("make_l3test: set KANIMAL_CLI to a kanimal-cli executable")
    with tempfile.TemporaryDirectory() as tmp:
        work = Path(tmp)
        draw(work)
        (work / f"{NAME}.scml").write_text(scml())
        env = dict(os.environ, DOTNET_SYSTEM_GLOBALIZATION_INVARIANT="1")
        r = subprocess.run([cli, "kanim", str(work / f"{NAME}.scml"), "--output", str(work)], capture_output=True, text=True, env=env)
        if r.returncode != 0:
            sys.exit(f"make_l3test: kanimal-cli exited {r.returncode}\n{r.stdout[-1500:]}\n{r.stderr[-1500:]}")
        OUT.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(work / f"{NAME}.png", OUT / f"{NAME}_0.png")
        for suffix in ("_anim.bytes", "_build.bytes"):
            shutil.copyfile(work / f"{NAME}{suffix}", OUT / f"{NAME}{suffix}")
    print(f"make_l3test: wrote {OUT}")


if __name__ == "__main__":
    main()
