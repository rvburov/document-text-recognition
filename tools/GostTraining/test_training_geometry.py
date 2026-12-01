"""Checks for the historical V4 preparation defect; no OCR mock predicts the answer."""
import hashlib
from pathlib import Path
import tempfile
import unittest
from PIL import Image, ImageDraw
from prepare import line_box


class TrainingGeometry(unittest.TestCase):
    def test_padded_line_uses_ink_and_preserves_detached_diaeresis(self):
        with tempfile.TemporaryDirectory() as directory:
            image = Image.new("L", (80, 60), 255)
            draw = ImageDraw.Draw(image)
            draw.rectangle((20, 22, 55, 43), fill=0)
            draw.rectangle((27, 10, 29, 12), fill=0)
            draw.rectangle((44, 10, 46, 12), fill=0)
            path = Path(directory) / "line.png"
            image.save(path)
            before = hashlib.sha256(path.read_bytes()).digest()
            self.assertEqual((18, 14, 58, 52), line_box(path, 80, 60))
            self.assertNotEqual((0, 0, 80, 60), line_box(path, 80, 60))
            self.assertEqual(before, hashlib.sha256(path.read_bytes()).digest())

    def test_edge_ink_is_clamped_and_white_images_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "line.png"
            image = Image.new("L", (20, 10), 255)
            image.putpixel((0, 9), 0)
            image.save(path)
            self.assertEqual((0, 0, 3, 3), line_box(path, 20, 10))
            Image.new("L", (20, 10), 255).save(path)
            with self.assertRaises(ValueError):
                line_box(path, 20, 10)


if __name__ == "__main__":
    unittest.main()
