"""Offline tests for the public ppds@ppds-skills installation contract."""
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import check_skills


class MarketplaceTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        manifests = root / ".claude-plugin"
        manifests.mkdir()
        self.plugin_file = manifests / "plugin.json"
        self.marketplace_file = manifests / "marketplace.json"
        self.plugin = {"name": "ppds", "version": "1.2.3"}
        self.entry = {**self.plugin, "source": "./"}
        self.marketplace = {
            "name": "ppds-skills",
            "metadata": {"version": "1.2.3"},
            "plugins": [self.entry],
        }
        self.plugin_file.write_text(json.dumps(self.plugin), encoding="utf-8")
        self.marketplace_file.write_text(json.dumps(self.marketplace), encoding="utf-8")
        self.root = root

    def findings(self):
        with patch.object(check_skills, "ROOT", self.root), patch.object(check_skills, "errors", []):
            check_skills.check_plugin_versions()
            return check_skills.errors

    def test_distribution_root(self):
        self.assertEqual(self.findings(), [])

    def test_missing_manifest(self):
        self.marketplace_file.unlink()
        self.assertIn("marketplace.json", self.findings()[0])

    def test_renamed_plugin_even_if_both_files_agree(self):
        self.plugin["name"] = self.entry["name"] = "renamed"
        self.plugin_file.write_text(json.dumps(self.plugin), encoding="utf-8")
        self.marketplace_file.write_text(json.dumps(self.marketplace), encoding="utf-8")
        self.assertTrue(self.findings())

    def test_broken_marketplace(self):
        for change in (
            {"name": "other"},
            {"metadata": {"version": "1.2.4"}},
            {"plugins": []},
            {"plugins": [self.entry, self.entry]},
            {"plugins": [{**self.entry, "source": "./skills"}]},
            {"plugins": [{**self.entry, "version": "1.2.4"}]},
            {"plugins": [{"name": "ppds", "source": "./"}]},
        ):
            with self.subTest(change=change):
                self.marketplace_file.write_text(
                    json.dumps({**self.marketplace, **change}), encoding="utf-8"
                )
                self.assertTrue(self.findings())


if __name__ == "__main__":
    unittest.main()
