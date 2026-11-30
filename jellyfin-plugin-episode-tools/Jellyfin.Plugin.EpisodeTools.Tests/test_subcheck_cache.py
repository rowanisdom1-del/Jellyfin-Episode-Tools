#!/usr/bin/env python3
"""
Unit tests for subcheck.py cache_entry_valid + settings_hash.

Synthesizes cache entries and tests:
- settings_hash correctness
- cache_entry_valid with matching/non-matching settings hash
- cache_entry_valid with matching/non-matching size/mtime
- cache_entry_valid with non-dict entry
- cache_entry_valid with missing file
"""

import os
import sys
import tempfile
import unittest

# Add the scripts directory to the path so we can import subcheck
SCRIPTS_DIR = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "Jellyfin.Plugin.EpisodeTools", "Scripts")
sys.path.insert(0, SCRIPTS_DIR)

import subcheck


class TestSettingsHash(unittest.TestCase):
    def test_both_true(self):
        self.assertEqual("g1s1", subcheck.settings_hash(True, True))

    def test_both_false(self):
        self.assertEqual("g0s0", subcheck.settings_hash(False, False))

    def test_mixed(self):
        self.assertEqual("g1s0", subcheck.settings_hash(True, False))
        self.assertEqual("g0s1", subcheck.settings_hash(False, True))

    def test_stable(self):
        # Same inputs always produce same hash
        self.assertEqual(subcheck.settings_hash(True, True), subcheck.settings_hash(True, True))


class TestCacheEntryValid(unittest.TestCase):
    def setUp(self):
        # Create a temp file to stat
        fd, self.temp_path = tempfile.mkstemp()
        os.write(fd, b"test content")
        os.close(fd)
        self.st = os.stat(self.temp_path)

    def tearDown(self):
        os.unlink(self.temp_path)

    def test_valid_entry_matching(self):
        entry = {
            "size": self.st.st_size,
            "mtime": self.st.st_mtime,
            "settings_hash": "g1s1",
        }
        self.assertTrue(subcheck.cache_entry_valid(entry, self.temp_path, "g1s1"))

    def test_invalid_settings_hash(self):
        entry = {
            "size": self.st.st_size,
            "mtime": self.st.st_mtime,
            "settings_hash": "g0s0",
        }
        self.assertFalse(subcheck.cache_entry_valid(entry, self.temp_path, "g1s1"))

    def test_invalid_size(self):
        entry = {
            "size": self.st.st_size + 1,
            "mtime": self.st.st_mtime,
            "settings_hash": "g1s1",
        }
        self.assertFalse(subcheck.cache_entry_valid(entry, self.temp_path, "g1s1"))

    def test_invalid_mtime(self):
        entry = {
            "size": self.st.st_size,
            "mtime": self.st.st_mtime + 100,
            "settings_hash": "g1s1",
        }
        self.assertFalse(subcheck.cache_entry_valid(entry, self.temp_path, "g1s1"))

    def test_mtime_within_tolerance(self):
        entry = {
            "size": self.st.st_size,
            "mtime": self.st.st_mtime + 1,  # within 2s tolerance
            "settings_hash": "g1s1",
        }
        self.assertTrue(subcheck.cache_entry_valid(entry, self.temp_path, "g1s1"))

    def test_non_dict_entry(self):
        self.assertFalse(subcheck.cache_entry_valid("not a dict", self.temp_path, "g1s1"))
        self.assertFalse(subcheck.cache_entry_valid(None, self.temp_path, "g1s1"))
        self.assertFalse(subcheck.cache_entry_valid([1, 2, 3], self.temp_path, "g1s1"))

    def test_missing_file(self):
        entry = {
            "size": 100,
            "mtime": 1000.0,
            "settings_hash": "g1s1",
        }
        self.assertFalse(subcheck.cache_entry_valid(entry, "/nonexistent/path/file.mkv", "g1s1"))

    def test_missing_settings_hash(self):
        entry = {
            "size": self.st.st_size,
            "mtime": self.st.st_mtime,
            # no settings_hash
        }
        self.assertFalse(subcheck.cache_entry_valid(entry, self.temp_path, "g1s1"))


class TestLoadSaveCache(unittest.TestCase):
    def test_load_cache_no_file(self):
        self.assertEqual({}, subcheck.load_cache(""))

    def test_save_and_load_cache(self):
        with tempfile.TemporaryDirectory() as d:
            cache_file = os.path.join(d, "cache.json")
            files = {"/path/a.mkv": {"size": 100, "mtime": 1000.0}}
            subcheck.save_cache(cache_file, files)
            loaded = subcheck.load_cache(cache_file)
            self.assertEqual(files, loaded)

    def test_load_cache_wrong_version(self):
        with tempfile.TemporaryDirectory() as d:
            cache_file = os.path.join(d, "cache.json")
            import json
            with open(cache_file, "w") as f:
                json.dump({"version": 999, "files": {"a": 1}}, f)
            self.assertEqual({}, subcheck.load_cache(cache_file))


if __name__ == "__main__":
    unittest.main()