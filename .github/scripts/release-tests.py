"""Offline release helper and packer regression tests; no GitHub access required."""

import hashlib
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

SCRIPTS = Path(__file__).resolve().parent
RELEASE_SPEC = importlib.util.spec_from_file_location("release_helper", SCRIPTS / "release.py")
RELEASE_HELPER = importlib.util.module_from_spec(RELEASE_SPEC)
RELEASE_SPEC.loader.exec_module(RELEASE_HELPER)


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.repo = self.root / "package"
        self.repo.mkdir()
        self.remote = self.root / "origin.git"
        self.git("init", "--bare", str(self.remote))
        self.git("init")
        self.git("config", "user.name", "Test")
        self.git("config", "user.email", "test@example.invalid")
        self.git("remote", "add", "origin", str(self.remote))
        (self.repo / ".github").mkdir()
        self.manifest = self.repo / "package.json"
        self.manifest.write_text('{\n    "name": "com.example.package",\n    "version": "1.2.2",\n    "nested": { "version": "keep" }\n}\n')
        self.changelog = self.repo / "CHANGELOG.md"
        self.changelog.write_text("# Changelog\n\n## [1.2.3] - 2026-12-25\n\n### Fixed\n\n- New behavior.\n\n## [1.2.2] - 2026-12-24\n\n- Older behavior.\n")
        (self.repo / ".github/release-config.json").write_text('{"assetPath":"Assets/Example"}\n')
        self.git("add", "package.json", "CHANGELOG.md", ".github/release-config.json")
        self.git("commit", "-m", "initial")
        self.notes = self.root / "notes.md"
        self.env = dict(os.environ, GITHUB_REPOSITORY="Owner/Repo")
        self.env.pop("GITHUB_OUTPUT", None)

    def git(self, *args):
        return subprocess.run(["git", *args], cwd=self.repo, check=True, capture_output=True).stdout.decode().strip()

    def run_release(self, mode="start", branch="release/1.2.3", ok=True):
        subargs = ["--source", "develop"] if mode == "start" else ["--branch", branch]
        result = subprocess.run([sys.executable, "-I", str(SCRIPTS / "release.py"), mode, *subargs,
                                 "--notes", str(self.notes)], cwd=self.repo, env=self.env, capture_output=True, text=True)
        if ok:
            self.assertEqual(result.returncode, 0, result.stderr)
            return json.loads(result.stdout)
        self.assertNotEqual(result.returncode, 0)
        return result.stderr

    def test_start_preserves_manifest_and_selects_only_newest_notes(self):
        info = self.run_release()
        self.assertEqual(info["version"], "1.2.3")
        self.assertEqual(info["branch"], "release/1.2.3")
        self.assertEqual(info["artifact_name"], "com.example.package.1.2.3.unitypackage")
        self.assertEqual(self.notes.read_text(), "### Fixed\n\n- New behavior.\n")
        self.assertEqual(self.manifest.read_text(), '{\n    "name": "com.example.package",\n    "version": "1.2.3",\n    "changelogUrl": "https://github.com/Owner/Repo/releases/tag/v1.2.3",\n    "nested": { "version": "keep" }\n}\n')
        self.run_release("validate")

    def test_empty_unreleased_is_allowed_but_nonempty_is_rejected(self):
        original = self.changelog.read_text()
        self.changelog.write_text(original.replace("## [1.2.3]", "## [Unreleased]\n\n## [1.2.3]", 1))
        self.run_release()
        self.changelog.write_text(original.replace("## [1.2.3]", "## [Unreleased]\n\n- Unfinished.\n\n## [1.2.3]", 1))
        self.assertIn("Unreleased has notes", self.run_release(ok=False))

    def test_invalid_date_and_duplicate_and_missing_notes_rejected(self):
        original = self.changelog.read_text()
        self.changelog.write_text(original.replace("2026-12-25", "2026-02-30"))
        self.assertIn("Invalid release date", self.run_release(ok=False))
        self.changelog.write_text(original.replace("[1.2.2]", "[1.2.3]"))
        self.assertIn("Duplicate", self.run_release(ok=False))
        self.changelog.write_text(original.replace("- New behavior.", ""))
        self.assertIn("must contain release notes", self.run_release(ok=False))

    def test_start_rejects_downgrade_and_allows_equal_version(self):
        original = self.manifest.read_text()
        newer = original.replace('"1.2.2"', '"1.2.10"')
        self.manifest.write_text(newer)
        self.assertIn("lower than package.json version", self.run_release(ok=False))
        self.assertEqual(self.manifest.read_text(), newer)
        self.manifest.write_text(original.replace('"1.2.2"', '"1.2.3"'))
        self.run_release()
        self.assertEqual(json.loads(self.manifest.read_text())["version"], "1.2.3")

    def test_legacy_and_current_tags_rejected(self):
        for tag in ("v1.2.3", "1.2.3", "Release-1.2.3"):
            self.git("tag", tag)
            self.assertIn("already exists", self.run_release(ok=False))
            self.git("tag", "-d", tag)

    def test_stable_allows_same_commit_annotated_remote_tag_only(self):
        self.run_release()
        self.git("add", "package.json")
        self.git("commit", "-m", "updated version")
        self.git("tag", "-a", "v1.2.3", "-m", "release")
        self.git("push", "origin", "refs/tags/v1.2.3")
        self.run_release("stable")
        self.assertIn("already exists", self.run_release("validate", ok=False))
        self.git("commit", "--allow-empty", "-m", "different commit")
        self.assertIn("targets another commit", self.run_release("stable", ok=False))

    def test_branch_and_config_validation(self):
        self.run_release()
        self.assertIn("branch does not match", self.run_release("validate", branch="release/1.2.4", ok=False))
        (self.repo / ".github/release-config.json").write_text('{"assetPath":"Assets/../Bad"}')
        self.assertIn("Invalid release config", self.run_release(ok=False))

    def test_publish_rejects_wrong_draft_notes_and_same_length_asset(self):
        artifact = self.root / "com.example.package.1.2.3.unitypackage"
        artifact.write_bytes(b"correct package")
        notes = "- Fix.\n"
        self.notes.write_text(notes)
        info = {"tag": "v1.2.3", "version": "1.2.3", "artifact_name": artifact.name}
        head = self.git("rev-parse", "HEAD")
        draft = {"name": info["tag"], "body": notes, "targetCommitish": head, "isDraft": True,
                 "isPrerelease": False, "assets": [{"name": artifact.name, "size": artifact.stat().st_size,
                                                   "digest": "sha256:" + hashlib.sha256(artifact.read_bytes()).hexdigest()}]}
        wrong_notes = dict(draft, body="- Other notes.\n")
        wrong_bytes = b"another package"
        self.assertEqual(len(wrong_bytes), artifact.stat().st_size)
        wrong_asset = dict(draft["assets"][0], digest="sha256:" + hashlib.sha256(wrong_bytes).hexdigest())
        for bad, message in ((wrong_notes, "notes differ"), (dict(draft, assets=[wrong_asset]), "digest differs")):
            with self.subTest(message=message), patch.object(RELEASE_HELPER, "view_release", side_effect=[None, bad]), \
                    patch.object(RELEASE_HELPER, "gh") as calls:
                with self.assertRaisesRegex(RELEASE_HELPER.ReleaseError, message):
                    RELEASE_HELPER.publish_release("Owner/Repo", info, self.notes, notes, head, None, artifact)
                self.assertFalse(any("--draft=false" in call.args for call in calls.call_args_list))
        published = dict(draft, isDraft=False)
        with patch.object(RELEASE_HELPER, "view_release", side_effect=[None, draft, published]), \
                patch.object(RELEASE_HELPER, "validate_tags", return_value=(head, head)), \
                patch.object(RELEASE_HELPER, "gh") as calls:
            RELEASE_HELPER.publish_release("Owner/Repo", info, self.notes, notes, head, None, artifact)
            self.assertTrue(any("--draft=false" in call.args for call in calls.call_args_list))

    def test_render_notes_links_hash_and_comparison_from_actual_package(self):
        artifact = self.root / "com.example.package.1.2.3.unitypackage"
        artifact.write_bytes(b"fixture package")
        info = {"tag": "v1.2.3", "version": "1.2.3", "artifact_name": artifact.name}
        notes = "### Fixed\n\n- Corrected behavior.\n"
        with patch.object(RELEASE_HELPER, "git", return_value="v1.2.2"):
            first = RELEASE_HELPER.render_notes("Owner/Repo", info, notes, artifact)
            self.assertEqual(first, RELEASE_HELPER.render_notes("Owner/Repo", info, notes, artifact))
        self.assertIn(f"releases/download/v1.2.3/{artifact.name}", first)
        self.assertIn("https://github.com/Owner/Repo.git#v1.2.3", first)
        self.assertIn("compare/v1.2.2...v1.2.3", first)
        self.assertIn(hashlib.sha256(artifact.read_bytes()).hexdigest() + "  " + artifact.name, first)
        self.assertIn(notes, first)
        with patch.object(RELEASE_HELPER, "git", return_value=""):
            self.assertNotIn("compare/", RELEASE_HELPER.render_notes("Owner/Repo", info, notes, artifact))
        artifact.write_bytes(b"")
        with self.assertRaisesRegex(RELEASE_HELPER.ReleaseError, "artifact"):
            RELEASE_HELPER.render_notes("Owner/Repo", info, notes, artifact)

    def test_publish_entrypoint_passes_rendered_notes_to_publication(self):
        info = self.run_release()
        self.git("add", "package.json")
        self.git("commit", "-m", "updated version")
        asset = self.root / info["artifact_name"]
        asset.write_bytes(b"fixture package")
        argv = ["release.py", "publish", "--branch", "release/1.2.3", "--notes", str(self.notes),
                "--artifact", str(asset)]
        cwd = Path.cwd()
        try:
            os.chdir(self.repo)
            with patch.dict(os.environ, self.env, clear=True), patch.object(sys, "argv", argv), \
                    patch.object(RELEASE_HELPER, "publish_release") as publish, patch("builtins.print"):
                RELEASE_HELPER.main()
            repository, published_info, notes_path, notes, _, _, artifact = publish.call_args.args
            self.assertEqual(repository, self.env["GITHUB_REPOSITORY"])
            self.assertEqual(published_info, info)
            self.assertEqual(notes_path, self.notes)
            self.assertEqual(artifact, asset)
            self.assertEqual(notes, self.notes.read_text())
            self.assertIn("## Download", notes)
            self.assertIn("## SHA-256", notes)
            self.assertIn("- New behavior.", notes)
            self.assertNotIn("Older behavior.", notes)
        finally:
            os.chdir(cwd)

    def test_draft_fallback_download_checks_exact_bytes(self):
        artifact = self.root / "com.example.package.1.2.3.unitypackage"
        artifact.write_bytes(b"correct package")
        notes = "- Fix.\n"
        draft = {"name": "v1.2.3", "body": notes, "isDraft": True, "isPrerelease": False,
                 "assets": [{"name": artifact.name, "size": artifact.stat().st_size}]}

        def download(content):
            def run(_repository, *args):
                target = Path(args[args.index("--dir") + 1]) / artifact.name
                target.write_bytes(content)
            return run

        with patch.object(RELEASE_HELPER, "gh", side_effect=download(b"another package")):
            with self.assertRaisesRegex(RELEASE_HELPER.ReleaseError, "content differs"):
                RELEASE_HELPER.verify_release("Owner/Repo", "v1.2.3", draft, artifact, notes, draft=True)
        with patch.object(RELEASE_HELPER, "gh", side_effect=download(artifact.read_bytes())):
            RELEASE_HELPER.verify_release("Owner/Repo", "v1.2.3", draft, artifact, notes, draft=True)

    def test_packer_rejects_visible_symlink_files_folders_and_meta(self):
        target_file = self.root / "target.txt"
        target_file.write_text("not part of package")
        target_folder = self.root / "target"
        target_folder.mkdir()
        target_meta = self.root / "target.meta"
        target_meta.write_text("guid: " + "a" * 32 + "\n")
        for index, (name, target) in enumerate((("main.cs", target_file), ("Folder", target_folder),
                                               ("main.cs.meta", target_meta))):
            with self.subTest(name=name):
                source = self.root / f"assets-{index}"
                source.mkdir()
                (source / name).symlink_to(target)
                archive = self.root / f"test-{index}.unitypackage"
                result = subprocess.run([sys.executable, "-I", str(SCRIPTS / "build-unitypackage.py"),
                                         str(source), "Assets/Example", str(archive)],
                                        capture_output=True, text=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("Symlink assets are not supported", result.stdout)
                self.assertFalse(archive.exists())

    def test_packer_ignores_upm_tilde_folders_and_meta(self):
        source = self.root / "assets"
        source.mkdir()
        file = source / "main.cs"
        file.write_text("public class Main {}")
        (source / "main.cs.meta").write_text("guid: " + "a" * 32 + "\n")
        for name in ("Documentation~", "Samples~"):
            ignored = source / name
            ignored.mkdir()
            (ignored / "no-meta.txt").write_text("ignored")
            (source / (name + ".meta")).write_text("guid: " + "b" * 32 + "\n")
        archive = self.root / "com.example.1.0.0.unitypackage"
        result = subprocess.run([sys.executable, "-I", str(SCRIPTS / "build-unitypackage.py"), str(source),
                                 "Assets/Example", str(archive)], capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        with tarfile.open(archive) as packed:
            path = packed.extractfile("a" * 32 + "/pathname")
            self.assertEqual(path.read(), b"Assets/Example/main.cs")
            self.assertEqual(len(packed.getmembers()), 4)


if __name__ == "__main__":
    unittest.main()
