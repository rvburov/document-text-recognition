#!/usr/bin/env python3
"""Compare completed exact-Unicode reports on the sealed GOST holdout."""
import argparse
from collections import Counter
import ctypes
import ctypes.util
import hashlib
import json
from pathlib import Path
import re
import statistics

HERE = Path(__file__).resolve().parent
V3_SHA = "c92b7c889f0bd4fb07ca90148c011be7a1865be2b8bba036fa1a86d875a5add0"


def load(path):
    return json.loads(path.read_bytes())


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def align(truth, actual):
    """Edit alignment with deterministic tie-breaking for character confusion counts."""
    matrix = [[0] * (len(actual) + 1) for _ in range(len(truth) + 1)]
    for i in range(len(truth) + 1):
        matrix[i][0] = i
    for j in range(len(actual) + 1):
        matrix[0][j] = j
    for i, expected in enumerate(truth, 1):
        for j, observed in enumerate(actual, 1):
            matrix[i][j] = min(matrix[i - 1][j] + 1, matrix[i][j - 1] + 1,
                               matrix[i - 1][j - 1] + (expected != observed))
    edits = []
    i, j = len(truth), len(actual)
    while i or j:
        if i and j and matrix[i][j] == matrix[i - 1][j - 1] + (truth[i - 1] != actual[j - 1]):
            edits.append((truth[i - 1], actual[j - 1]))
            i -= 1
            j -= 1
        elif i and matrix[i][j] == matrix[i - 1][j] + 1:
            edits.append((truth[i - 1], ""))
            i -= 1
        else:
            edits.append(("", actual[j - 1]))
            j -= 1
    return edits


def measure(records):
    errors = sum(r["edit_distance"] for r in records)
    total = sum(r["truth_characters"] for r in records)
    return {
        "images": len(records),
        "unique_texts": len({r["case_id"] for r in records}),
        "exact": sum(r["exact"] for r in records),
        "character_errors": errors, "truth_characters": total, "cer": errors / total,
        "median_ms": statistics.median(r["elapsed_ms"] for r in records),
    }


def tally(records):
    changes = Counter(change for r in records for change in align(r["truth"], r["actual"])
                      if change[0] != change[1])
    return [{"expected": lhs, "read": rhs, "count": count}
            for (lhs, rhs), count in sorted(changes.items(), key=lambda c: (-c[1], c[0]))]


def validate_report(path, digest, fixtures, expected_model):
    report = load(path)
    policy = (report["split"], report["backend"], report["languages"], report["psm"],
              report["designation_preserve8_psm13"], report["post_ocr_corrections"])
    if policy != ("evaluation", "capi", "rus_gost+eng", 6, True, False):
        raise ValueError(f"Unexpected evaluation policy in {path}")
    if report["manifest_sha256"] != digest:
        raise ValueError(f"Evaluation did not use the sealed input: {path}")
    if report["model_sha256"]["rus_gost"] != expected_model:
        raise ValueError(f"Model hash differs from selected weights: {path}")
    rows = {r["id"]: r for r in report["results"]}
    if len(rows) != len(report["results"]) or rows.keys() != fixtures.keys():
        raise ValueError(f"Evaluation row set differs from the sealed input: {path}")
    for key, r in rows.items():
        item = fixtures[key]
        if r["image_sha256"] != item["CropSha256"] or r["case_id"] != item["CaseId"]:
            raise ValueError(f"Recognition evaluated the wrong image: {key}")
    return report, rows


def norm(text):
    return " ".join(text.lower().replace("ё", "е").split())


def corpus_overlap(path, truths):
    """Check complete texts and Russian words without exposing the holdout for training."""
    gold = {norm(text) for text in truths}
    gold_words = {word for text in gold for word in re.findall("[а-я]+", text)}
    report = {}
    for split in ("train", "development"):
        files = sorted((path / split).rglob("*.gt.txt"))
        if not files:
            raise ValueError(f"No truth files in {path / split}")
        texts = {norm(file.read_text(encoding="utf-8")) for file in files}
        accepted = {word for text in texts for word in re.findall("[а-я]+", text)}
        word_overlap = sorted(gold_words & accepted)
        report[split] = {
            "label_files": len(files),
            "exact_normalized_text_overlap": sorted(texts & gold),
            "normalized_russian_word_overlap": word_overlap,
            "normalized_content_word_overlap": [word for word in word_overlap if len(word) >= 3],
        }
        if report[split]["exact_normalized_text_overlap"]:
            raise ValueError(f"Training or development contains an independent holdout answer: {split}")
    return report


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--corpus", type=Path, required=True)
    p.add_argument("--training-corpus", type=Path, required=True)
    p.add_argument("--baseline", type=Path, required=True)
    p.add_argument("--candidate", type=Path, required=True)
    p.add_argument("--selected-model-sha256", required=True)
    p.add_argument("--selection", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    args = p.parse_args()
    if args.output.exists():
        raise ValueError(f"Refusing to overwrite recorded results: {args.output}")
    selected_model = args.selected_model_sha256.lower()
    if selected_model == V3_SHA:
        raise ValueError("Candidate weights must differ from V3")
    if load(args.selection)["selected_model_sha256"].lower() != selected_model:
        raise ValueError("Candidate hash does not match the frozen development selection")
    metadata_path = args.corpus / "evaluation/lines.json"
    seal = load(HERE / "seal.json")
    if (sha(metadata_path) != seal["manifest_sha256"]
            or sha(HERE / "truths.json") != seal["truths_sha256"]
            or sha(HERE / "render.py") != seal["renderer_script_sha256"]):
        raise ValueError("This comparison requires the pinned rendering and truths")
    metadata = load(metadata_path)
    fixtures = {r["Id"]: r for r in metadata["Lines"]}
    baseline, old = validate_report(args.baseline, seal["manifest_sha256"], fixtures, V3_SHA)
    candidate, new = validate_report(args.candidate, seal["manifest_sha256"], fixtures, selected_model)
    if baseline["model_sha256"]["eng"] != candidate["model_sha256"]["eng"]:
        raise ValueError("Both evaluators must use the same English model")
    for key in fixtures:
        gt_path = args.corpus / "evaluation" / (key + ".gt.txt")
        truth = " ".join(gt_path.read_text(encoding="utf-8").split())
        if sha(gt_path) != fixtures[key]["GroundTruthSha256"] or old[key]["truth"] != truth or new[key]["truth"] != truth:
            raise ValueError(f"Ground truth does not match the pinned file: {key}")
    truth_data = load(HERE / "truths.json")
    overlap = corpus_overlap(args.training_corpus, [
        text for group in ("designations", "names", "multiline_names") for text in truth_data[group]
    ])

    def group(keys):
        prior = [old[key] for key in keys]
        trial = [new[key] for key in keys]
        return {
            "v3": measure(prior), "candidate": measure(trial),
            "gains": sum(b["exact"] and not a["exact"] for a, b in zip(prior, trial)),
            "regressions": sum(a["exact"] and not b["exact"] for a, b in zip(prior, trial)),
        }

    modern = [key for key, f in fixtures.items() if not f["UnseenFont"]]
    historical = [key for key, f in fixtures.items() if f["UnseenFont"]]
    fonts = sorted({f["Font"] for f in fixtures.values()})
    conditions = sorted({f["Condition"] for f in fixtures.values()})
    groups = {}
    for font in fonts:
        for condition in conditions:
            keys = [key for key, item in fixtures.items()
                    if item["Font"] == font and item["Condition"] == condition]
            groups[f"{font}/{condition}"] = {
                **group(keys), "v3_confusions": tally([old[k] for k in keys]),
                "candidate_confusions": tally([new[k] for k in keys]),
            }
    tess_version = ctypes.CDLL(ctypes.util.find_library("tesseract")).TessVersion
    tess_version.restype = ctypes.c_char_p
    report = {
        "scope": "Standalone Tesseract on fixed PDF-rendered field crops. One frozen candidate; repeated style/quality variants share 72 authored texts.",
        "selection_sha256": sha(args.selection),
        "manifest_sha256": seal["manifest_sha256"],
        "truths_sha256": seal["truths_sha256"],
        "report_sha256": {"v3": sha(args.baseline), "candidate": sha(args.candidate)},
        "model_sha256": {"v3": baseline["model_sha256"], "candidate": candidate["model_sha256"]},
        "renderer": metadata["Renderer"],
        "tesseract": tess_version().decode("ascii"),
        "training_overlap": overlap,
        "modern_type_a_b": group(modern),
        "unseen_historical_font": group(historical),
        "by_font_and_condition": groups,
        "by_modern_role": {
            role: group([k for k in modern if wanted(fixtures[k])])
            for role, wanted in (
                ("designation", lambda f: f["Role"] == "Designation"),
                ("single_line_name", lambda f: f["Role"] == "Name" and f["FieldLines"] == 1),
                ("multiline_name", lambda f: f["Role"] == "Name" and f["FieldLines"] > 1),
            )
        },
        "readings": [
            {
                "id": key, "truth": old[key]["truth"], "font": fixtures[key]["Font"],
                "condition": fixtures[key]["Condition"], "role": fixtures[key]["Role"],
                "exact": {"v3": old[key]["exact"], "candidate": new[key]["exact"]},
                "v3": old[key]["actual"], "candidate": new[key]["actual"],
                "line_confidence": {
                    "v3": old[key]["min_line_confidence"], "candidate": new[key]["min_line_confidence"],
                },
            }
            for key in fixtures
        ],
    }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({key: report[key] for key in ("modern_type_a_b", "unseen_historical_font", "by_modern_role")},
                     ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
