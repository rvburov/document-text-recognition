#!/usr/bin/env python3
"""Freeze authored GOST A/B line truths, then index actual application-rendered crops.

This tool never opens the independent blind truths or uses OCR to make labels. The
dictionary supplies word stems for synthetic research examples, not an OCR lexicon.
"""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import random
import re
import unicodedata
from urllib.request import urlopen

LOWER = "абвгдеёжзийклмнопрстуфхцчшщъыьэюя"
UPPER = LOWER.upper()
ROOT = Path(__file__).resolve().parents[2]
WORD_COMMIT = "30dd499a102c930b6386d9b0b44ed13e9d4cf8d2"
WORD_FILES = {
    "ru_RU.dic": "f6047416a0204adbecf3a451b874ec8a97ee37e2cbc714466ef04d8dbcc0d6fc",
    "README_ru_RU.txt": "262af2f6ad70a61e5ee1332ff44fa8ee50edca819cf33207d8ad6ba6a0c9be52",
}
ORG = "АБВГДЕЖИКЛМНПРСТУФХЦШЩЭЮЯ"
CODES = ["СБ", "Э3", "ПЭ3", "ПЗ", "ТУ", "ВП", "Э4", "К3", "Г3", "РЭ", "ЭД", "ВО", "МЧ", "Э1", "Э5"]


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def normalized(text):
    return " ".join(unicodedata.normalize("NFC", text).lower().replace("ё", "е").split())


def text_hash(text):
    return hashlib.sha256(normalized(text).encode()).hexdigest()


def tokens(text):
    return re.findall("[а-яё]+", text.lower())


def all_strings(value):
    if isinstance(value, str):
        yield value
    elif isinstance(value, list):
        for item in value:
            yield from all_strings(item)
    elif isinstance(value, dict):
        for item in value.values():
            yield from all_strings(item)


def write_json(path, value):
    Path(path).write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def fetch(output):
    output.mkdir(parents=True, exist_ok=True)
    receipt = []
    for name, expected in WORD_FILES.items():
        path = output / name
        url = f"https://raw.githubusercontent.com/LibreOffice/dictionaries/{WORD_COMMIT}/ru_RU/{name}"
        if not path.exists():
            path.write_bytes(urlopen(url, timeout=60).read())
        if sha(path) != expected:
            raise ValueError(f"Pinned word source differs: {path}")
        receipt.append({"file": name, "url": url, "sha256": expected, "bytes": path.stat().st_size})
    write_json(output / "source.json", {"purpose": "Authored synthetic strings only; no runtime dictionary", "files": receipt})


def freeze(args):
    if args.output.exists():
        raise ValueError("Refusing to overwrite a frozen corpus")
    if sha(args.words) != WORD_FILES["ru_RU.dic"]:
        raise ValueError("Unpinned word source")
    deny = set(json.loads(args.word_hashes.read_text()))
    deny_text = set(json.loads(args.text_hashes.read_text()))
    for path in args.exclude:
        content = path.read_text(encoding="utf-8")
        try:
            content = "\n".join(all_strings(json.loads(content)))
        except json.JSONDecodeError:
            pass
        deny.update(text_hash(word) for word in tokens(content))
    words = sorted({unicodedata.normalize("NFC", row.split("/")[0].strip()).lower()
                    for row in args.words.read_text(encoding="utf-8").splitlines()
                    if re.fullmatch(f"[{LOWER}]{{3,14}}", row.split("/")[0].strip().lower())})
    words = [word for word in words if text_hash(word) not in deny]
    pools = {"train": [], "development": []}
    for word in words:
        # Stable word-family split; Е/Ё alternatives cannot cross the boundary.
        split = "development" if int(text_hash(word)[:8], 16) % 10 == 0 else "train"
        pools[split].append(word)
    if {normalized(w) for w in pools["train"]} & {normalized(w) for w in pools["development"]}:
        raise ValueError("Word-family split leaked")
    args.output.mkdir(parents=True)
    rows, seen = [], set()
    for split, count in (("train", args.train), ("development", args.development)):
        rng = random.Random(f"{args.seed}:{split}")
        by_letter = {c: [w for w in pools[split] if c in w] for c in LOWER}
        if any(not group for group in by_letter.values()):
            raise ValueError("Reserved words leave an uncovered letter")
        made = 0
        while made < count:
            if made >= 330 and made % 7 == 6:
                prefix = "".join(rng.choice(ORG) for _ in range(4))
                text = f"{prefix}.{rng.randrange(1000000):06d}.{rng.randrange(1000):03d}"
                if rng.random() < .65:
                    text += (" " if rng.random() < .5 else "") + rng.choice(CODES)
                role, kind = "Designation", "designation"
            else:
                # Five font styles receive each lowercase target and uppercase context.
                target = LOWER[(made // 5) % len(LOWER)]
                parts = [rng.choice(pools[split]).capitalize(), rng.choice(by_letter[target])]
                text = " ".join(parts)
                text = text.upper() if (made // (5 * len(LOWER))) % 2 else text
                if made >= 330 and made % 19 == 0:
                    text += " " + rng.choice(["AUX9", "MODBUS", "Ethernet"])
                role, kind = "Name", "name"
            key = normalized(text)
            if key in seen or text_hash(text) in deny_text:
                continue
            if role == "Name" and any(text_hash(w) in deny for w in tokens(text)):
                continue
            seen.add(key)
            rows.append({"Index": len(rows), "Split": split, "Kind": kind, "Role": role, "Text": text})
            made += 1
    coverage = {}
    for split in pools:
        selected = [row for row in rows if row["Split"] == split]
        counts = Counter("".join(row["Text"] for row in selected))
        missing = [c for c in LOWER + UPPER + "0123456789" if counts[c] == 0]
        if missing:
            raise ValueError(f"Incomplete raw Unicode coverage: {split}: {missing}")
        coverage[split] = {"Lines": len(selected), "RawCharacters": {c: counts[c] for c in LOWER + UPPER + "0123456789"}}
    truths_path = args.output / "truths.json"
    write_json(truths_path, {"schema_version": 1, "seed": args.seed, "Rows": rows})
    tsv = args.output / "lines.tsv"
    tsv.write_text("".join(f"{row['Split']}\t{row['Kind']}\t{row['Text']}\n" for row in rows), encoding="utf-8")
    write_json(args.output / "manifest.json", {
        "schema_version": 1, "scope": "Synthetic GOST A/B five-style corpus; authentic CAD fonts and paper scans absent",
        "seed": args.seed, "word_source_sha256": sha(args.words), "truths_sha256": sha(truths_path), "tsv_sha256": sha(tsv),
        "raw_unicode": "NFC ground truth; preserve ё/Ё, case, Cyrillic and Latin; no OCR labels",
        "split_policy": "Disjoint normalized word families (lowercase ё→е for split and reservation only), disjoint complete lines",
        "excluded": [{"Path": str(p.relative_to(ROOT)) if p.is_relative_to(ROOT) else str(p), "Sha256": sha(p)}
                     for p in [*args.exclude, args.word_hashes, args.text_hashes]],
        "blind_truths_read": False, "reserved_word_hashes": len(deny), "available_words": {s: len(v) for s, v in pools.items()},
        "coverage": coverage,
    })
    print(json.dumps(coverage, ensure_ascii=False))


def index(args):
    frozen = json.loads((args.corpus / "truths.json").read_text())
    rows = {row["Index"]: row for row in frozen["Rows"]}
    for split in ("train", "development"):
        records = []
        for gt in sorted((args.rendered / split).glob("*.gt.txt")):
            match = re.fullmatch(r"(train|development)-(\d+)-(.+)-(clean|scan)\.gt\.txt", gt.name)
            if not match:
                raise ValueError(f"Unexpected application crop name: {gt}")
            row = rows[int(match[2])]
            if row["Split"] != split or gt.read_text().rstrip("\r\n") != row["Text"]:
                raise ValueError(f"Rendered truth differs from frozen input: {gt}")
            image = gt.with_name(gt.name[:-7] + ".png")
            records.append({"Id": image.stem, "CaseId": f"v5-{row['Index']:05d}", "File": image.name,
                            "Role": row["Role"], "Dpi": 300, "Font": match[3], "Condition": match[4],
                            "Renderer": "Skia+FieldCrop.Prepare", "CropSha256": sha(image), "GroundTruthSha256": sha(gt)})
        if len(records) != sum(row["Split"] == split for row in rows.values()):
            raise ValueError(f"Missing or additional rendered crops: {split}")
        write_json(args.rendered / split / "lines.json", {"Renderer": "Skia+FieldCrop.Prepare", "Lines": records})
    print("Indexed exact rendered crop and ground-truth hashes")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    download = commands.add_parser("fetch-words"); download.add_argument("output", type=Path)
    generate = commands.add_parser("freeze")
    generate.add_argument("--words", required=True, type=Path)
    generate.add_argument("--word-hashes", required=True, type=Path)
    generate.add_argument("--text-hashes", required=True, type=Path)
    generate.add_argument("--exclude", action="append", type=Path, default=[])
    generate.add_argument("--output", required=True, type=Path)
    generate.add_argument("--train", type=int, default=2500)
    generate.add_argument("--development", type=int, default=420)
    generate.add_argument("--seed", type=int, default=20261201)
    record = commands.add_parser("index")
    record.add_argument("--corpus", required=True, type=Path)
    record.add_argument("--rendered", required=True, type=Path)
    args = parser.parse_args()
    if args.command == "fetch-words": fetch(args.output)
    elif args.command == "freeze": freeze(args)
    else: index(args)


if __name__ == "__main__":
    main()
