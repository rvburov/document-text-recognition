#!/usr/bin/env python3
"""Draw pinned drafting glyphs and audit raw Tesseract character errors in context."""
from argparse import ArgumentParser
from collections import Counter
from dataclasses import dataclass
from hashlib import sha256
from html import escape
from io import BytesIO
from itertools import combinations
from math import radians, tan
from pathlib import Path
from shutil import copyfile
from string import ascii_lowercase, ascii_uppercase, digits
from tempfile import TemporaryDirectory
import base64
import ctypes
import json
import os
import sys
import unicodedata

# Both the native reader and NumPy must inherit this limit before their libraries load.
os.environ.setdefault("OMP_THREAD_LIMIT", "1")
os.environ.setdefault("OPENBLAS_NUM_THREADS", "1")
sys.dont_write_bytecode = True
import numpy as np
from PIL import Image, ImageChops, ImageDraw, ImageFilter, ImageFont, __version__ as PIL_VERSION
from fontTools import __version__ as FONTTOOLS_VERSION
from fontTools.ttLib import TTFont

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path.insert(0, str(REPO / "tools/GostTraining"))
from native_tesseract import Reader

CYRILLIC = "абвгдеёжзийклмнопрстуфхцчшщъыьэюя"
LATIN = ascii_uppercase + ascii_lowercase
SYMBOLS = digits + ".-/()+°,±×№"
GLYPHS = CYRILLIC.upper() + CYRILLIC + LATIN + SYMBOLS
FONT_GOST = "e83689021a988a15736a70799aa166345499de548664079c58435d54d7cd973e"
FONT_A = "3caec4e2a004eacf8aea6883781015fc2df9b7c0154e974cec97f22299d7fc0e"
FONT_B = "510f175c6856e7d9fc4ab2388266cf09860ef7e9ab10fc1baa6b64d09e4c63d9"
V3_SHA = "c92b7c889f0bd4fb07ca90148c011be7a1865be2b8bba036fa1a86d875a5add0"
PAIRS = ("вб", "бд", "ъь", "З3", "Э3", "О0", "O0", "ОO", "тm", "ВB", "ЕЁ", "её", "ий", "ИУ", "Л/")


@dataclass(frozen=True)
class Style:
    key: str
    label: str
    font: str
    sha256: str
    shear_degrees: int = 0

    @property
    def path(self):
        return REPO / "tests/Core.Tests/Fonts" / self.font


STYLES = (
    Style("metrolog-a-slanted", "Metrolog A, наклонный", "GOST2.304-81TypeA-Slanted.ttf", FONT_GOST),
    Style("opengost-a-upright", "OpenGOST A, прямой", "OpenGOSTtypeA-Regular.ttf", FONT_A),
    Style("opengost-a-slanted", "OpenGOST A, +15°", "OpenGOSTtypeA-Regular.ttf", FONT_A, 15),
    Style("opengost-b-upright", "OpenGOST B, прямой", "OpenGOSTtypeB-Regular.ttf", FONT_B),
    Style("opengost-b-slanted", "OpenGOST B, +15°", "OpenGOSTtypeB-Regular.ttf", FONT_B, 15),
)
CONDITIONS = {"clean300": 300, "simulated200": 200}


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def specimens():
    data = json.loads((HERE / "specimens.json").read_text(encoding="utf-8"))
    lines = [("name", text) for text in data["cyrillic_names"]]
    lines += [("name_upper", text.upper()) for text in data["cyrillic_names"]]
    lines += [("mixed_name", text) for text in data["mixed_names"]]
    lines += [("designation", text) for text in data["designations"]]
    lines += [("mark", text) for text in data["marks"]]
    if len({text for _, text in lines}) != len(lines):
        raise ValueError("Duplicate contextual specimens")
    text = "".join(text for _, text in lines)
    if set(GLYPHS).difference(text) or set(text).difference(GLYPHS + " "):
        raise ValueError("Contextual specimens must contain every atlas character and only those characters")
    return lines


def check_fonts():
    for style in STYLES:
        if digest(style.path) != style.sha256:
            raise ValueError(f"Font SHA-256 mismatch: {style.path}")
        with TTFont(style.path) as font:
            cmap = font.getBestCmap()
            missing = [c for c in GLYPHS if ord(c) not in cmap or cmap[ord(c)] == ".notdef"]
            if missing:
                raise ValueError(f"Missing character mappings in {style.font}: {missing}")


def at_cap_height(style, target_px):
    probe = ImageFont.truetype(style.path, 256)
    _, top, _, bottom = probe.getbbox("Н", anchor="ls")
    return ImageFont.truetype(style.path, round(256 * target_px / (bottom - top)))


def render(text, style, cap_px, margin=16, glyph=False):
    font = at_cap_height(style, cap_px)
    left, top, right, bottom = font.getbbox(text, anchor="ls")
    if glyph:
        # Place all individual glyphs at a shared baseline and cap scale.  The fixed
        # vertical space retains lower-case height differences, descenders and accents.
        top = min(top, round(-1.43 * cap_px))
        bottom = max(bottom, round(0.46 * cap_px))
    height = bottom - top + 2 * margin
    shear = tan(radians(style.shear_degrees))
    width = right - left + 2 * margin + round(height * shear) + 2
    image = Image.new("L", (width, height), 255)
    baseline = margin - top
    ImageDraw.Draw(image).text((margin - left, baseline), text, font=font, anchor="ls", fill=0)
    if shear:
        image = image.transform(image.size, Image.Transform.AFFINE, (1, shear, -height * shear, 0, 1, 0),
                                resample=Image.Resampling.BICUBIC, fillcolor=255)
    return image, baseline


def line_image(text, style, condition, role):
    dpi = CONDITIONS[condition]
    cap_mm = 5 if role == "designation" else 3.5
    image, _ = render(text, style, cap_mm * dpi / 25.4, margin=24)
    if condition == "simulated200":
        salt = sha256(f"{style.key}|{text}|{condition}".encode()).digest()[:8]
        rng = np.random.default_rng(int.from_bytes(salt, "big"))
        image = image.rotate(0.9, resample=Image.Resampling.BICUBIC, fillcolor=255)
        data = np.asarray(image.filter(ImageFilter.GaussianBlur(0.7)), dtype=np.float32)
        image = Image.fromarray(np.clip(data + rng.normal(0, 6, data.shape), 0, 255).astype(np.uint8))
        with BytesIO() as jpeg:
            image.save(jpeg, format="JPEG", quality=78)
            jpeg.seek(0)
            image = Image.open(jpeg).convert("L")
    return image


def mask(image):
    binary = image.point(lambda value: 255 if value < 128 else 0)
    bounds = binary.getbbox()
    if bounds is None:
        raise ValueError("A rendered glyph is empty")
    return binary.crop(bounds), bounds


def glyph_metrics(style):
    glyphs = {}
    bitmaps = {}
    for char in GLYPHS:
        image, baseline = render(char, style, 96, glyph=True)
        binary, (left, top, right, bottom) = mask(image)
        glyphs[char] = {
            "codepoint": f"U+{ord(char):04X}", "ink_width_px": right - left, "ink_height_px": bottom - top,
            "top_above_baseline_px": baseline - top, "bottom_below_baseline_px": bottom - baseline,
            "ink_px": binary.histogram()[255],
        }
        bitmaps[char] = binary
    exact_pairs = []
    for a, b in combinations(GLYPHS, 2):
        first, second = bitmaps[a], bitmaps[b]
        if first.size == second.size and first.tobytes() == second.tobytes():
            exact_pairs.append(a + b)
    pairs = {}
    for a, b in PAIRS:
        # Compare binary glyph shapes after centering aligned ink boxes. Keep their native scale.
        first, second = bitmaps[a], bitmaps[b]
        width, height = max(first.width, second.width), max(first.height, second.height)
        aligned = []
        for binary in (first, second):
            canvas = Image.new("L", (width, height))
            canvas.paste(binary, ((width - binary.width) // 2, (height - binary.height) // 2))
            aligned.append(canvas)
        overlap = ImageChops.multiply(*aligned).histogram()[255]
        union = ImageChops.lighter(*aligned).histogram()[255]
        pairs[a + b] = {"same_mask": first.size == second.size and first.tobytes() == second.tobytes(),
                        "centered_iou": round(overlap / union, 4)}
    return {"glyphs": glyphs, "same_mask_pairs": exact_pairs, "confusable_pairs": pairs}


def align(truth, read):
    distances = [[0] * (len(read) + 1) for _ in range(len(truth) + 1)]
    for i in range(1, len(truth) + 1):
        distances[i][0] = i
    for j in range(1, len(read) + 1):
        distances[0][j] = j
    for i, a in enumerate(truth, 1):
        for j, b in enumerate(read, 1):
            distances[i][j] = min(distances[i - 1][j] + 1, distances[i][j - 1] + 1,
                                  distances[i - 1][j - 1] + (a != b))
    result = []
    i, j = len(truth), len(read)
    while i or j:
        if i and j and distances[i][j] == distances[i - 1][j - 1] + (truth[i - 1] != read[j - 1]):
            result.append((truth[i - 1], read[j - 1]))
            i, j = i - 1, j - 1
        elif i and distances[i][j] == distances[i - 1][j] + 1:
            result.append((truth[i - 1], ""))
            i -= 1
        else:
            result.append(("", read[j - 1]))
            j -= 1
    return result[::-1]


def read_style(style, condition, lines, engines, work):
    counts = {key: {char: Counter() for char in GLYPHS} for key in engines}
    insertions = {key: Counter() for key in engines}
    exact = Counter()
    rows = []
    image_path = work / "line.png"
    for index, (role, truth) in enumerate(lines, 1):
        image = line_image(truth, style, condition, role)
        image.save(image_path)
        readings = {}
        for key, engine in engines.items():
            text, scores = engine.read(image_path, CONDITIONS[condition])
            predicted = " ".join(text.split())
            exact[key] += predicted == truth
            for a, b in align(truth, predicted):
                if a in counts[key]:
                    counts[key][a][b] += 1
                elif not a and b:
                    insertions[key][b] += 1
            readings[key] = {"raw": text, "minimum_line_confidence": min(scores) if scores else None}
        rows.append({"id": index, "role": role, "expected": truth, "png_sha256": digest(image_path), "readings": readings})
    models = {}
    for key, chars in counts.items():
        if any(not observed for observed in chars.values()):
            raise ValueError("A character has no contextual evidence")
        models[key] = {"exact_lines": exact[key], "lines": len(lines), "insertions": dict(insertions[key]),
                       "characters": {
                           char: {"total": sum(observed.values()), "correct": observed[char],
                                  "mistaken_for": {actual: n for actual, n in observed.most_common() if actual != char}}
                           for char, observed in chars.items()
                       }}
    return {"models": models, "samples": rows}


def image_tag(image, alternative, css="glyph"):
    with BytesIO() as png:
        image.save(png, format="PNG")
        encoded = base64.b64encode(png.getvalue()).decode("ascii")
    return f'<img class="{css}" src="data:image/png;base64,{encoded}" alt="{escape(alternative)}">'


def comparison_sheet(report):
    labels = ("Metrolog A", "OpenGOST A", "OpenGOST A +15°", "OpenGOST B", "OpenGOST B +15°")
    font_path = REPO / "src/Ui/Assets/Fonts/GolosText-Regular.ttf"
    title = ImageFont.truetype(font_path, 32)
    label = ImageFont.truetype(font_path, 20)
    small = ImageFont.truetype(font_path, 15)
    first_column = 155
    cell_width, cell_height = 194, 80
    header = 140
    sheet = Image.new("RGB", (first_column + cell_width * len(STYLES) + 20, header + cell_height * len(PAIRS) + 20), "#fafbf9")
    draw = ImageDraw.Draw(sheet)
    draw.text((20, 20), "Сходные знаки ГОСТ Type A и B", font=title, fill="#123d34")
    draw.text((20, 66), "Общая высота прописной буквы. Под каждой парой показано перекрытие чёрных пикселей.", font=small, fill="#38554d")
    for column, heading in enumerate(labels):
        x = first_column + column * cell_width
        draw.text((x + cell_width // 2, 112), heading, font=label, fill="#123d34", anchor="mm")
    for row, pair in enumerate(PAIRS):
        y = header + row * cell_height
        draw.rectangle((15, y, sheet.width - 15, y + cell_height - 1), fill="#ffffff" if row % 2 == 0 else "#edf5f0")
        draw.text((25, y + 13), " / ".join(pair), font=label, fill="#123d34")
        draw.text((25, y + 39), " / ".join(f"U+{ord(c):04X}" for c in pair), font=small, fill="#38554d")
        for column, style in enumerate(STYLES):
            x = first_column + column * cell_width
            for index, char in enumerate(pair):
                glyph, _ = render(char, style, 96, glyph=True)
                bounds = glyph.point(lambda value: 255 if value < 245 else 0).getbbox()
                if bounds is None:
                    raise ValueError(f"Cannot preview empty glyph {char}")
                glyph = glyph.crop(bounds)
                glyph = glyph.resize((round(glyph.width * 0.37), round(glyph.height * 0.37)), Image.Resampling.LANCZOS)
                pos = (x + (52 if index == 0 else 138) - glyph.width // 2, y + (52 - glyph.height) // 2)
                transparency = ImageChops.invert(glyph)
                sheet.paste("#182622", (*pos, pos[0] + glyph.width, pos[1] + glyph.height), transparency)
            value = report["visual"][style.key]["confusable_pairs"][pair]["centered_iou"]
            draw.text((x + cell_width // 2, y + 62), f"{value:.3f}", font=small, fill="#38554d", anchor="mm")
    return sheet


def html_atlas(report, lines):
    parts = ["""<!doctype html>
<html lang="ru"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Атлас знаков ГОСТ Type A и B</title><style>
body{margin:2rem auto;padding:0 1rem;max-width:75rem;background:#fafbf9;color:#182622;font:16px/1.55 system-ui,sans-serif}
h1,h2{line-height:1.2;color:#123d34} a{color:#086a59} table{width:100%;border-collapse:collapse;background:white;margin:1rem 0 2rem}
caption{text-align:left;color:#38554d} th,td{border-bottom:1px solid #dce7e1;padding:.45rem;text-align:left;vertical-align:top}
th{background:#e9f4ee} td:first-child{font-weight:bold} .scroll{overflow:auto} small{display:block;color:#486356;font-size:.78rem}
.glyph{height:58px;vertical-align:middle} .line{max-width:100%;height:auto;max-height:82px} code{font-size:1em}
.metric{white-space:nowrap} details{background:white;padding:.9rem;margin:1rem 0;border:1px solid #dce7e1}
</style><body><h1>Атлас знаков ГОСТ Type A и B</h1>
<p>Формы показаны с общей высотой прописной буквы. Данные взяты из закреплённых шрифтов Metrolog и OpenGOST.
У наклонных вариантов OpenGOST применён геометрический наклон на 15°. Отдельный образец из коммерческих САПР ещё требуется.</p>
<p><a href="#glyphs">Формы знаков</a> · <a href="#instances">Знаки в словах</a> · <a href="#pairs">Сходные формы</a> · <a href="#ocr">Ошибки OCR</a></p>
<h2 id="glyphs">Формы знаков</h2>
<p>В таблице есть 33 прописные и 33 строчные русские буквы, включая Ё/ё, латиница, цифры и знаки из полей.</p>
<div class="scroll"><table><thead><tr><th scope="col">Знак</th>"""]
    parts.extend(f'<th scope="col">{escape(style.label)}</th>' for style in STYLES)
    parts.append("</tr></thead><tbody>")
    for char in GLYPHS:
        parts.append(f'<tr><th scope="row">{escape(char)}<small>U+{ord(char):04X}</small></th>')
        for style in STYLES:
            image, _ = render(char, style, 96, glyph=True)
            m = report["visual"][style.key]["glyphs"][char]
            parts.append(f'<td>{image_tag(image, char + " " + style.label)}'
                         f'<small>{m["ink_width_px"]}×{m["ink_height_px"]} px</small></td>')
        parts.append("</tr>")
    parts.append("</tbody></table></div><h2 id=\"instances\">Знаки в словах</h2>")
    wanted = {"Ёмкость подъёмная", "Шпилька резьбовая", "Траверса въездная", "Плата CAN", "ДЕЖИ.504128.673Э3"}
    for style in STYLES:
        parts.append(f'<details><summary>{escape(style.label)}</summary>')
        for role, truth in lines:
            if truth in wanted:
                image = line_image(truth, style, "clean300", role)
                parts.append(f'<p>{image_tag(image, truth, "line")}<small>{escape(truth)}</small></p>')
        parts.append("</details>")
    parts.append("""<h2 id="pairs">Сходные формы</h2>
<p>Перекрытие чёрных пикселей после совмещения центров границ показывает сходство формы при заданном размере.
Точное совпадение масок отмечено знаком «=». Распознавание учитывает ещё положение в строке и соседние знаки.</p>
<div class="scroll"><table><thead><tr><th scope="col">Пара</th>""")
    parts.extend(f'<th scope="col">{escape(style.label)}</th>' for style in STYLES)
    parts.append("</tr></thead><tbody>")
    for pair in PAIRS:
        label = " / ".join(f"{c} U+{ord(c):04X}" for c in pair)
        parts.append(f'<tr><th>{escape(label)}</th>')
        for style in STYLES:
            comparison = report["visual"][style.key]["confusable_pairs"][pair]
            equal = " =" if comparison["same_mask"] else ""
            parts.append(f'<td>{comparison["centered_iou"]:.3f}{equal}</td>')
        parts.append("</tr>")
    parts.append("</tbody></table></div><h2 id=\"ocr\">Ошибки OCR</h2>")
    parts.append("<p>Каждая строка проверяется в чистом растре 300 dpi и имитации скана 200 dpi. Сравнение сохраняет регистр, Ё/ё и алфавит. Здесь проверяется Tesseract в режиме одной строки.</p>")
    if not report["measurements"]:
        parts.append("<p>Сгенерирован визуальный атлас. Измерения OCR отсутствуют.</p>")
    for style in STYLES:
        for condition, dpi in CONDITIONS.items():
            result = report["measurements"].get(style.key, {}).get(condition)
            if not result:
                continue
            for model, statistics in result["models"].items():
                parts.append(f'<details><summary>{escape(style.label)} · {dpi} dpi · {escape(model)} · '
                             f'{statistics["exact_lines"]}/{statistics["lines"]} точных строк</summary>')
                parts.append('<div class="scroll"><table><thead><tr><th>Знак</th><th>Верно / всего</th><th>Замены и пропуски</th></tr></thead><tbody>')
                for char in GLYPHS:
                    c = statistics["characters"][char]
                    mistakes = ", ".join(f"{actual or '∅'} × {n}" for actual, n in c["mistaken_for"].items())
                    parts.append(f'<tr><th>{escape(char)}<small>U+{ord(char):04X}</small></th>'
                                 f'<td class="metric">{c["correct"]}/{c["total"]}</td><td>{escape(mistakes)}</td></tr>')
                parts.append("</tbody></table></div></details>")
    parts.append('<p><a href="glyph-report.json">Ответы OCR и измерения каждого знака в JSON</a></p></body></html>')
    return "\n".join(parts) + "\n"


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, help="Path to an experimental Tesseract .traineddata model")
    parser.add_argument("--visual-only", action="store_true", help="Generate the atlas without starting OCR")
    args = parser.parse_args()
    if args.visual_only and args.candidate:
        parser.error("--candidate requires an OCR run")
    check_fonts()
    lines = specimens()
    args.output.mkdir(parents=True, exist_ok=True)
    report = {
        "schema_version": 1, "font_styles": [vars(style) for style in STYLES],
        "reference_sha256": digest(HERE / "specimens.json"), "comparison": "Whitespace folded, no script/case/ё normalization.",
        "pillow": PIL_VERSION, "numpy": np.__version__, "fonttools": FONTTOOLS_VERSION, "tesseract": None, "psm": 7,
        "glyph_cap_height_px": 96, "mask_threshold": 128, "name_cap_height_mm": 3.5, "designation_cap_height_mm": 5,
        "conditions": {"clean300": {"dpi": 300}, "simulated200": {"dpi": 200, "rotation_degrees": 0.9,
                       "blur_sigma_px": 0.7, "noise_stddev_0_to_255": 6, "jpeg_quality": 78}},
        "model_sha256": {}, "distinct_contextual_lines": len(lines),
        "characters": [{"char": c, "codepoint": f"U+{ord(c):04X}", "name": unicodedata.name(c)} for c in GLYPHS],
        "visual": {style.key: glyph_metrics(style) for style in STYLES}, "measurements": {},
    }
    if not args.visual_only:
        tessdata = REPO / "ocr/tessdata"
        model_v3 = tessdata / "rus_gost.traineddata"
        if digest(model_v3) != V3_SHA:
            raise ValueError("Audit expects the pinned V3 model")
        report["model_sha256"] = {
            "default_rus": digest(tessdata / "rus.traineddata"), "V3": digest(model_v3),
            "eng": digest(tessdata / "eng.traineddata"),
        }
        with TemporaryDirectory(prefix="gost-glyph-") as temporary:
            work = Path(temporary)
            engines = {}
            try:
                engines["Штатный rus+eng"] = Reader(tessdata, "rus+eng", psm=7)
                engines["V3 rus_gost+eng"] = Reader(tessdata, "rus_gost+eng", psm=7)
                version = engines["Штатный rus+eng"].tess.TessVersion
                version.argtypes, version.restype = [], ctypes.c_char_p
                report["tesseract"] = version().decode("ascii")
                if args.candidate:
                    candidate_model = work / "rus_candidate.traineddata"
                    copyfile(args.candidate, candidate_model)
                    copyfile(tessdata / "eng.traineddata", work / "eng.traineddata")
                    report["model_sha256"]["candidate"] = digest(candidate_model)
                    engines["Кандидат rus_candidate+eng"] = Reader(work, "rus_candidate+eng", psm=7)
                for style in STYLES:
                    report["measurements"][style.key] = {}
                    for condition in CONDITIONS:
                        measured = read_style(style, condition, lines, engines, work)
                        report["measurements"][style.key][condition] = measured
                        counts = ", ".join(f"{key}: {value['exact_lines']}/{value['lines']}" for key, value in measured["models"].items())
                        print(f"{style.key} / {condition}: {counts}", flush=True)
            finally:
                for engine in engines.values():
                    engine.close()
    (args.output / "glyph-report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    (args.output / "atlas.html").write_text(html_atlas(report, lines), encoding="utf-8")
    comparison_sheet(report).save(args.output / "comparison.png")
    print(f"{len(GLYPHS)} glyphs, {len(STYLES)} styles, {len(lines)} contextual lines: {args.output}")


if __name__ == "__main__":
    main()
