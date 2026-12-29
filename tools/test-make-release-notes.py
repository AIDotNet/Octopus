#!/usr/bin/env python3
import importlib.util
import subprocess
import unittest
from pathlib import Path
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location("release_notes", Path(__file__).with_name("make-release-notes.py"))
NOTES = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(NOTES)


class ReleaseNotesTests(unittest.TestCase):
    def test_uses_only_the_exact_tagged_entry_and_keeps_compare_link(self):
        changelog = """# Changelog
## 2.0.11 — 2026-12-30
Other release
## 2.0.1 — 2026-12-25
### 修复

- 群组接力
## 2.0.1-preview.1 — 2026-12-24
Preview
"""
        with patch.object(NOTES, "git", return_value=changelog) as git, patch.object(NOTES, "previous_tag", return_value="v2.0.0"):
            result = NOTES.notes("v2.0.1", "owner/project")
            git.assert_called_once_with("show", "v2.0.1:CHANGELOG.md")
        self.assertEqual("### 修复\n\n- 群组接力\n\n**Full Changelog**: https://github.com/owner/project/compare/v2.0.0...v2.0.1\n", result)

    def test_missing_file_empty_entry_and_stable_sibling_fall_back_to_commits(self):
        tag = "v2.0.1-preview.2"
        for data in (subprocess.CalledProcessError(128, "git"), "## 2.0.1-preview.2\n\n## 2.0.0\nOlder", "## 2.0.1\nStable"):
            with self.subTest(data=data), patch.object(NOTES, "git", side_effect=[data]), \
                    patch.object(NOTES, "previous_tag", return_value=None), patch.object(NOTES, "commit_notes", return_value="- Fix") as fallback:
                self.assertEqual("- Fix\n", NOTES.notes(tag, "owner/project"))
                fallback.assert_called_once_with(tag, "https://github.com/owner/project")


if __name__ == "__main__":
    unittest.main()
