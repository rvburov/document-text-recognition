#!/usr/bin/env python3
"""Create a separate eight-document A/B corpus for full template-based OCR."""
import argparse
import io
import math
from pathlib import Path

import pypdfium2
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfgen import canvas

from render import OPEN_A, OPEN_B, PT_PER_MM, load_font, sha, write_json

PAGE_MM = (210, 297)
FIELD_BOXES = {
    # Display-space millimetres measured from the top-left of the A4 page.
    "Designation": (74, 239, 131, 15),
    "Name": (74, 254, 86, 23),
    "Type": (74, 277, 86, 15),
}
# Two documents per style. Opposite styles with the same form provide each other's
# saved template. No document uses itself or repeats its own values as a template.
CASES = (
    ("01", "a-upright", "specification", "ДБГЖ.734069.815", "Лебёдочный барабан"),
    ("02", "a-slanted", "specification", "ВЩКИ.139280.464", "Галтовочный ковш"),
    ("03", "b-upright", "specification", "ДЭБЛ.547036.285", "Кулачок сбрасывателя"),
    ("04", "b-slanted", "specification", "ФНУХ.025890.138-07", "Плата интерфейса USB-C"),
    ("05", "a-upright", "drawing", "ШГНЯ.407162.538СБ", "Дверца\nсъёмного кожуха"),
    ("06", "a-slanted", "drawing", "ЩЭФВ.960123.807СБ", "Ёршик маслосъёмный"),
    ("07", "b-upright", "drawing", "БЛЖП.304681.928СБ", "Объёмная\nгидромуфта"),
    ("08", "b-slanted", "drawing", "ГЯЩК.674093.352СБ", "Съёмная планка PACE"),
)
LABELS = ("Поз.", "Обозначение", "Наименование", "Кол.", "Примечание", "Сборочный чертеж")
ROI_INSET_MM = 1.4


def document_pdf(form, font, capital_height, shear, designation, name, document_type):
    scale = PT_PER_MM
    page_width, page_height = PAGE_MM
    pdf_bytes = io.BytesIO()
    pdf = canvas.Canvas(pdf_bytes, pagesize=(page_width * scale, page_height * scale),
                        invariant=1, pageCompression=1)

    def line(x1, y1, x2, y2, weight=0.22):
        pdf.setLineWidth(weight * scale)
        pdf.line(x1 * scale, (page_height - y1) * scale, x2 * scale, (page_height - y2) * scale)

    def box(x, y, width, height, weight=0.22):
        pdf.setLineWidth(weight * scale)
        pdf.rect(x * scale, (page_height - y - height) * scale, width * scale, height * scale)

    def field(text, x, y, width, height, cap_mm):
        rows = text.splitlines()
        step = cap_mm * 1.8
        font_size = cap_mm * scale / capital_height
        y = y + (height - cap_mm - step * (len(rows) - 1)) / 2 + cap_mm
        pdf.setFont(font, font_size)
        for row in rows:
            size = pdfmetrics.stringWidth(row, font, font_size)
            if size / scale + cap_mm * abs(shear) > width - 3:
                raise ValueError(f"Field text exceeds the available width: {text}")
            left = (x + width / 2) * scale - size / 2
            pdf.saveState()
            pdf.transform(1, 0, shear, 1, left, (page_height - y) * scale)
            pdf.drawString(0, 0, row)
            pdf.restoreState()
            y += step

    box(20, 5, 185, 287, 0.5)
    for value, role, height in ((designation, "Designation", 5), (name, "Name", 3.5),
                                (document_type, "Type", 2.7)):
        x, y, w, h = FIELD_BOXES[role]
        box(x, y, w, h, 0.35)
        if value:
            field(value, x, y, w, h, height)
    box(20, 239, 54, 53)
    for x in (27, 43, 58, 68):
        line(x, 239, x, 292)
    for y in (244, 249, 254, 260, 266, 272, 279, 285):
        line(20, y, 74, y)
    box(160, 254, 45, 38)
    for x in (173, 187, 197):
        line(x, 254, x, 292)
    for y in (260, 270, 277, 284):
        line(160, y, 205, y)

    if form == "specification":
        xs = (20, 35, 74, 153, 171, 205)
        for boundary in xs[1:-1]:
            line(boundary, 5, boundary, 239)
        for index, label in enumerate(LABELS[:-1]):
            field(label, xs[index], 5, xs[index + 1] - xs[index], 10, 1.8)
        for i in range(15, 239, 8):
            line(20, i, 205, i)
    else:
        # A flange with a bore and bolt circle, plus a side view and dimension lines.
        def circle(x, y, r):
            pdf.setLineWidth(0.35 * scale)
            pdf.circle(x * scale, (page_height - y) * scale, r * scale)
        circle(77, 80, 35)
        circle(77, 80, 18)
        for deg in (45, 135, 225, 315):
            rad = math.radians(deg)
            circle(77 + 26 * math.cos(rad), 80 + 26 * math.sin(rad), 3.5)
        line(36, 80, 118, 80, 0.12)
        line(77, 39, 77, 121, 0.12)
        for x, y, w, h in ((137, 45, 17, 70), (154, 54, 15, 52), (169, 62, 12, 36)):
            box(x, y, w, h, 0.35)
        line(131, 80, 190, 80, 0.12)
        for y in (124, 137):
            line(42, y, 112, y, 0.2)
            line(42, y - 2, 42, y + 3, 0.2)
            line(112, y - 2, 112, y + 3, 0.2)
        field("70", 65, 124, 24, 10, 2.5)
    pdf.showPage()
    pdf.save()
    return pdf_bytes.getvalue()


def roi(role):
    x, y, w, h = FIELD_BOXES[role]
    gap = ROI_INSET_MM
    return {"role": role, "bounds": {
        "x": (x + gap) / PAGE_MM[0], "y": (y + gap) / PAGE_MM[1],
        "width": (w - 2 * gap) / PAGE_MM[0], "height": (h - 2 * gap) / PAGE_MM[1],
    }}


def verify_visible_values(pdf_bytes, expected):
    document = pypdfium2.PdfDocument(pdf_bytes)
    try:
        page = document[0]
        try:
            text = page.get_textpage()
            try:
                width, height = page.get_size()
                for role, value in zip(FIELD_BOXES, expected):
                    b = roi(role)["bounds"]
                    actual = text.get_text_bounded(
                        width * b["x"], height * (1 - b["y"] - b["height"]),
                        width * (b["x"] + b["width"]), height * (1 - b["y"]),
                    )
                    if " ".join(actual.split()) != " ".join((value or "").split()):
                        raise ValueError(f"{role} text in its saved rectangle differs: {actual!r}")
            finally:
                text.close()
        finally:
            page.close()
    finally:
        document.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    docs_dir = args.output / "pdf"
    docs_dir.mkdir(parents=True, exist_ok=False)
    font_heights = {}
    used = set("".join(item[3] + item[4].replace("\n", "") for item in CASES) + "".join(LABELS) + "70")
    for style in ("a-upright", "a-slanted", "b-upright", "b-slanted"):
        font_heights[style] = load_font(style, *(OPEN_A if style.startswith("a-") else OPEN_B), used)
    documents = []
    for index, (case, style, form, designation, name) in enumerate(CASES):
        name_type = "Сборочный чертеж" if form == "drawing" else None
        pdf = document_pdf(form, style, font_heights[style],
                           math.tan(math.radians(15)) if style.endswith("slanted") else 0,
                           designation, name, name_type)
        verify_visible_values(pdf, (designation, name, name_type))
        path = docs_dir / f"gost-ab-{case}.pdf"
        path.write_bytes(pdf)
        # Match opposite kind letter (A or B) and a different field value on the same form.
        template_case = CASES[index // 4 * 4 + ((index % 4) + 2) % 4][0]
        regions = [roi("Designation"), roi("Name")]
        if name_type:
            regions.append(roi("Type"))
        documents.append({
            "id": f"gost-ab-{case}", "file": f"pdf/{path.name}", "sha256": sha(pdf),
            "fontFamily": f"OpenGOST {style}", "page": 0, "typeAbsent": name_type is None,
            "template": f"gost-ab-{template_case}", "regions": regions,
            "expected": {"designation": designation, "name": " ".join(name.split()).replace("ё", "е").replace("Ё", "Е"),
                         "type": name_type or "Спецификация"},
            "note": f"Authored PDF with embedded OpenGOST {style} and independent template text",
        })
    write_json(args.output / "manifest.json", {
        "version": 1, "title": "Синтетические чертежи и спецификации с OpenGOST Type A/B",
        "evaluationPartition": "synthetic-gost-ab", "documents": documents,
    })
    print(f"Generated and verified {len(documents)} A/B PDFs with saved regions: {args.output}")


if __name__ == "__main__":
    main()
