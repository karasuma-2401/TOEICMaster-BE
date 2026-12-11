import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("cors", Path(__file__).with_name("configure-storage-cors.py"))
cors = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cors)


class CorsTests(unittest.TestCase):
    def test_preserves_existing_rules_and_is_idempotent(self):
        original = [{"AllowedOrigins": ["https://app.example.com"], "AllowedMethods": ["GET"]}]
        updated = cors.build_rules(original, ["http://localhost:3000", "http://127.0.0.1:3000"])
        self.assertEqual(updated[0], original[0])
        self.assertEqual(len(updated), 2)
        self.assertEqual(cors.build_rules(updated, ["http://localhost:3000"]), updated)
        self.assertNotIn("*", updated[1]["AllowedOrigins"])
        self.assertEqual(len(original), 1)

    def test_rejects_missing_or_overbroad_origins(self):
        for origins in [[], ["*"], ["https://*.example.com"], ["http://localhost:3000/"],
                        ["https://user:password@example.com"], ["file://example.com"], ["https://example.com?q=x"]]:
            with self.subTest(origins=origins), self.assertRaises(ValueError):
                cors.build_rules([], origins)


if __name__ == "__main__":
    unittest.main()
