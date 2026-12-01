"""Small behavioral tests for importing human-verified crops; no OCR/training runs."""
import hashlib
import copy
import importlib.util
import io
import json
from pathlib import Path
import stat
import tempfile
import unittest
import zipfile

from PIL import Image, ImageDraw, ImageFont, PngImagePlugin


SPEC = importlib.util.spec_from_file_location("verified_feedback_importer", Path(__file__).with_name("import_feedback.py"))
importer = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(importer)
GATE_SPEC = importlib.util.spec_from_file_location("verified_feedback_gate", Path(__file__).with_name("gate_holdout.py"))
gate = importlib.util.module_from_spec(GATE_SPEC)
GATE_SPEC.loader.exec_module(gate)


def digest(data):
    return hashlib.sha256(data).hexdigest()


class ImportFeedbackTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        font = Path(__file__).resolve().parents[2] / "src/Ui/Assets/Fonts/GolosText-Regular.ttf"
        cls.font = ImageFont.truetype(str(font), 22)

    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="quality-feedback-test-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)

    def png(self, text="Плата", metadata=None):
        image = Image.new("RGBA", (360, 56), "white")
        ImageDraw.Draw(image).text((6, 7), text, font=self.font, fill="black")
        info = PngImagePlugin.PngInfo()
        if metadata is not None:
            info.add_text("Comment", metadata)
        buffer = io.BytesIO()
        image.save(buffer, "PNG", pnginfo=info, compress_level=1)
        return buffer.getvalue()

    def row(self, truth, data, document="document-a", file="crops/field.png", **overrides):
        row = {"schemaVersion": 1, "verified": True, "singleLine": True, "truth": truth,
               "role": "Name", "sourceDocumentSha256": digest(document.encode()),
               "crop": {"file": file, "sha256": digest(data)}}
        row.update(overrides)
        return row

    def source(self, name, rows, crops):
        root = self.root / name
        root.mkdir()
        for relative, data in crops.items():
            file = root / relative
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(data)
        (root / "feedback.jsonl").write_text(
            "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in rows), encoding="utf-8")
        return root

    def read_json(self, path):
        return json.loads(Path(path).read_text(encoding="utf-8"))

    def rejected(self, source, name="rejected", registries=()):
        output = self.root / name
        with self.assertRaises(importer.FeedbackError):
            importer.import_feedback(source, output, registry_paths=registries)
        self.assertFalse(output.exists())
        self.assertEqual([], list(self.root.glob(".feedback-import-*")))

    def test_only_explicit_human_single_line_truth_can_create_a_label(self):
        truth = "Плата ё USB"
        data = self.png(truth)
        missing_verified = self.row("OCR guess", data)
        del missing_verified["verified"]
        rows = [self.row("OCR guess", data, verified=False, crop=None), missing_verified,
                self.row("OCR guess", data, verified=1),
                self.row(truth, data, singleLine=False),
                self.row(truth, data, file="crops/WRONG_OCR_FILENAME.png",
                         rawText="WRONG OCR TEXT", suggestedName="WRONG FILE NAME.pdf")]
        source = self.source("explicit", rows, {"crops/WRONG_OCR_FILENAME.png": data})

        manifest = importer.import_feedback(source, self.root / "corpus")

        self.assertEqual(1, len(manifest["samples"]))
        self.assertEqual(3, manifest["skipped"]["unverified"])
        self.assertEqual(1, manifest["skipped"]["notExplicitlySingleLine"])
        self.assertFalse(manifest["productionPromotionReady"])
        entry = manifest["samples"][0]
        ground_truth = self.root / "corpus" / entry["split"] / Path(entry["File"]).with_suffix(".gt.txt")
        self.assertEqual((truth + "\n").encode(), ground_truth.read_bytes())

    def test_source_png_and_feedback_remain_byte_identical(self):
        data = self.png("Корпус", metadata="Original audit export")
        source = self.source("readonly", [self.row("Корпус", data)], {"crops/field.png": data})
        before = {path: digest(path.read_bytes()) for path in source.rglob("*") if path.is_file()}

        manifest = importer.import_feedback(source, self.root / "corpus")

        self.assertEqual(before, {path: digest(path.read_bytes()) for path in source.rglob("*") if path.is_file()})
        entry = manifest["samples"][0]
        self.assertEqual([digest(data)], entry["OriginalCropSha256"])
        normalized = self.root / "corpus" / entry["split"] / entry["File"]
        self.assertEqual(entry["CropSha256"], digest(normalized.read_bytes()))
        with Image.open(normalized) as image:
            image.load()
            self.assertEqual("L", image.mode)
            self.assertEqual((360, 56), image.size)
        importer.check_corpus(self.root / "corpus")

    def test_changed_png_hash_and_corrupt_png_are_rejected_atomically(self):
        data = self.png()
        changed = self.png("Корпус")
        source = self.source("hash-mismatch", [self.row("Плата", data)], {"crops/field.png": changed})
        self.rejected(source, "hash-rejected")
        corrupt = data[:-8]
        source = self.source("truncated", [self.row("Плата", corrupt)], {"crops/field.png": corrupt})
        self.rejected(source, "png-rejected")

    def test_unsafe_even_unreferenced_zip_paths_are_rejected(self):
        data = self.png()
        feedback = json.dumps(self.row("Плата", data), ensure_ascii=False).encode() + b"\n"
        for index, bad in enumerate(("../escape.png", "/absolute.png", "C:/drive.png", "crops\\escape.png",
                                     "crops/./dot.png", "crops//empty.png")):
            with self.subTest(path=bad):
                archive = self.root / f"unsafe-{index}.zip"
                with zipfile.ZipFile(archive, "w") as stream:
                    stream.writestr("feedback.jsonl", feedback)
                    stream.writestr("crops/field.png", data)
                    stream.writestr(bad, b"must never extract")
                original = digest(archive.read_bytes())
                self.rejected(archive, f"unsafe-output-{index}")
                self.assertEqual(original, digest(archive.read_bytes()))
        self.assertFalse((self.root / "escape.png").exists())

    def test_zip_case_collisions_and_symlinks_are_rejected(self):
        for kind in ("case", "symlink"):
            with self.subTest(kind=kind):
                archive = self.root / f"{kind}.zip"
                with zipfile.ZipFile(archive, "w") as stream:
                    stream.writestr("feedback.jsonl", b"")
                    if kind == "case":
                        stream.writestr("crops/field.png", b"first")
                        stream.writestr("crops/FIELD.PNG", b"collision")
                    else:
                        link = zipfile.ZipInfo("crops/field.png")
                        link.create_system = 3
                        link.external_attr = (stat.S_IFLNK | 0o777) << 16
                        stream.writestr(link, "../../outside.png")
                self.rejected(archive, f"{kind}-rejected")

    def test_valid_zip_import_is_readonly(self):
        data = self.png()
        archive = self.root / "valid.zip"
        with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as stream:
            stream.writestr("feedback.jsonl", json.dumps(self.row("Плата", data), ensure_ascii=False))
            stream.writestr("crops/field.png", data)
        before = digest(archive.read_bytes())

        manifest = importer.import_feedback(archive, self.root / "corpus")

        self.assertEqual(1, len(manifest["samples"]))
        self.assertEqual(before, digest(archive.read_bytes()))

    def test_same_document_keeps_its_partition_across_incremental_batches_and_order(self):
        documents = ("document-a", "document-b")
        first_crops = {"crops/a.png": self.png("Плата"), "crops/b.png": self.png("Корпус")}
        first = self.source("first", [self.row(text, first_crops[file], document, file)
            for text, document, file in zip(("Плата", "Корпус"), documents, first_crops)], first_crops)
        first_output = self.root / "first-corpus"
        importer.import_feedback(first, first_output)
        registry = first_output / "registry.json"
        frozen = registry.read_bytes()
        before = self.read_json(registry)["documents"]
        crops = {"crops/new-a.png": self.png("Модуль"), "crops/new-b.png": self.png("Блок")}
        rows = [self.row(text, crops[file], document, file)
                for text, document, file in zip(("Модуль", "Блок"), documents, crops)]
        second = self.source("second", list(reversed(rows)), crops)

        manifest = importer.import_feedback(second, self.root / "second-corpus", registry_paths=[registry])
        independently = importer.import_feedback(second, self.root / "independent-corpus")

        for result in (manifest, independently):
            self.assertEqual(2, len(result["samples"]))
            for entry in result["samples"]:
                self.assertEqual(before[entry["SourceDocumentSha256"]], entry["split"])
        self.assertEqual(frozen, registry.read_bytes())

    def test_same_visible_pixels_are_deduplicated_without_reencoding_the_sources(self):
        first, second = self.png(metadata="first"), self.png(metadata="different PNG metadata")
        self.assertNotEqual(digest(first), digest(second))
        source = self.source("duplicates", [self.row("Плата", first, file="crops/a.png"),
            self.row("Плата", second, file="crops/b.png")], {"crops/a.png": first, "crops/b.png": second})

        manifest = importer.import_feedback(source, self.root / "corpus")

        self.assertEqual(1, len(manifest["samples"]))
        self.assertEqual(1, manifest["skipped"]["duplicateImage"])
        self.assertEqual(sorted((digest(first), digest(second))), manifest["samples"][0]["OriginalCropSha256"])
        self.assertEqual(first, (source / "crops/a.png").read_bytes())
        self.assertEqual(second, (source / "crops/b.png").read_bytes())

    def test_conflicting_script_case_or_yo_truth_for_same_pixels_never_becomes_training_data(self):
        data = self.png("Плата")
        for index, other in enumerate(("Плaта", "плата", "Плёта")):
            with self.subTest(truth=other):
                source = self.source(f"conflict-{index}", [self.row("Плата", data), self.row(other, data)],
                                     {"crops/field.png": data})
                self.rejected(source, f"conflict-output-{index}")

    def test_conflicting_label_in_later_batch_cannot_overwrite_frozen_registry(self):
        first_data = self.png(metadata="first export")
        first = self.source("first", [self.row("Плата", first_data)], {"crops/field.png": first_data})
        output = self.root / "first-corpus"
        importer.import_feedback(first, output)
        registry = output / "registry.json"
        frozen = registry.read_bytes()
        second_data = self.png(metadata="later re-encoding")
        second = self.source("second", [self.row("Плaта", second_data)], {"crops/field.png": second_data})

        self.rejected(second, "later-rejected", [registry])

        self.assertEqual(frozen, registry.read_bytes())
        importer.check_corpus(output)

    def test_reimporting_registered_pixels_does_not_repeat_a_training_sample(self):
        first_data = self.png(metadata="first export")
        first = self.source("first", [self.row("Плата", first_data)], {"crops/field.png": first_data})
        output = self.root / "first-corpus"
        importer.import_feedback(first, output)
        registry = output / "registry.json"
        frozen = registry.read_bytes()
        reencoded = self.png(metadata="same verified pixels in a later export")
        later = self.source("later", [self.row("Плата", reencoded)], {"crops/field.png": reencoded})

        manifest = importer.import_feedback(later, self.root / "later-corpus", registry_paths=[registry])

        self.assertEqual([], manifest["samples"])
        self.assertEqual(1, manifest["skipped"]["alreadyRegisteredImage"])
        self.assertEqual(frozen, registry.read_bytes())
        self.assertEqual(self.read_json(registry)["images"],
                         self.read_json(self.root / "later-corpus/registry.json")["images"])

    def test_verified_rows_without_truth_and_modified_frozen_labels_are_rejected(self):
        data = self.png()
        invalid = self.row("Плата", data)
        del invalid["truth"]
        source = self.source("no-truth", [invalid], {"crops/field.png": data})
        self.rejected(source)
        valid = self.source("valid", [self.row("Плата", data)], {"crops/field.png": data})
        output = self.root / "corpus"
        manifest = importer.import_feedback(valid, output)
        entry = manifest["samples"][0]
        gt = output / entry["split"] / Path(entry["File"]).with_suffix(".gt.txt")
        gt.write_text("Wrong OCR suggestion\n", encoding="utf-8")
        with self.assertRaises(importer.FeedbackError):
            importer.check_corpus(output)


class HoldoutGateTests(unittest.TestCase):
    def reports(self):
        rows = []
        for index, (truth, actual) in enumerate((("Плата", "Плата"), ("Корпус", "Кориус"), ("Модуль", "Модул"))):
            image_hash = digest(f"frozen-image-{index}".encode())
            rows.append({"id": f"field-{index}", "case_id": digest(f"document-{index}".encode()), "role": "Name",
                         "truth": truth, "actual": actual, "exact": truth == actual,
                         "edit_distance": 0 if truth == actual else 1,
                         "image_sha256": image_hash, "recognition_image_sha256": image_hash,
                         "geometry": "original", "psm": 6})
        baseline = {"schema_version": 1, "split": "evaluation", "manifest_sha256": digest(b"frozen manifest"),
                    "languages": "rus_gost+eng", "backend": "capi", "psm": 6,
                    "designation_ink8_psm13": False, "designation_preserve8_psm13": True,
                    "application_geometry_guards": "Not applied: synthetic line files are known one-line crops; the production KnownSingleLineRegion gates need separate end-to-end qualification.",
                    "normalization": "collapse whitespace only; preserve case, punctuation, Cyrillic/Latin and ё",
                    "post_ocr_corrections": False, "model_sha256": {"rus_gost": digest(b"baseline"), "eng": digest(b"eng")},
                    "results": rows}
        candidate = copy.deepcopy(baseline)
        candidate["model_sha256"]["rus_gost"] = digest(b"separate candidate weights")
        return baseline, candidate

    def test_new_wrong_field_rejects_even_when_total_exact_and_character_error_improve(self):
        baseline, candidate = self.reports()
        candidate["results"][0].update(actual="Плота", exact=False, edit_distance=1)
        for row in candidate["results"][1:]:
            row.update(actual=row["truth"], exact=True, edit_distance=0)

        result = gate.compare(baseline, candidate)

        self.assertGreater(result["candidateExactFields"], result["baselineExactFields"])
        self.assertFalse(result["characterErrorRegression"])
        self.assertEqual(["field-0"], result["newWrongFields"])
        self.assertFalse(result["holdoutRegressionPassed"])
        self.assertFalse(result["productionPromotionReady"])

    def test_changed_holdout_inputs_or_raw_reading_policy_cannot_be_compared(self):
        changes = [
            ("manifest", "manifest_sha256", digest(b"changed manifest")),
            ("split", "split", "development"),
            ("base PSM", "psm", 13),
            ("ink-tightening policy", "designation_ink8_psm13", True),
            ("preserved-pixel policy", "designation_preserve8_psm13", False),
            ("corrections", "post_ocr_corrections", True),
            ("backend", "backend", "cli"),
            ("languages", "languages", "rus+eng"),
            ("normalization", "normalization", "casefolded"),
            ("application geometry policy", "application_geometry_guards", "different image guards"),
            ("image", "image_sha256", digest(b"different image")),
            ("truth", "truth", "Другое"),
            ("document", "case_id", digest(b"different document")),
            ("role", "role", "Type"),
            ("actual recognition pixels", "recognition_image_sha256", digest(b"tightened crop")),
            ("row geometry", "geometry", "ink+8"),
            ("row PSM", "row_psm", 13),
            ("contradictory exact flag", "exact", False),
            ("contradictory character counter", "edit_distance", 37),
        ]
        row_fields = {"image_sha256", "truth", "case_id", "role", "recognition_image_sha256", "geometry", "row_psm",
                      "exact", "edit_distance"}
        for description, field, value in changes:
            with self.subTest(changed=description):
                baseline, candidate = self.reports()
                self.assertTrue(gate.compare(baseline, candidate)["holdoutRegressionPassed"])
                if field in row_fields:
                    candidate["results"][0]["psm" if field == "row_psm" else field] = value
                else:
                    candidate[field] = value
                with self.assertRaises(ValueError):
                    gate.compare(baseline, candidate)

    def test_improvement_preserving_correct_fields_passes_without_production_promotion(self):
        baseline, candidate = self.reports()
        for row in candidate["results"]:
            row.update(actual=row["truth"], exact=True, edit_distance=0)

        result = gate.compare(baseline, candidate)

        self.assertTrue(result["holdoutRegressionPassed"])
        self.assertEqual([], result["newWrongFields"])
        self.assertEqual(1, result["baselineExactFields"])
        self.assertEqual(3, result["candidateExactFields"])
        self.assertFalse(result["productionPromotionReady"])


if __name__ == "__main__":
    unittest.main()
