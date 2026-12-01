#!/usr/bin/env python3
"""Render fixed independent field texts through embedded PDF fonts and PDFium."""
import argparse
from collections import Counter
import hashlib
import io
import json
import math
from pathlib import Path
import random

from fontTools.pens.boundsPen import BoundsPen
from fontTools.ttLib import TTFont as FontFile
from PIL import Image, ImageFilter
import PIL
import pypdfium2
from pypdfium2.version import PDFIUM_INFO, PYPDFIUM_INFO
import reportlab
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen import canvas

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
FONT_DIR = ROOT / "tests/Core.Tests/Fonts"
TRUTHS = HERE / "truths.json"
TRUTHS_SHA = "55221d64e16922bdd8afc0af9f4c327f69c819384460e46d5efb4637fc01c282"
ALPHABET = "абвгдеёжзийклмнопрстуфхцчшщъыьэюя"
PT_PER_MM = 72 / 25.4

METROLOG = (FONT_DIR / "GOST2.304-81TypeA-Slanted.ttf",
            "e83689021a988a15736a70799aa166345499de548664079c58435d54d7cd973e")
OPEN_A = (FONT_DIR / "OpenGOSTtypeA-Regular.ttf",
          "3caec4e2a004eacf8aea6883781015fc2df9b7c0154e974cec97f22299d7fc0e")
OPEN_B = (FONT_DIR / "OpenGOSTtypeB-Regular.ttf",
          "510f175c6856e7d9fc4ab2388266cf09860ef7e9ab10fc1baa6b64d09e4c63d9")
HISTORICAL = (HERE / "fonts/GOST-2.304-68-Italic.ttf",
              "f7a5a663db869f840ea99e5c93fccce04ef8113418634533b60ec53bc4fb10df")

# These are five contemporary style specimens and a separate historical-font stress test.
# The latter is not an implementation of modern Type A or Type B.
STYLES = (
    ("metrolog-a-slanted", METROLOG, 0, False),
    ("opengost-a-upright", OPEN_A, 0, False),
    ("opengost-a-slanted", OPEN_A, 15, False),
    ("opengost-b-upright", OPEN_B, 0, False),
    ("opengost-b-slanted", OPEN_B, 15, False),
    ("historical-1968-italic", HISTORICAL, 0, True),
)
CONDITIONS = (("clean-300", 300), ("scan-200", 200))


def sha(data):
    return hashlib.sha256(data).hexdigest()


def write_json(path, obj):
    path.write_text(json.dumps(obj, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def load_font(key, font_path, expected, used_characters):
    if sha(font_path.read_bytes()) != expected:
        raise ValueError(f"Font hash mismatch: {font_path}")
    with FontFile(font_path) as font:
        cmap = font.getBestCmap()
        missing = sorted({ch for ch in used_characters if ord(ch) not in cmap})
        if missing:
            raise ValueError(f"Missing Unicode characters in {key}: {missing}")
        glyphs = font.getGlyphSet()
        pen = BoundsPen(glyphs)
        glyphs[cmap[ord("Н")]].draw(pen)
        capital_height = (pen.bounds[3] - pen.bounds[1]) / font["head"].unitsPerEm
    pdfmetrics.registerFont(TTFont(key, str(font_path)))
    return capital_height


def render_pdf(name, lines, font_size, shear):
    """Each PDF page holds one isolated field and embeds its tested font."""
    longest = max(pdfmetrics.stringWidth(line, name, font_size) for line in lines)
    margin = 3.2 * PT_PER_MM
    line_height = 1.32 * font_size
    width = longest + 2 * margin + (0.25 + abs(shear)) * font_size
    height = len(lines) * line_height + 2 * margin
    output = io.BytesIO()
    document = canvas.Canvas(output, pagesize=(width, height), invariant=1, pageCompression=1)
    document.setFont(name, font_size)
    for index, line in enumerate(lines):
        baseline = height - margin - (index + 1) * line_height + 0.24 * font_size
        document.saveState()
        document.transform(1, 0, shear, 1, margin, baseline)
        document.drawString(0, 0, line)
        document.restoreState()
    document.showPage()
    document.save()
    return output.getvalue()


def rasterize(page, dpi, condition, seed):
    bitmap = page.render(scale=dpi / 72, grayscale=True)
    try:
        image = bitmap.to_pil().convert("L")
    finally:
        bitmap.close()
    if condition == "clean-300":
        return image
    rng = random.Random(seed)
    skew = rng.choice((-1.1, -0.75, 0.8, 1.2))
    image = image.rotate(skew, resample=Image.Resampling.BICUBIC, fillcolor=255)
    image = image.filter(ImageFilter.GaussianBlur(0.45))
    # Fixed uneven background and specks simulate mildly degraded photocopies.
    noise = [max(0, min(255, pixel + rng.randrange(-6, 4) - (2 if x % 17 == 0 else 0)))
             for x, pixel in enumerate(image.getdata())]
    image.putdata(noise)
    encoded = io.BytesIO()
    image.save(encoded, format="JPEG", quality=76)
    encoded.seek(0)
    with Image.open(encoded) as restored:
        return restored.convert("L")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    truth_bytes = TRUTHS.read_bytes()
    if sha(truth_bytes) != TRUTHS_SHA:
        raise ValueError("Independent truths changed after they were sealed")
    truth = json.loads(truth_bytes)
    cases = [
        (f"{kind}-{i:02}", text, role)
        for key, kind, role in (
            ("designations", "code", "Designation"),
            ("names", "name", "Name"),
            ("multiline_names", "multi", "Name"),
        )
        for i, text in enumerate(truth[key], 1)
    ]
    all_texts = [case[1] for case in cases]
    if len(set(all_texts)) != len(cases):
        raise ValueError("Repeated independent truth")
    counts = Counter("".join(all_texts))
    if not all(counts[ch] + counts[ch.upper()] for ch in ALPHABET):
        raise ValueError("Independent corpus is missing part of the Cyrillic alphabet")
    images = args.output / "evaluation"
    images.mkdir(parents=True, exist_ok=False)
    characters = set("".join(all_texts)) - {"\n"}
    specimens = []
    rows = []
    for key, (font_path, digest), tilt, holdout in STYLES:
        capital_height = load_font(key, font_path, digest, characters)
        specimens.append({"key": key, "font": font_path.relative_to(ROOT).as_posix(),
                          "font_sha256": digest, "added_slant_degrees": tilt, "unseen_font": holdout})
        for index, (case_id, raw, role) in enumerate(cases):
            heights = (3.5, 5, 4.2) if role == "Designation" else (2.8, 3.5, 4.5)
            cap_mm = heights[index % len(heights)]
            pdf = render_pdf(key, raw.splitlines(), cap_mm * PT_PER_MM / capital_height,
                             math.tan(math.radians(tilt)))
            document = pypdfium2.PdfDocument(pdf)
            try:
                page = document[0]
                try:
                    for condition, dpi in CONDITIONS:
                        stem = f"{key}-{condition}-{case_id}"
                        crop = images / f"{stem}.png"
                        ground_truth = images / f"{stem}.gt.txt"
                        image = rasterize(page, dpi, condition, f"gost-blind-20261201-{stem}")
                        image.save(crop, dpi=(dpi, dpi))
                        ground_truth.write_text(raw + "\n", encoding="utf-8", newline="\n")
                        rows.append({
                            "Id": stem, "CaseId": case_id, "Role": role, "Dpi": dpi,
                            "Renderer": f"{key}/{condition}", "Font": key, "Condition": condition,
                            "UnseenFont": holdout, "FieldLines": len(raw.splitlines()),
                            "CapitalHeightMm": cap_mm, "File": crop.name, "SourcePdfSha256": sha(pdf),
                            "CropSha256": sha(crop.read_bytes()), "GroundTruthSha256": sha(ground_truth.read_bytes()),
                        })
                finally:
                    page.close()
            finally:
                document.close()
    write_json(images / "lines.json", {
        "SchemaVersion": 1, "TruthsSha256": TRUTHS_SHA,
        "Renderer": {"name": "ReportLab + PDFium", "reportlab": reportlab.Version,
                     "pypdfium2": str(PYPDFIUM_INFO), "pdfium": str(PDFIUM_INFO), "pillow": PIL.__version__},
        "Fonts": specimens, "UniqueTruths": len(cases), "Images": len(rows),
        "CharacterCountsAcrossDistinctTruths": dict(sorted(counts.items())), "Lines": rows,
    })
    digest = sha((images / "lines.json").read_bytes())
    write_json(args.output / "seal.json", {
        "truths_sha256": TRUTHS_SHA, "manifest_sha256": digest,
        "renderer_script_sha256": sha(Path(__file__).read_bytes()),
        "unique_truths": len(cases), "images": len(rows),
    })
    print(f"Sealed {len(rows)} images of {len(cases)} independently authored field texts: {digest}")


if __name__ == "__main__":
    main()
