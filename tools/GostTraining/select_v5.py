#!/usr/bin/env python3
"""Freeze one candidate from the predeclared development comparison, never blind data."""
import argparse
import hashlib
import json
from pathlib import Path


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def aggregate(rows):
    return {"lines": len(rows), "exact": sum(row["exact"] for row in rows),
            "cer": sum(row["edit_distance"] for row in rows) / sum(row["truth_characters"] for row in rows),
            "single_engine_errors_at_confidence_0_30": sum(not row["exact"] and
                row["min_line_confidence"] is not None and row["min_line_confidence"] >= .30 for row in rows)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--research", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--plan", required=True, type=Path)
    args = parser.parse_args()
    if args.output.exists():
        raise ValueError("Refusing to overwrite frozen selection")
    plan = json.loads(args.plan.read_text())
    metadata = json.loads((args.research / "corpus/development/lines.json").read_text())
    by_id = {Path(row["File"]).stem: row for row in metadata["Lines"]}

    def read_report(path):
        report = json.loads(path.read_text())
        if (report["split"] != "development" or not report["designation_preserve8_psm13"] or
                report["post_ocr_corrections"] or report["manifest_sha256"] != sha(args.research / "corpus/development/lines.json")):
            raise ValueError(f"Report used a different selection policy or inputs: {path}")
        rows = report["results"]
        if len(rows) != len(by_id):
            raise ValueError("Incomplete development results")
        for row in rows:
            if by_id[row["id"]]["CropSha256"] != row["image_sha256"]:
                raise ValueError("Unfrozen input image")
        fonts = sorted({meta["Font"] for meta in by_id.values()})
        return report, {"summary": aggregate(rows),
            "by_font": {font: aggregate([row for row in rows if by_id[row["id"]]["Font"] == font]) for font in fonts},
            "by_role": report["by_role"], "report_sha256": sha(path), "report": str(path)}

    _, baseline = read_report(args.research / "development-v3-product-policy.json")
    candidates = []
    for checkpoint in plan["candidates"]:
        for form in checkpoint["forms"]:
            count = checkpoint["iterations"]
            path = args.research / f"development-{count}-{form}-product-policy.json"
            report, item = read_report(path)
            model = args.research / f"prepared/runs/corrected-{count}/{form}/rus_gost.traineddata"
            if sha(model) != report["model_sha256"]["rus_gost"]:
                raise ValueError("Model changed after development recognition")
            item.update({"iterations": count, "form": form, "model": str(model), "model_sha256": sha(model),
                         "model_bytes": model.stat().st_size})
            candidates.append(item)
    selected = min(candidates, key=lambda item: (-item["summary"]["exact"], item["summary"]["cer"],
                                               item["form"] != "int", item["iterations"]))
    frozen = {"schema_version": 1, "status": "Research candidate only; product model not changed",
        "selection_plan_sha256": sha(args.plan), "selection_criterion": plan["selection_criterion"],
        "selected_model_sha256": selected["model_sha256"],
        "selected_tessdata_directory": str(Path(selected["model"]).resolve().parent),
        "selected_model": selected["model"], "selected_policy": plan["development_primary_policy"],
        "baseline": baseline, "candidates": candidates, "selected": selected,
        "blind_truths_read": False, "blind_scores_used_for_selection": False,
        "confidence_scope": "One Tesseract engine on known line crops; confident errors are not application accepted filenames",
        "candidate_beats_v3_development_exact": selected["summary"]["exact"] > baseline["summary"]["exact"],
        "font_holdout": False, "authentic_paper_scan_evidence": False,
        "promotion_requires": "Independent blind raw Unicode, production glyph sweep, real PDF/full pair tests and separately measured performance"}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(frozen, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps({k: frozen[k] for k in ["selected_model_sha256", "selected_tessdata_directory",
          "selected_policy", "candidate_beats_v3_development_exact"]}, indent=2))
    print(json.dumps({"selected": selected["summary"], "baseline": baseline["summary"]}))


if __name__ == "__main__":
    main()
