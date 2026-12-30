#!/usr/bin/env python3
import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("prepare_ci", Path(__file__).with_name("prepare-ci.py"))
ci = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ci)


class PrepareTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        subprocess.run(["git", "init", "-q", str(self.root)], check=True)
        self.write_json("package.json", {
            "name": "com.example.test", "unity": "6000.0",
            "dependencies": {"com.unity.purchasing": "5.3.1"},
        })

    def write(self, path, content):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8")

    def write_json(self, path, value):
        self.write(path, json.dumps(value))

    def stage(self):
        subprocess.run(["git", "add", "--all"], cwd=self.root, check=True)

    def make_tests(self, folder, editor=False, constraints=None, version_defines=None, source="[Test] void Works() {}"):
        self.write_json(f"{folder}/test.asmdef", {
            "name": folder, "includePlatforms": ["Editor"] if editor else [],
            "precompiledReferences": ["nunit.framework.dll"],
            "defineConstraints": constraints or ["UNITY_INCLUDE_TESTS"],
            "versionDefines": version_defines or [],
        })
        self.write(f"{folder}/Fixture.cs", source)

    def test_detect_edit_and_play_excluding_comments_optional_and_samples(self):
        self.make_tests("Tests/Edit", True)
        self.make_tests("Tests/Play")
        self.make_tests("Tests/Optional", constraints=["UNITY_INCLUDE_TESTS", "UNITY_INCLUDE_PERFORMANCE_TESTS"])
        self.make_tests("Samples~/Tests", constraints=["UNKNOWN_FEATURE"])
        self.make_tests("Tests/Comments", source="// [Test] void NotTest() {}\n" + 'var s = "[Test]";')
        self.stage()
        self.assertEqual(ci.detect_modes(self.root, ci.setup_info(self.root)), ["editmode", "playmode"])

    def test_detect_attribute_lists_but_not_attribute_argument_names(self):
        self.make_tests("Tests/Edit", True, source='[Category("Smoke"), Test] void Works() {}')
        self.make_tests("Tests/Play", source='[Category("A"), Description("B"), NUnit.Framework.TestCase(1, 2)] void Works(int a, int b) {}')
        self.make_tests("Tests/Ignored", source='[Category(Foo(1, Test)), Description("Test")] void NotATest() {}')
        self.stage()
        self.assertEqual(ci.detect_modes(self.root, ci.setup_info(self.root)), ["editmode", "playmode"])
        self.assertFalse(ci.has_test_method(self.root / "Tests/Ignored/Fixture.cs"))

    def test_git_urls_require_pinned_credential_free_revisions(self):
        valid = [
            "https://github.com/example/pkg.git#v1.1.1",
            "https://github.com/example/pkg.git?path=/Packages/pkg#1.1.1-beta.2+build.1",
            "https://github.com/example/pkg.git#" + "a" * 40,
        ]
        invalid = [
            "http://github.com/example/pkg.git#v1.1.1",
            "https://github.com/example/pkg.git#",
            "https://github.com/example/pkg.git#develop",
            "https://github.com/example/pkg.git#abc123",
            "https://alice:secret@github.com/example/pkg.git#v1.1.1",
            "https://@github.com/example/pkg.git#v1.1.1",
            "https://github.com/example/pkg.git?token=secret#v1.1.1",
            "https:///example/pkg.git#v1.1.1",
        ]
        for url in valid:
            with self.subTest(url=url):
                ci.validate_git_url("com.example.pkg", url)
        for url in invalid:
            with self.subTest(url=url):
                with self.assertRaisesRegex(ValueError, "credential-free HTTPS URL"):
                    ci.validate_git_url("com.example.pkg", url)

    def test_required_define_and_version_define(self):
        self.make_tests("Tests/Edit", True, ["UNITY_INCLUDE_TESTS", "CUSTOM_FEATURE", "TEST_FRAMEWORK"], [
            {"name": "com.unity.test-framework", "expression": "[1.1.0,2.0.0)", "define": "TEST_FRAMEWORK"},
        ])
        self.stage()
        with self.assertRaisesRegex(ValueError, "CUSTOM_FEATURE"):
            ci.detect_modes(self.root, ci.setup_info(self.root))
        self.write_json(".github/ci-config.json", {"defines": ["CUSTOM_FEATURE"]})
        self.stage()
        self.assertEqual(ci.detect_modes(self.root, ci.setup_info(self.root)), ["editmode"])

    def test_no_tests_and_explicit_override(self):
        self.stage()
        self.assertEqual(ci.detect_modes(self.root, ci.setup_info(self.root)), [])
        self.make_tests("Tests/Edit", True)
        self.make_tests("Tests/Play")
        self.write_json(".github/ci-config.json", {"testModes": ["playmode"]})
        self.stage()
        with self.assertRaisesRegex(ValueError, "omit eligible test modes"):
            ci.detect_modes(self.root, ci.setup_info(self.root))
        self.write_json(".github/ci-config.json", {"testModes": ["editmode", "playmode"]})
        self.assertEqual(ci.detect_modes(self.root, ci.setup_info(self.root)), ["editmode", "playmode"])

    def test_prepare_copies_tracked_assets_and_configures_dependencies(self):
        self.write("Runtime/Thing.cs", "class Thing {}")
        self.write("Runtime/Thing.cs.meta", "guid: example")
        self.write("Documentation~/Example.cs", "not a source")
        self.write("Documentation~.meta", "guid: documentation")
        self.write("Samples~.meta", "guid: samples")
        self.write_json(".github/ci-config.json", {
            "defines": ["CUSTOM_FEATURE"],
            "dependencies": {"com.unity.inputsystem": "1.19.0", "com.dtech.blackboard": "1.1.1"},
            "gitDependencies": {"com.dtech.blackboard": "https://github.com/example/blackboard.git#v1.1.1"},
        })
        self.stage()
        self.write("Runtime/Untracked.cs", "not checked out")
        path = self.root / "project"
        ci.prepare(self.root, path, ci.setup_info(self.root))
        self.assertTrue((path / "Assets/sources/Runtime/Thing.cs.meta").is_file())
        self.assertFalse((path / "Assets/sources/Runtime/Untracked.cs").exists())
        self.assertFalse((path / "Assets/sources/Documentation~").exists())
        self.assertFalse((path / "Assets/sources/Documentation~.meta").exists())
        self.assertFalse((path / "Assets/sources/Samples~.meta").exists())
        self.assertFalse((path / "Assets/sources/.github").exists())
        dependencies = ci.read_json(path / "Packages/manifest.json")["dependencies"]
        self.assertEqual(dependencies["com.unity.purchasing"], "5.3.1")
        self.assertEqual(dependencies["com.unity.test-framework"], "1.6.0")
        self.assertEqual(dependencies["com.unity.inputsystem"], "1.19.0")
        self.assertEqual(dependencies["com.dtech.blackboard"], "https://github.com/example/blackboard.git#v1.1.1")
        self.assertIn("Standalone: CUSTOM_FEATURE", (path / "ProjectSettings/ProjectSettings.asset").read_text())
        self.assertIn("6000.0.63f1", (path / "ProjectSettings/ProjectVersion.txt").read_text())
        with self.assertRaisesRegex(ValueError, "already exists"):
            ci.prepare(self.root, path, ci.setup_info(self.root))

    def test_legacy_editor_version_and_override_minimum(self):
        self.write_json("package.json", {"name": "com.example.test", "unity": "2022.3"})
        self.assertEqual(ci.setup_info(self.root)[0], "2022.3.62f2")
        self.assertEqual(ci.setup_info(self.root)[-1]["com.unity.test-framework"], "1.1.33")
        self.write_json("package.json", {"name": "com.example.test", "unity": "6000.0"})
        self.write_json(".github/ci-config.json", {"unityVersion": "2022.3.62f2"})
        with self.assertRaisesRegex(ValueError, "below"):
            ci.setup_info(self.root)

    def test_orphan_test_methods_do_not_disappear(self):
        self.write("Tests/Orphan.cs", "[Test] void Works() {}")
        self.stage()
        with self.assertRaisesRegex(ValueError, "without a tracked assembly"):
            ci.detect_modes(self.root, ci.setup_info(self.root))

    def test_verify_requires_actual_execution(self):
        results = self.root / "artifacts"
        results.mkdir()
        with self.assertRaisesRegex(ValueError, "No Unity test results"):
            ci.verify_results(results)
        file = results / "editmode-results.xml"
        file.write_text(
            '<test-run total="1" skipped="1" failed="0" result="Skipped:Ignored">'
            '<test-case result="Skipped" label="Ignored" /></test-run>'
        )
        with self.assertRaisesRegex(ValueError, "ran no tests"):
            ci.verify_results(results)
        file.write_text('<test-run total="1" skipped="0" failed="1" result="Failed" />')
        with self.assertRaisesRegex(ValueError, "failed=1"):
            ci.verify_results(results)
        file.write_text('<test-run total="1" skipped="0" failed="0" result="Failed" />')
        with self.assertRaisesRegex(ValueError, "result=Failed"):
            ci.verify_results(results)
        file.write_text(
            '<test-run total="1" failed="0" result="Passed">'
            '<test-case result="Passed" /></test-run>'
        )
        ci.verify_results(results)

    def test_verify_accepts_mixed_ignored_nunit_results(self):
        results = self.root / "artifacts"
        results.mkdir()
        file = results / "editmode-results.xml"
        for root_result in ("Passed", "Skipped:Ignored"):
            with self.subTest(root_result=root_result):
                file.write_text(
                    f'<test-run total="3" passed="2" skipped="1" failed="0" inconclusive="0" result="{root_result}">'
                    '<test-suite result="Skipped" label="Ignored" total="3" passed="2" skipped="1" failed="0">'
                    '<test-case result="Passed" /><test-case result="Passed" />'
                    '<test-case result="Skipped" label="Ignored"><reason><message>Platform only</message></reason></test-case>'
                    '</test-suite></test-run>'
                )
                ci.verify_results(results)

    def test_verify_rejects_unexpected_results_and_inconsistent_counts(self):
        results = self.root / "artifacts"
        results.mkdir()
        file = results / "editmode-results.xml"
        valid = (
            '<test-run total="2" passed="1" skipped="1" failed="0" inconclusive="0" result="Skipped:Ignored">'
            '<test-suite result="Skipped" label="Ignored" total="2" passed="1" skipped="1" failed="0">'
            '<test-case result="Passed" /><test-case result="Skipped" label="Ignored" />'
            '</test-suite></test-run>'
        )
        invalid = (
            valid.replace('total="2"', 'total="3"', 1),
            valid.replace('passed="1"', 'passed="2"', 1),
            valid.replace('skipped="1"', 'skipped="-1"', 1),
            valid.replace('failed="0"', 'failed="1"', 1),
            valid.replace('inconclusive="0"', 'inconclusive="1"', 1),
            valid.replace('failed="0"', 'failed="0" errors="1"', 1),
            valid.replace('failed="0" ', '', 1),
            valid.replace('total="2"', 'total="nope"', 1),
            valid.replace('failed="0">', 'failed="1">', 1),
            valid.replace('result="Skipped:Ignored"', 'result="Inconclusive"', 1),
            valid.replace('label="Ignored" />', 'label="Explicit" />'),
            valid.replace('label="Ignored" />', 'label="Error" />'),
            valid.replace('<test-case result="Passed" />', '<test-case result="Failed" />'),
            valid.replace('<test-case result="Passed" />', '<test-case result="Inconclusive" />'),
            valid.replace('<test-case result="Passed" />', '<test-case result="Passed"><failure /></test-case>'),
            valid.replace('<test-case result="Passed" />', ''),
            valid.replace('total="2" passed="1" skipped="1" failed="0">', 'total="3" passed="1" skipped="1" failed="0">'),
            '<test-run total="1" passed="1" skipped="0" failed="0" result="Skipped:Ignored">'
            '<test-case result="Passed" /></test-run>',
            '<test-run total="1" passed="1" failed="0" result="Passed" />',
            '<test-run total="-1" failed="0" result="Passed" />',
        )
        for xml in invalid:
            with self.subTest(xml=xml):
                file.write_text(xml)
                with self.assertRaises(ValueError):
                    ci.verify_results(results)


if __name__ == "__main__":
    unittest.main()
