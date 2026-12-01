#!/usr/bin/env python3
"""Compare frozen raw-OCR holdout reports; never activate or replace a model."""
import argparse
import hashlib
import json
from pathlib import Path


def distance(first, second):
    previous = list(range(len(second) + 1))
    for index, a in enumerate(first, 1):
        current = [index]
        for column, b in enumerate(second, 1):
            current.append(min(current[-1] + 1, previous[column] + 1, previous[column - 1] + (a != b)))
        previous = current
    return previous[-1]


def compare(baseline, candidate):
    if (baseline["split"] != "evaluation" or candidate["split"] != "evaluation" or
            baseline["manifest_sha256"] != candidate["manifest_sha256"] or
            baseline["post_ocr_corrections"] or candidate["post_ocr_corrections"] or
            baseline["psm"] != candidate["psm"] or
            baseline["designation_preserve8_psm13"] != candidate["designation_preserve8_psm13"]):
        raise ValueError("Reports must use the same frozen evaluation set and raw OCR policy")
    for field in ("backend", "languages", "normalization", "psm", "designation_ink8_psm13",
                  "designation_preserve8_psm13", "application_geometry_guards"):
        if field not in baseline or field not in candidate or baseline[field] != candidate[field]:
            raise ValueError(f"OCR policy differs: {field}")
    old = {row["id"]: row for row in baseline["results"]}
    new = {row["id"]: row for row in candidate["results"]}
    if not old or old.keys() != new.keys() or len(old) != len(baseline["results"]) or len(new) != len(candidate["results"]):
        raise ValueError("Incomplete or duplicate holdout rows")
    for key in old:
        for field in ("truth", "image_sha256", "case_id", "role", "geometry", "psm", "recognition_image_sha256"):
            if old[key][field] != new[key][field]:
                raise ValueError("Holdout truths, documents or images changed")
        for row in (old[key], new[key]):
            if row["exact"] != (row["truth"] == row["actual"]):
                raise ValueError("Report exact-match flag contradicts raw strings")
            if row["edit_distance"] != distance(row["truth"], row["actual"]):
                raise ValueError("Report character error count contradicts raw strings")
    wrong = sorted(key for key in old if old[key]["exact"] and not new[key]["exact"])
    before, after = sum(row["exact"] for row in old.values()), sum(row["exact"] for row in new.values())
    old_errors = sum(row["edit_distance"] for row in old.values())
    new_errors = sum(row["edit_distance"] for row in new.values())
    passed = not wrong and after >= before and new_errors <= old_errors
    return {"schemaVersion": 1, "holdoutRegressionPassed": passed,
            "productionPromotionReady": False, "baselineExactFields": before,
            "candidateExactFields": after, "fields": len(old),
            "sourceDocuments": len({row["case_id"] for row in old.values()}),
            "newWrongFields": wrong, "exactRegression": after < before,
            "characterErrorRegression": new_errors > old_errors,
            "baselineModels": baseline["model_sha256"], "candidateModels": candidate["model_sha256"],
            "scope": "One OCR reader on user-verified known-line crops. Full program agreement and Windows gates remain required."}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", required=True, type=Path)
    parser.add_argument("--candidate", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    if args.output.exists():
        parser.error("Refusing to overwrite a frozen gate result")
    result = compare(json.loads(args.baseline.read_text()), json.loads(args.candidate.read_text()))
    result["baselineReportSha256"] = hashlib.sha256(args.baseline.read_bytes()).hexdigest()
    result["candidateReportSha256"] = hashlib.sha256(args.candidate.read_bytes()).hexdigest()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps(result, ensure_ascii=False))
    raise SystemExit(0 if result["holdoutRegressionPassed"] else 1)


if __name__ == "__main__":
    main()
