#!/usr/bin/env python3
"""Freeze all PDF inputs, run model profiles in isolated processes, report paired quality gates."""
from __future__ import annotations

import argparse
from collections import Counter
import json
import os
from pathlib import Path
import subprocess
import sys
import time

from prepare_pipeline_corpus import prepare, sha256

SHIPPED_SHA = "c92b7c889f0bd4fb07ca90148c011be7a1865be2b8bba036fa1a86d875a5add0"
TEST_FILTER = "FullyQualifiedName~GostPipelineEvaluationTests.Frozen_model_reads_the_complete_real_document_corpus"
PINNED_INPUT_FIELDS = ("partition", "sourceSha256", "inputSha256", "templateSha256", "regionsSha256",
                       "expected", "expectedFileName", "fontFamily", "embeddedPageFonts")


def case_key(row: dict) -> str:
    return "/".join(row[k] for k in ("corpus", "document", "variant"))


def counts(rows: list[dict]) -> dict:
    read = Counter(r["readOutcome"] for r in rows)
    rename = Counter(r["renameOutcome"] for r in rows)
    return {"read": len(rows), "exact": read["Exact"], "refused": read["Refused"], "wrong": read["Wrong"],
            "renamedExactly": rename["Exact"], "renameWrong": rename["Wrong"]}


def compare(shipped: dict, candidate: dict, expected_sha: str, required_partitions: list[str]) -> dict:
    errors: list[str] = []
    base = {case_key(r): r for r in shipped["results"]}
    other = {case_key(r): r for r in candidate["results"]}
    if len(base) != len(shipped["results"]) or len(other) != len(candidate["results"]):
        errors.append("Duplicate corpus/document/variant key")
    if set(base) != set(other):
        errors.append("Candidate and shipped case sets differ (missing inputs cannot be excluded)")
    if shipped["missing"] or candidate["missing"]:
        errors.append("At least one required document is missing")
    if shipped["selectedModelSha256"].lower() != SHIPPED_SHA:
        errors.append("The shipped baseline is not the pinned V3 model")
    if candidate["selectedModelSha256"].lower() != expected_sha.lower():
        errors.append("Candidate checksum differs from the model frozen before either run")
    if shipped["coreAssemblySha256"] != candidate["coreAssemblySha256"]:
        errors.append("Core assembly changed between model configurations")
    expected_flags = shipped["flags"] | {"useThirdOpinion": candidate["configuration"] == "candidate-third-opinion"}
    if candidate["flags"] != expected_flags:
        errors.append("A nondeclared runtime flag changed between configurations")
    if shipped["corpora"] != candidate["corpora"]:
        errors.append("Corpus manifests changed between model configurations")
    for label, report in (("shipped", shipped), ("candidate", candidate)):
        if any(r["readOutcome"] not in ("Exact", "Refused", "Wrong") or r["renameOutcome"] not in ("Exact", "Refused", "Wrong")
               for r in report["results"]):
            errors.append(f"{label}: invalid outcome label")
        if report["counts"] != counts(report["results"]):
            errors.append(f"{label}: reported counts disagree with actual rows")
        required = sum(c["documents"] * 3 for c in report["corpora"])
        if len(report["results"]) != required:
            errors.append(f"{label}: corpus is incomplete ({len(report['results'])}/{required})")
    for key in sorted(set(base) & set(other)):
        for field in PINNED_INPUT_FIELDS:
            if base[key][field] != other[key][field]:
                errors.append(f"{key}: frozen {field} differs")
    regression_cases = [key for key in sorted(set(base) & set(other))
                        if base[key]["readOutcome"] == "Exact" and other[key]["readOutcome"] != "Exact"]
    rename_regressions = [key for key in sorted(set(base) & set(other))
                          if base[key]["renameOutcome"] == "Exact" and other[key]["renameOutcome"] != "Exact"]
    improved = [key for key in sorted(set(base) & set(other))
                if base[key]["readOutcome"] != "Exact" and other[key]["readOutcome"] == "Exact"]
    absent = [p for p in required_partitions if not any(r["partition"] == p for r in other.values())]
    safety = counts(list(other.values()))["wrong"] == counts(list(other.values()))["renameWrong"] == 0
    quality = safety and not regression_cases and not rename_regressions and not candidate["failures"] and not absent
    by_variant: dict[str, dict] = {}
    for variant in sorted({r["variant"] for r in base.values()}):
        by_variant[variant] = {"shipped": counts([r for r in base.values() if r["variant"] == variant]),
                               "candidate": counts([r for r in other.values() if r["variant"] == variant])}
    fields = {}
    for role in ("designation", "name", "type"):
        def field_counts(rows: list[dict]) -> dict:
            positives = [r for r in rows if r["mustRefuse"] is None]
            return {"eligible": len(positives), "acceptedCorrect": sum(r["actual"] is not None and
                    r["actual"][role] == r["expected"][role] for r in positives),
                    "acceptedWrong": sum(r["actual"] is not None and r["actual"][role] != r["expected"][role]
                                         for r in positives), "refused": sum(r["actual"] is None for r in positives)}
        fields[role] = {"shipped": field_counts(list(base.values())), "candidate": field_counts(list(other.values()))}
    return {"configuration": candidate["configuration"], "dataIntegrityPassed": not errors,
            "candidateGatePassed": not errors and quality, "safetyPassed": safety,
            "errors": errors, "lostExactCases": regression_cases, "lostExactRenames": rename_regressions,
            "improvedCases": improved, "missingRequiredPartitions": absent,
            "shipped": counts(list(base.values())), "candidate": counts(list(other.values())),
            "byVariant": by_variant, "finalAcceptedFieldAccuracy": fields,
            "shippedMeasurementFailures": shipped["failures"],
            "candidateMeasurementFailures": candidate["failures"], "coverage": candidate["coverage"],
            "note": "Quality failure is retained in research reports; it never authorizes replacing the packaged model."}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--candidate-tessdata", type=Path, required=True)
    parser.add_argument("--candidate-sha256", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--preparation-report", type=Path)
    parser.add_argument("--extra-corpus", type=Path, action="append", default=[])
    parser.add_argument("--include-third-opinion", action="store_true")
    parser.add_argument("--require-partition", action="append", default=[])
    parser.add_argument("--no-build", action="store_true")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--resume-shipped", action="store_true", help="Reuse an already complete shipped report and its exact frozen PDF inputs in this output directory")
    parser.add_argument("--enforce", action="store_true", help="Exit nonzero on a candidate quality failure, in addition to data-integrity failures")
    args = parser.parse_args()
    repo = Path(__file__).resolve().parents[3]
    if not (repo / "global.json").is_file() or not (repo / "tests/Core.Tests/Core.Tests.csproj").is_file():
        raise RuntimeError(f"Repository root markers are missing: {repo}")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    candidate_dir = args.candidate_tessdata.resolve()
    candidate = candidate_dir / "rus_gost.traineddata"
    expected_sha = args.candidate_sha256.lower()
    if len(expected_sha) != 64 or any(c not in "0123456789abcdef" for c in expected_sha) or sha256(candidate) != expected_sha:
        parser.error("Candidate file must match its upfront SHA-256 pin")
    if not (candidate_dir / "eng.traineddata").is_file():
        parser.error("Candidate tessdata must also contain the unchanged packaged eng.traineddata")
    for extra in args.extra_corpus:
        if not (extra / "manifest.json").is_file():
            parser.error(f"Extra corpus manifest is missing: {extra}")
    # Fetch/pin every baseline PDF before evaluating any model. Font evidence can be
    # supplied from Linux when pdffonts is unavailable on the Windows runner.
    prepared = output / "corpus-preparation.json"
    prepare(repo / "tests/real-documents", prepared)
    frozen_fonts = repo / "tests/Core.Tests/RealDocuments/frozen-page-fonts.json"
    fonts = (args.preparation_report or (frozen_fonts if frozen_fonts.is_file() else prepared)).resolve()
    configurations = ["shipped", "candidate"] + (["candidate-third-opinion"] if args.include_third_opinion else [])
    frozen = {"candidateSha256": expected_sha, "candidateEnglishSha256": sha256(candidate_dir / "eng.traineddata"),
              "configurations": configurations, "extraManifests": {str(p.resolve()): sha256(p / "manifest.json") for p in args.extra_corpus},
              "fontEvidenceSha256": sha256(fonts), "reusedFrozenShippedBaseline": args.resume_shipped,
              "createdUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
    (output / "frozen-run-plan.json").write_text(json.dumps(frozen, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    env = os.environ.copy()
    for name in ("DTR_TEST_SAMPLES_OUTPUT", "DTR_REAL_DOCS_ONLY", "DTR_REAL_DOCS_DIR"):
        env.pop(name, None)
    env.update({"DTR_REAL_DOCS_FETCH": "1", "DTR_GOST_PIPELINE_EXTRA_CORPORA_JSON": json.dumps([str(p.resolve()) for p in args.extra_corpus]),
                "DTR_GOST_CANDIDATE_TESSDATA_DIR": str(candidate_dir), "DTR_GOST_CANDIDATE_SHA256": expected_sha,
                "DTR_GOST_PIPELINE_FONT_MANIFEST": str(fonts), "DTR_GOST_PIPELINE_INPUTS_DIR": str(output / "frozen-inputs"),
                "OMP_THREAD_LIMIT": "1", "OMP_NUM_THREADS": "1", "OPENBLAS_NUM_THREADS": "1", "DOTNET_PROCESSOR_COUNT": "2"})
    if not args.no_build:
        subprocess.run([args.dotnet, "build", "tests/Core.Tests", "-c", "Release"], cwd=repo, env=env, check=True)
    statuses = {}
    if args.resume_shipped:
        if not (output / "shipped/pipeline-report.json").is_file() or not (output / "frozen-inputs/frozen-inputs.json").is_file():
            raise RuntimeError("--resume-shipped requires a complete shipped report and frozen input manifest")
        statuses["shipped"] = "reused-frozen-baseline"
    runs = [c for c in ["prepare", *configurations] if not args.resume_shipped or c not in ("prepare", "shipped")]
    for config in runs:
        profile = output / config
        profile.mkdir(parents=True, exist_ok=True)
        (profile / "pipeline-report.json").unlink(missing_ok=True)
        process_env = env | {"DTR_GOST_PIPELINE_CONFIG": config, "DTR_GOST_PIPELINE_OUTPUT": str(profile)}
        print(f"Starting isolated full-PDF profile: {config}", flush=True)
        with (profile / "test.log").open("wb") as log:
            result = subprocess.run([args.dotnet, "test", "tests/Core.Tests", "-c", "Release", "--no-build",
                                     "--filter", TEST_FILTER, "--logger", "trx;LogFileName=pipeline.trx",
                                     "--results-directory", str(profile / "trx")], cwd=repo, env=process_env,
                                    stdout=log, stderr=subprocess.STDOUT)
        statuses[config] = result.returncode
        if config == "prepare":
            if result.returncode != 0 or not (output / "frozen-inputs/frozen-inputs.json").is_file():
                raise RuntimeError(f"Input preparation failed; inspect {profile / 'test.log'}")
            continue
        report_path = profile / "pipeline-report.json"
        if not report_path.is_file():
            raise RuntimeError(f"Incomplete {config} measurement; inspect {profile / 'test.log'}")
        report = json.loads(report_path.read_text(encoding="utf-8-sig"))
        if result.returncode and not report.get("failures"):
            raise RuntimeError(f"Unexpected {config} process failure after writing a report")
        if sha256(candidate) != expected_sha:
            raise RuntimeError("Candidate changed after a measurement")
        print(f"Completed {config}: {report['counts']}", flush=True)
    shipped = json.loads((output / "shipped/pipeline-report.json").read_text(encoding="utf-8-sig"))
    comparisons = [compare(shipped, json.loads((output / config / "pipeline-report.json").read_text(encoding="utf-8-sig")),
                           expected_sha, args.require_partition) for config in configurations if config != "shipped"]
    integrity = all(c["dataIntegrityPassed"] for c in comparisons)
    report = {"schemaVersion": 1, "frozenPlan": frozen, "processExitCodes": statuses,
              "dataIntegrityPassed": integrity, "comparisons": comparisons,
              "scope": "Known 49-document regression corpus plus all explicitly supplied supplemental manifests; generated rasters are not real paper scans. Each profile runs in a separate process on identical frozen PDF bytes and saved regions."}
    (output / "comparison.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"dataIntegrityPassed": integrity, "gates": {c['configuration']: c['candidateGatePassed'] for c in comparisons}}), flush=True)
    return 0 if integrity and (not args.enforce or all(c["candidateGatePassed"] for c in comparisons)) else 1


if __name__ == "__main__":
    sys.exit(main())
