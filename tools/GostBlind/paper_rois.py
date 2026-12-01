#!/usr/bin/env python3
"""Compare Tesseract in saved fields from a separately prepared paper-scan corpus."""
import argparse
import json
from pathlib import Path
import subprocess
import sys

from PIL import ImageOps
import pypdfium2

from compare import V3_SHA, load, measure, sha as file_sha, validate_report
from render import ROOT, sha, write_json

DPI = 300


def prepare(corpus, output):
    manifest_file = corpus / "manifest.json"
    manifest = load(manifest_file)
    if manifest.get("evaluationPartition") != "actual-paper":
        raise ValueError("Direct paper evaluation requires an actual-paper corpus")
    folder = output / "evaluation"
    folder.mkdir(parents=True, exist_ok=False)
    rows = []
    for entry in manifest["documents"]:
        pdf_bytes = (corpus / entry["file"]).read_bytes()
        if sha(pdf_bytes) != entry["sha256"].lower():
            raise ValueError(f"Source scan hash differs: {entry['id']}")
        pdf = pypdfium2.PdfDocument(pdf_bytes)
        try:
            page = pdf[entry["page"]]
            try:
                bitmap = page.render(scale=DPI / 72, grayscale=True)
                try:
                    raster = bitmap.to_pil().convert("L")
                finally:
                    bitmap.close()
            finally:
                page.close()
        finally:
            pdf.close()
        for region in entry["regions"]:
            role = region["role"]
            if role == "Type" and entry.get("typeAbsent"):
                continue
            truth = entry["expected"][role.lower()]
            box = region["bounds"]
            x, y, w, h = (box[k] for k in ("x", "y", "width", "height"))
            if min(x, y) < 0 or min(w, h) <= 0 or x + w > 1 or y + h > 1:
                raise ValueError(f"Saved field rectangle outside the scan: {entry['id']}/{role}")
            rect = (round(x * raster.width), round(y * raster.height),
                    round((x + w) * raster.width), round((y + h) * raster.height))
            crop = ImageOps.expand(raster.crop(rect), border=24, fill=255)
            stem = f"{entry['id']}-{role.lower()}"
            image = folder / f"{stem}.png"
            label = folder / f"{stem}.gt.txt"
            crop.save(image, dpi=(DPI, DPI))
            label.write_text(truth + "\n", encoding="utf-8", newline="\n")
            rows.append({
                "Id": stem, "CaseId": entry["id"], "Role": role, "Dpi": DPI,
                "Renderer": "PDFium paper scan saved rectangle", "File": image.name,
                "CropSha256": file_sha(image), "GroundTruthSha256": file_sha(label),
                "SourcePdfSha256": sha(pdf_bytes), "Bounds": box,
                "PixelRect": rect, "OriginalSource": entry["originalSource"],
                "OriginalSha256": entry["originalSha256"], "OriginalPage": entry["originalPage"],
            })
    if not rows:
        raise ValueError("Paper corpus contains no saved fields")
    write_json(folder / "lines.json", {"CorpusManifestSha256": file_sha(manifest_file), "Lines": rows})
    print(f"Prepared {len(rows)} saved paper fields from {len(manifest['documents'])} documents")
    return rows


def method_scores(rows):
    return {
        "strict": measure(rows),
        "spacing_insensitive_exact": sum(
            "".join(r["truth"].split()) == "".join(r["actual"].split())
            if r["role"] == "Designation" else r["exact"]
            for r in rows
        ),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--corpus", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--candidate-tessdata", type=Path, required=True)
    parser.add_argument("--selection", type=Path, required=True)
    args = parser.parse_args()
    selected = load(args.selection)["selected_model_sha256"].lower()
    if selected == V3_SHA or file_sha(args.candidate_tessdata / "rus_gost.traineddata") != selected:
        raise ValueError("Candidate differs from frozen development selection")
    rows = prepare(args.corpus, args.output)
    evaluator = ROOT / "tools/GostTraining/evaluate.py"
    results = {}
    models = {}
    manifest = args.output / "evaluation/lines.json"
    fixture = {r["Id"]: r for r in rows}
    for role, dir_path, expected in (
        ("v3", ROOT / "ocr/tessdata", V3_SHA),
        ("candidate", args.candidate_tessdata, selected),
    ):
        path = args.output / (role + ".json")
        command = [sys.executable, str(evaluator), "--corpus", str(args.output), "--split", "evaluation",
                   "--tessdata", str(dir_path), "--output", str(path),
                   "--designation-preserve8-psm13", "--final-evaluation"]
        with (args.output / (role + ".log")).open("wb") as log:
            subprocess.run(command, stdout=log, stderr=subprocess.STDOUT, check=True)
        report, answers = validate_report(path, file_sha(manifest), fixture, expected)
        results[role] = answers
        models[role] = report["model_sha256"]
    if models["v3"]["eng"] != models["candidate"]["eng"]:
        raise ValueError("Paper evaluations used different English models")
    grouped = sorted({r["Role"] for r in rows})
    records = []
    for r in rows:
        prior = results["v3"][r["Id"]]
        trial = results["candidate"][r["Id"]]
        records.append({
            **r, "truth": prior["truth"],
            "v3": prior["actual"], "candidate": trial["actual"],
            "line_confidence": {"v3": prior["min_line_confidence"], "candidate": trial["min_line_confidence"]},
        })
    comparison = {
        "scope": "Direct saved raster rectangles from actual paper scans. The application checks alignment and clipping separately.",
        "source_corpus_manifest_sha256": file_sha(args.corpus / "manifest.json"),
        "selection_sha256": file_sha(args.selection),
        "crop_manifest_sha256": file_sha(manifest),
        "model_sha256": models,
        "page_render_dpi": DPI,
        "roi_padding_pixels": 24,
        "summary": {
            engine: {"total": method_scores(list(answers.values())), "by_role": {
                key: method_scores([r for r in answers.values() if r["role"] == key]) for key in grouped
            }}
            for engine, answers in results.items()
        },
        "fields": records,
    }
    write_json(args.output / "comparison.json", comparison)
    print(json.dumps(comparison["summary"], ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
