"""Extract the pinned original paper pages for the optional GOST evaluation."""

import argparse
import hashlib
import io
import json
from pathlib import Path
from urllib.request import urlopen

from pypdf import PdfReader, PdfWriter


MANIFEST = Path(__file__).with_name("manifest.json")
MAX_SOURCE_BYTES = 20_000_000


def digest(data):
    return hashlib.sha256(data).hexdigest()


def prepare(destination, source_file):
    manifest_bytes = MANIFEST.read_bytes()
    documents = json.loads(manifest_bytes)["documents"]
    source_url = documents[0]["originalSource"]
    source_sha = documents[0]["originalSha256"]
    if any((page["originalSource"], page["originalSha256"]) != (source_url, source_sha)
           for page in documents):
        raise ValueError("The manifest must refer to a single pinned archive PDF.")

    if source_file:
        original = source_file.read_bytes()
    else:
        with urlopen(source_url, timeout=60) as response:
            original = response.read(MAX_SOURCE_BYTES + 1)
    if len(original) > MAX_SOURCE_BYTES or digest(original) != source_sha:
        raise ValueError("The archive PDF exceeds its size limit or differs from its SHA-256.")

    reader = PdfReader(io.BytesIO(original))
    extracted = {}
    for entry in documents:
        filename = entry["file"]
        if Path(filename).name != filename:
            raise ValueError(f"Invalid PDF filename: {filename}")
        page = reader.pages[entry["originalPage"] - 1]
        writer = PdfWriter()
        writer.add_page(page)
        buffer = io.BytesIO()
        writer.write(buffer)
        data = buffer.getvalue()
        if digest(data) != entry["sha256"]:
            raise ValueError(f"{filename} SHA-256 differs. Use pypdf 6.21.4.")
        extracted[filename] = data

    destination.mkdir(parents=True, exist_ok=True)
    for filename, data in extracted.items():
        (destination / filename).write_bytes(data)
    (destination / "manifest.json").write_bytes(manifest_bytes)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("out", type=Path)
    parser.add_argument("--source-file", type=Path)
    arguments = parser.parse_args()
    prepare(arguments.out, arguments.source_file)
