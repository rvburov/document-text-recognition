#!/usr/bin/env python3
"""Fetch every pinned real PDF before a complete pipeline comparison (no missing inputs)."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import urllib.request


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def prepare(root: Path, output: Path, expected_count: int = 49) -> dict:
    manifest_path = root / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    documents = manifest["documents"]
    if len(documents) != expected_count:
        raise ValueError(f"Expected all {expected_count} documents, found {len(documents)}")

    def fetch(document: dict) -> dict:
        path = root / document["file"]
        expected = document["sha256"].lower()
        if not path.exists():
            path.parent.mkdir(parents=True, exist_ok=True)
            with urllib.request.urlopen(document["source"], timeout=60) as response:
                data = response.read()
            if hashlib.sha256(data).hexdigest() != expected:
                raise ValueError(f"{document['id']}: downloaded bytes do not match the pinned SHA-256")
            temporary = path.with_suffix(path.suffix + ".part")
            temporary.write_bytes(data)
            temporary.replace(path)
        actual = sha256(path)
        if actual != expected:
            raise ValueError(f"{document['id']}: local PDF differs from the frozen corpus")
        fonts: list[str] = []
        if shutil.which("pdffonts"):
            page = str(document.get("page", 0) + 1)
            result = subprocess.run(["pdffonts", "-f", page, "-l", page, str(path)],
                                    check=True, capture_output=True, text=True, timeout=30)
            for line in result.stdout.splitlines()[2:]:
                if line.strip():
                    fonts.append(re.sub(r"^[A-Z]{6}\+", "", line.split()[0]))
        return {"id": document["id"], "sourceSha256": actual,
                "producer": document.get("producer"), "embeddedPageFonts": sorted(set(fonts)),
                "fontEvidence": "pdffonts on the declared title-block page; not a claim about a particular field"
                                if shutil.which("pdffonts") else "not collected (pdffonts unavailable)"}

    # Keep network and PDF-inspection concurrency bounded while model training runs.
    with ThreadPoolExecutor(max_workers=2) as pool:
        rows = list(pool.map(fetch, documents))
    report = {"manifestSha256": sha256(manifest_path), "requiredDocuments": expected_count,
              "preparedDocuments": len(rows), "missing": [], "documents": rows}
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return report


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--corpus", type=Path, default=Path("tests/real-documents"))
    parser.add_argument("--output", type=Path, default=Path("artifacts/gost-pipeline/corpus-preparation.json"))
    parser.add_argument("--expected-count", type=int, default=49)
    args = parser.parse_args()
    result = prepare(args.corpus.resolve(), args.output.resolve(), args.expected_count)
    print(f"Prepared {result['preparedDocuments']}/{result['requiredDocuments']} pinned PDFs; no missing documents")
