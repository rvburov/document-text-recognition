#!/usr/bin/env python3
"""Import explicitly user-verified field crops. Never label from OCR or filenames."""
import argparse
from collections import Counter
import hashlib
import io
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import struct
import tempfile
import unicodedata
import zipfile
import zlib

from PIL import Image, ImageFile

SCHEMA = 1
SEED = "verified-feedback-v1"
NORMALIZER = "png-white-alpha-gray8-v1"
SPLITS = ("train", "development", "evaluation")
ROLES = ("Designation", "Name", "Type")
MAX_CROP = 32 * 1024 * 1024
MAX_FEEDBACK = 64 * 1024 * 1024
MAX_TOTAL = 2 * 1024 * 1024 * 1024
MAX_PIXELS = 40_000_000
ImageFile.LOAD_TRUNCATED_IMAGES = False


class FeedbackError(ValueError):
    pass


def sha(data):
    return hashlib.sha256(data).hexdigest()


def digest(value, name):
    if not isinstance(value, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", value):
        raise FeedbackError(f"{name}: require a complete SHA-256")
    return value.lower()


def relative(value):
    if (not isinstance(value, str) or not value or "\\" in value or ":" in value or
            value.startswith("/") or any(part in ("", ".", "..") for part in value.split("/"))):
        raise FeedbackError(f"Unsafe relative path: {value!r}")
    return PurePosixPath(value)


def no_duplicate_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise FeedbackError(f"Duplicate JSON key: {key}")
        result[key] = value
    return result


def load_json(data):
    try:
        return json.loads(data, object_pairs_hook=no_duplicate_keys)
    except (ValueError, UnicodeError) as error:
        raise FeedbackError(f"Invalid UTF-8 JSON: {error}") from error


class Input:
    def __init__(self, source):
        self.root = Path(source)
        self.zip = None
        if self.root.is_dir():
            self.root = self.root.resolve(strict=True)
        else:
            try:
                self.zip = zipfile.ZipFile(self.root)
            except (OSError, zipfile.BadZipFile) as error:
                raise FeedbackError("Input must be an audit directory or ZIP export") from error
            seen, total = set(), 0
            for item in self.zip.infolist():
                name = item.filename[:-1] if item.is_dir() else item.filename
                relative(name)
                key = unicodedata.normalize("NFC", name).casefold()
                if key in seen:
                    raise FeedbackError("Duplicate or case-colliding ZIP paths")
                seen.add(key)
                if stat.S_ISLNK(item.external_attr >> 16) or item.flag_bits & 1:
                    raise FeedbackError("ZIP symlinks and encrypted entries are forbidden")
                if item.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED):
                    raise FeedbackError("Unsupported ZIP compression")
                total += item.file_size
                if total > MAX_TOTAL or len(seen) > 100_000:
                    raise FeedbackError("ZIP exceeds import limits")

    def close(self):
        if self.zip:
            self.zip.close()

    def read(self, name, limit):
        parts = relative(name).parts
        try:
            if self.zip:
                item = self.zip.getinfo(name)
                if item.is_dir() or item.file_size > limit:
                    raise FeedbackError(f"Invalid or oversized file: {name}")
                with self.zip.open(item) as stream:
                    data = stream.read(limit + 1)  # zipfile also verifies its CRC.
            else:
                path = self.root
                for part in parts:
                    path = path / part
                    if path.is_symlink():
                        raise FeedbackError(f"Local symlink forbidden: {name}")
                if not stat.S_ISREG(path.stat().st_mode) or path.stat().st_size > limit:
                    raise FeedbackError(f"Invalid or oversized file: {name}")
                with path.open("rb") as stream:
                    data = stream.read(limit + 1)
            if len(data) > limit:
                raise FeedbackError(f"Oversized file: {name}")
            return data
        except (KeyError, OSError, zipfile.BadZipFile, RuntimeError) as error:
            raise FeedbackError(f"Cannot read verified input {name}: {error}") from error


def png(data):
    """Check every PNG chunk's CRC, decode fully, and canonicalize visible pixels."""
    if not data.startswith(b"\x89PNG\r\n\x1a\n"):
        raise FeedbackError("Crop is not PNG")
    offset, chunks, seen_idat, ended = 8, 0, False, False
    while offset < len(data):
        if len(data) - offset < 12:
            raise FeedbackError("Truncated PNG chunk")
        size = struct.unpack_from(">I", data, offset)[0]
        kind = data[offset + 4:offset + 8]
        stop = offset + 12 + size
        if stop > len(data) or not re.fullmatch(b"[A-Za-z]{4}", kind):
            raise FeedbackError("Invalid PNG chunk")
        body = data[offset + 8:offset + 8 + size]
        expected = struct.unpack_from(">I", data, offset + 8 + size)[0]
        if zlib.crc32(kind + body) & 0xffffffff != expected:
            raise FeedbackError("PNG CRC mismatch")
        if chunks == 0:
            if kind != b"IHDR" or size != 13:
                raise FeedbackError("PNG must start with IHDR")
            width, height, depth = struct.unpack_from(">IIB", body)
            if width == 0 or height == 0 or width * height > MAX_PIXELS or depth > 8:
                raise FeedbackError("Unsupported PNG dimensions or bit depth")
        elif kind == b"IHDR":
            raise FeedbackError("Duplicate PNG header")
        if kind in (b"acTL", b"fcTL", b"fdAT"):
            raise FeedbackError("Animated PNG is not a single field crop")
        seen_idat |= kind == b"IDAT"
        chunks += 1
        if chunks > 100_000:
            raise FeedbackError("Too many PNG chunks")
        offset = stop
        if kind == b"IEND":
            if size or offset != len(data):
                raise FeedbackError("Invalid PNG end or trailing bytes")
            ended = True
            break
    if not ended or not seen_idat:
        raise FeedbackError("Incomplete PNG")
    try:
        with Image.open(io.BytesIO(data)) as image:
            image.verify()
        with Image.open(io.BytesIO(data)) as image:
            image.load()
            rgba = image.convert("RGBA")
            white = Image.new("RGBA", rgba.size, (255, 255, 255, 255))
            white.alpha_composite(rgba)
            gray = white.convert("L")
            if gray.getextrema() == (255, 255):
                raise FeedbackError("Crop contains no visible ink")
            pixels = gray.tobytes()
            pixel_hash = sha(struct.pack(">II", *gray.size) + pixels)
            buffer = io.BytesIO()
            gray.save(buffer, format="PNG", compress_level=9)
            return buffer.getvalue(), pixel_hash, gray.size
    except (OSError, ValueError, Image.DecompressionBombError) as error:
        raise FeedbackError(f"Unreadable PNG: {error}") from error


def split_for(document, seed):
    bucket = int(sha((seed + "\0" + document).encode())[:16], 16) % 100
    return "train" if bucket < 80 else "development" if bucket < 90 else "evaluation"


def registry(paths, seed):
    merged = {"schemaVersion": SCHEMA, "kind": "verified-feedback-registry", "splitSeed": seed or SEED,
              "normalizer": NORMALIZER, "documents": {}, "images": {}}
    for ordinal, path in enumerate(paths):
        path = Path(path)
        if not path.is_file() or path.stat().st_size > MAX_FEEDBACK:
            raise FeedbackError("Invalid or oversized existing registry")
        data = load_json(path.read_bytes())
        if (data.get("schemaVersion") != SCHEMA or data.get("kind") != merged["kind"] or
                data.get("normalizer") != NORMALIZER or not isinstance(data.get("splitSeed"), str)):
            raise FeedbackError("Incompatible existing registry")
        if seed is None and ordinal == 0:
            merged["splitSeed"] = data["splitSeed"]
        if merged["splitSeed"] != data["splitSeed"]:
            raise FeedbackError("Existing split registry cannot be reseeded")
        for document, split in data["documents"].items():
            document = digest(document, "registry document")
            if split != split_for(document, merged["splitSeed"]):
                raise FeedbackError("Existing document partition is inconsistent")
            if document in merged["documents"] and merged["documents"][document] != split:
                raise FeedbackError("Conflicting existing document partitions")
            merged["documents"][document] = split
        for image, record in data["images"].items():
            image = digest(image, "registry pixel hash")
            digest(record["truthSha256"], "registry truth")
            digest(record["normalizedCropSha256"], "registry normalized crop")
            owner = digest(record["ownerDocumentSha256"], "registry owner")
            if owner not in merged["documents"] or record["split"] != merged["documents"][owner] or record["role"] not in ROLES:
                raise FeedbackError("Invalid existing image partition")
            for original in record["originalCropSha256"]:
                digest(original, "registry original crop")
            if image in merged["images"] and merged["images"][image] != record:
                raise FeedbackError("Conflicting existing image registry")
            merged["images"][image] = record
    originals = {}
    for image, record in merged["images"].items():
        for original in record["originalCropSha256"]:
            if original in originals and originals[original] != image:
                raise FeedbackError("Original crop assigned to different normalized images")
            originals[original] = image
    return merged


def write_json(path, value):
    Path(path).write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def import_feedback(source, output, registry_paths=(), split_seed=None):
    output = Path(output)
    if output.exists():
        raise FeedbackError("Output must be a new immutable corpus directory")
    previous = registry(registry_paths, split_seed)
    history_images = set(previous["images"])
    raw_owners = {}
    for key, record in previous["images"].items():
        for original in record["originalCropSha256"]:
            if original in raw_owners and raw_owners[original] != key:
                raise FeedbackError("Original image appears in conflicting previous partitions")
            raw_owners[original] = key
    output.parent.mkdir(parents=True, exist_ok=True)
    staging = Path(tempfile.mkdtemp(prefix=".feedback-import-", dir=output.parent))
    source_reader = None
    try:
        source_reader = Input(source)
        feedback = source_reader.read("feedback.jsonl", MAX_FEEDBACK)
        try:
            lines = feedback.decode("utf-8-sig").splitlines()
        except UnicodeError as error:
            raise FeedbackError("feedback.jsonl must be UTF-8") from error
        if len(lines) > 100_000:
            raise FeedbackError("Too many feedback rows")
        skipped, samples = Counter(), {}
        for number, line in enumerate(lines, 1):
            if not line.strip():
                continue
            row = load_json(line)
            if not isinstance(row, dict) or type(row.get("schemaVersion")) is not int or row["schemaVersion"] != SCHEMA:
                raise FeedbackError(f"Row {number}: unsupported feedback schema")
            if row.get("verified") is not True:
                skipped["unverified"] += 1
                continue
            if row.get("singleLine") is not True:
                skipped["notExplicitlySingleLine"] += 1
                continue
            truth, role = row.get("truth"), row.get("role")
            if (role not in ROLES or not isinstance(truth, str) or not truth.strip() or len(truth) > 4096 or truth != truth.strip() or
                    any(unicodedata.category(c) in ("Cc", "Cf", "Cs") or c in "\u2028\u2029" for c in truth)):
                raise FeedbackError(f"Row {number}: invalid verified single-line truth or role")
            document = digest(row.get("sourceDocumentSha256"), "source document")
            crop = row.get("crop")
            if not isinstance(crop, dict):
                raise FeedbackError(f"Row {number}: verified feedback needs an opted-in crop")
            name = str(relative(crop.get("file")))
            if not name.startswith("crops/") or not name.lower().endswith(".png"):
                raise FeedbackError("Verified crop must be a relative crops/*.png file")
            original = digest(crop.get("sha256"), "original crop")
            data = source_reader.read(name, MAX_CROP)
            if sha(data) != original:
                raise FeedbackError(f"Row {number}: full crop SHA-256 mismatch")
            canonical, pixel_hash, size = png(data)
            if original in raw_owners and raw_owners[original] != pixel_hash:
                raise FeedbackError("Normalization changed for a registered original crop")
            split = split_for(document, previous["splitSeed"])
            if document in previous["documents"] and previous["documents"][document] != split:
                raise FeedbackError("Document split changed")
            previous["documents"][document] = split
            truth_hash = sha(truth.encode("utf-8"))
            known = previous["images"].get(pixel_hash)
            if known and known["truthSha256"] != truth_hash:
                raise FeedbackError("Conflicting verified truth for the same visible image")
            if pixel_hash in history_images:
                skipped["alreadyRegisteredImage"] += 1
                continue
            sample = samples.get(pixel_hash)
            if sample:
                if sample["truth"] != truth:
                    raise FeedbackError("Conflicting verified truth for the same visible image")
                skipped["duplicateImage"] += 1
                sample["originals"].add(original)
                sample["owners"].append((document, role))
                continue
            payload = staging / (pixel_hash + ".png")
            payload.write_bytes(canonical)
            samples[pixel_hash] = {"truth": truth, "originals": {original}, "owners": [(document, role)],
                                   "cropSha256": sha(canonical), "size": size, "payload": payload}
        entries, grouped = [], {split: [] for split in SPLITS}
        for pixel_hash, sample in sorted(samples.items()):
            document, role = min(sample["owners"])
            split = previous["documents"][document]
            directory = staging / split
            directory.mkdir(exist_ok=True)
            image = directory / (pixel_hash + ".png")
            sample["payload"].rename(image)
            gt = image.with_suffix(".gt.txt")
            gt.write_text(sample["truth"] + "\n", encoding="utf-8")
            record = {"Id": pixel_hash, "CaseId": document, "File": image.name, "Role": role,
                      "Dpi": 300, "Renderer": "user-verified-field-crop", "CropSha256": sample["cropSha256"],
                      "GroundTruthSha256": sha(gt.read_bytes()), "SourceDocumentSha256": document,
                      "OriginalCropSha256": sorted(sample["originals"]), "PixelSha256": pixel_hash,
                      "Verified": True, "SingleLine": True}
            grouped[split].append(record)
            entries.append({"split": split, **record})
            previous["images"][pixel_hash] = {"truthSha256": sha(sample["truth"].encode()),
                "ownerDocumentSha256": document, "split": split, "role": role,
                "normalizedCropSha256": sample["cropSha256"],
                "originalCropSha256": sorted(sample["originals"])}
        for split in SPLITS:
            (staging / split).mkdir(exist_ok=True)
            write_json(staging / split / "lines.json", {"Renderer": "user-verified-field-crop", "Lines": grouped[split]})
        write_json(staging / "registry.json", previous)
        manifest = {"schemaVersion": SCHEMA, "kind": "verified-user-feedback-corpus",
            "feedbackSha256": sha(feedback), "registrySha256": sha((staging / "registry.json").read_bytes()),
            "splitSeed": previous["splitSeed"], "normalizer": NORMALIZER,
            "counts": {key: len(value) for key, value in grouped.items()}, "skipped": dict(skipped),
            "trainingDataReady": all(grouped.values()), "productionPromotionReady": False,
            "holdoutPolicy": "Document SHA groups and original/normalized image separation; repeated text across documents allowed",
            "labels": "Explicit human verification only; exact script, case and ё preserved; no OCR/filename labels",
            "dpiPolicy": "300 for the exported field-crop training interface; no physical scan DPI inferred",
            "inputRegistries": [{"file": str(path), "sha256": sha(Path(path).read_bytes())} for path in registry_paths],
            "samples": entries}
        write_json(staging / "manifest.json", manifest)
        check_corpus(staging)
        os.rename(staging, output)
        return manifest
    except Exception:
        shutil.rmtree(staging, ignore_errors=True)
        raise
    finally:
        if source_reader:
            source_reader.close()


def check_corpus(corpus, require_ready=False, verify_splits=SPLITS):
    root = Path(corpus)
    for name in ("manifest.json", "registry.json"):
        path = root / name
        if path.is_symlink() or not path.is_file() or path.stat().st_size > MAX_FEEDBACK:
            raise FeedbackError("Invalid frozen metadata file")
    manifest = load_json((root / "manifest.json").read_bytes())
    if manifest.get("schemaVersion") != SCHEMA or manifest.get("kind") != "verified-user-feedback-corpus":
        raise FeedbackError("Not a verified feedback corpus")
    if sha((root / "registry.json").read_bytes()) != manifest["registrySha256"]:
        raise FeedbackError("Frozen split registry changed")
    ledger = registry([root / "registry.json"], manifest["splitSeed"])
    for split in SPLITS:
        directory = root / split
        if directory.is_symlink() or not directory.is_dir():
            raise FeedbackError("Invalid corpus split directory")
        for path in directory.iterdir():
            limit = MAX_CROP if path.suffix == ".png" else MAX_FEEDBACK if path.name == "lines.json" else 1024 * 1024
            if path.is_symlink() or not path.is_file() or path.stat().st_size > limit:
                raise FeedbackError("Invalid frozen corpus file")
    seen, counts = set(), Counter()
    for entry in manifest["samples"]:
        split = entry["split"]
        if split not in SPLITS or entry["Verified"] is not True or entry["SingleLine"] is not True:
            raise FeedbackError("Invalid corpus row")
        if (entry["File"] != entry["PixelSha256"] + ".png" or entry["Id"] != entry["PixelSha256"] or
                entry["CaseId"] != entry["SourceDocumentSha256"]):
            raise FeedbackError("Corpus file or case identity changed")
        record = ledger["images"].get(entry["PixelSha256"])
        if (not record or record["ownerDocumentSha256"] != entry["SourceDocumentSha256"] or record["split"] != split or
                record["role"] != entry["Role"] or record["normalizedCropSha256"] != entry["CropSha256"] or
                record["originalCropSha256"] != entry["OriginalCropSha256"]):
            raise FeedbackError("Corpus image/document partition changed")
        if entry["PixelSha256"] in seen:
            raise FeedbackError("Duplicate normalized image across partitions")
        seen.add(entry["PixelSha256"])
        counts[split] += 1
        if split not in verify_splits:
            continue  # Trainer can validate partitions without opening evaluation truths.
        image = root / split / str(relative(entry["File"]))
        data = image.read_bytes()
        if sha(data) != entry["CropSha256"]:
            raise FeedbackError("Frozen normalized crop changed")
        _, pixels, _ = png(data)
        if pixels != entry["PixelSha256"]:
            raise FeedbackError("Duplicate or changed normalized image across partitions")
        gt = image.with_suffix(".gt.txt").read_bytes()
        if sha(gt) != entry["GroundTruthSha256"] or sha(gt[:-1]) != record["truthSha256"] or not gt.endswith(b"\n"):
            raise FeedbackError("Frozen verified ground truth changed")
    actual = {split: counts[split] for split in SPLITS}
    if actual != manifest["counts"] or manifest["trainingDataReady"] != all(actual.values()):
        raise FeedbackError("Corpus readiness/counts changed")
    for split in SPLITS:
        directory = root / split
        expected_files = {"lines.json"}
        for row in manifest["samples"]:
            if row["split"] == split:
                expected_files.update((row["File"], Path(row["File"]).with_suffix(".gt.txt").name))
        if directory.is_symlink() or not directory.is_dir():
            raise FeedbackError("Invalid corpus split directory")
        actual_files = set()
        for path in directory.iterdir():
            if path.is_symlink() or not path.is_file():
                raise FeedbackError("Symlinks or unregistered directories in frozen corpus")
            actual_files.add(path.name)
        if actual_files != expected_files:
            raise FeedbackError("Unregistered files in frozen corpus; no pseudo-label supplements are allowed")
        saved = load_json((root / split / "lines.json").read_bytes())["Lines"]
        expected = [{key: value for key, value in row.items() if key != "split"}
                    for row in manifest["samples"] if row["split"] == split]
        if saved != expected:
            raise FeedbackError("Training metadata differs from frozen corpus")
    if require_ready and not manifest["trainingDataReady"]:
        raise FeedbackError("Data not ready: need verified distinct-document crops in train/development/evaluation")
    return manifest


def merge_corpora(corpora, output):
    """Accumulate already verified snapshots without relabelling or moving groups."""
    output = Path(output)
    if output.exists():
        raise FeedbackError("Merge output must be a new immutable directory")
    roots = sorted({Path(path).resolve(strict=True) for path in corpora}, key=str)
    if not roots:
        raise FeedbackError("At least one verified corpus is required")
    if any(output.resolve() == root or root in output.resolve().parents for root in roots):
        raise FeedbackError("Merge output must be outside immutable source corpora")
    manifests = [(root, check_corpus(root)) for root in roots]
    ledger = registry([root / "registry.json" for root in roots], None)
    output.parent.mkdir(parents=True, exist_ok=True)
    staging = Path(tempfile.mkdtemp(prefix=".feedback-merge-", dir=output.parent))
    try:
        seen, entries, grouped, duplicates = set(), [], {key: [] for key in SPLITS}, 0
        for root, manifest in manifests:
            for entry in manifest["samples"]:
                key, split = entry["PixelSha256"], entry["split"]
                if key in seen:
                    duplicates += 1
                    continue
                seen.add(key)
                directory = staging / split
                directory.mkdir(exist_ok=True)
                image = directory / entry["File"]
                shutil.copyfile(root / split / entry["File"], image)
                shutil.copyfile((root / split / entry["File"]).with_suffix(".gt.txt"), image.with_suffix(".gt.txt"))
                copied = {name: value for name, value in entry.items() if name != "split"}
                grouped[split].append(copied)
                entries.append({"split": split, **copied})
        for split in SPLITS:
            (staging / split).mkdir(exist_ok=True)
            write_json(staging / split / "lines.json", {"Renderer": "user-verified-field-crop", "Lines": grouped[split]})
        write_json(staging / "registry.json", ledger)
        manifest = {"schemaVersion": SCHEMA, "kind": "verified-user-feedback-corpus",
            "registrySha256": sha((staging / "registry.json").read_bytes()),
            "splitSeed": ledger["splitSeed"], "normalizer": NORMALIZER,
            "counts": {key: len(rows) for key, rows in grouped.items()},
            "skipped": {"duplicateMergedImage": duplicates},
            "trainingDataReady": all(grouped.values()), "productionPromotionReady": False,
            "holdoutPolicy": "Document SHA groups and original/normalized image separation; repeated text across documents allowed",
            "labels": "Merged already verified snapshots only; labels copied byte-for-byte",
            "sourceCorpora": [{"directory": str(root), "manifestSha256": sha((root / "manifest.json").read_bytes())}
                              for root, _ in manifests], "samples": entries}
        write_json(staging / "manifest.json", manifest)
        check_corpus(staging)
        os.rename(staging, output)
        return manifest
    except Exception:
        shutil.rmtree(staging, ignore_errors=True)
        raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    ingest = sub.add_parser("import")
    ingest.add_argument("--input", required=True, type=Path)
    ingest.add_argument("--output", required=True, type=Path)
    ingest.add_argument("--registry", action="append", type=Path, default=[])
    ingest.add_argument("--split-seed")
    verify = sub.add_parser("check")
    verify.add_argument("--corpus", required=True, type=Path)
    verify.add_argument("--require-ready", action="store_true")
    merge = sub.add_parser("merge")
    merge.add_argument("--corpus", action="append", required=True, type=Path)
    merge.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    try:
        if args.command == "import":
            result = import_feedback(args.input, args.output, args.registry, args.split_seed)
        elif args.command == "merge":
            result = merge_corpora(args.corpus, args.output)
        else:
            result = check_corpus(args.corpus, args.require_ready)
        print(json.dumps({key: result[key] for key in ["counts", "trainingDataReady", "productionPromotionReady"]}))
    except (FeedbackError, OSError, KeyError, TypeError) as error:
        parser.exit(2, f"Feedback import rejected: {error}\n")


if __name__ == "__main__":
    main()
