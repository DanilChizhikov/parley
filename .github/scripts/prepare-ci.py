#!/usr/bin/env python3
"""Detect Unity test modes, prepare an isolated CI project, or verify test results."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from urllib.parse import parse_qsl, urlsplit
import xml.etree.ElementTree as ET

MODES = ("editmode", "playmode")
VERSIONS = {
    "2022.3": ("2022.3.62f2", "1.1.33", "1.0.0", 26),
    "6000.0": ("6000.0.63f1", "1.6.0", "2.0.0", 28),
}
MODULES = """
ai androidjni animation assetbundle audio cloth director imageconversion imgui jsonserialize particlesystem physics
physics2d screencapture terrain terrainphysics tilemap ui uielements umbra unityanalytics unitywebrequest
unitywebrequestassetbundle unitywebrequestaudio unitywebrequesttexture unitywebrequestwww vehicles video vr wind xr
""".split()
OPTIONAL_DEFINES = {
    "UNITY_INCLUDE_PERFORMANCE_TESTS",
    "LINKGUARD_ZENJECT_ENABLED",
    "LINKGUARD_ADDRESSABLES_ENABLED",
}
IGNORED_ROOTS = {
    "Library", "Logs", "Temp", "UserSettings", "obj", "bin", "artifacts", "TestResults", "Build", "Builds",
}
TEST_ATTRIBUTE = re.compile(
    r"\s*(?:method\s*:\s*)?(?:(?:global::)?(?:NUnit\.Framework|UnityEngine\.TestTools)\.)?"
    r"(?:Test|UnityTest|TestCase|TestCaseSource|Theory)(?:Attribute)?\s*(?:\(|$)"
)
ATTRIBUTE_DELIMITER = re.compile(r"[\[\](){},]")
COMMENTS = re.compile(r'//[^\n]*|/\*[\s\S]*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'')
SYMBOL = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
UNITY_VERSION = re.compile(r"(\d+\.\d+)\.\d+[abfp]\d+")
SEMVER = re.compile(r"(\d+)\.(\d+)\.(\d+)(?:[-+][0-9A-Za-z.-]+)?")
GIT_REVISION = re.compile(
    r"(?:[0-9a-fA-F]{40}|v?(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)"
    r"(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)"
)


def fail(message):
    raise ValueError(message)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write_json(path, data):
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def require_string_list(config, key, default=()):
    values = config.get(key, list(default))
    if not isinstance(values, list) or not all(isinstance(value, str) for value in values):
        fail(f"{key} must be a string array")
    return values


def require_string_map(config, key):
    values = config.get(key, {})
    if not isinstance(values, dict) or not all(
        isinstance(name, str) and isinstance(value, str) and name and value for name, value in values.items()
    ):
        fail(f"{key} must map nonempty package names to nonempty strings")
    return values


def read_config(root):
    path = root / ".github" / "ci-config.json"
    config = read_json(path) if path.is_file() else {}
    if not isinstance(config, dict):
        fail("ci-config.json must contain an object")
    allowed = {"unityVersion", "dependencies", "gitDependencies", "defines", "optionalDefines", "testModes"}
    if set(config) - allowed:
        fail(f"Unknown CI configuration keys: {', '.join(sorted(set(config) - allowed))}")
    for key in ("defines", "optionalDefines"):
        for symbol in require_string_list(config, key):
            if not SYMBOL.fullmatch(symbol):
                fail(f"Invalid symbol {symbol!r} in {key}")
    require_string_map(config, "dependencies")
    require_string_map(config, "gitDependencies")
    if "testModes" in config:
        values = require_string_list(config, "testModes")
        if len(set(values)) != len(values) or set(values) - set(MODES):
            fail("testModes must contain distinct editmode/playmode values")
    return config


def validate_git_url(name, url):
    message = f"gitDependencies override must be a credential-free HTTPS URL pinned to a version tag or full SHA: {name}"
    if any(character.isspace() or ord(character) < 32 or character == "\\" for character in url):
        fail(message)
    try:
        parsed = urlsplit(url)
        _ = parsed.port
        query = parse_qsl(parsed.query, keep_blank_values=True, strict_parsing=True)
    except ValueError:
        fail(message)
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or "%" in parsed.netloc
        or parsed.username is not None
        or parsed.password is not None
        or not parsed.path.strip("/")
        or not GIT_REVISION.fullmatch(parsed.fragment)
        or len(query) > 1
        or any(key != "path" or not value.startswith("/") or ".." in value.split("/") for key, value in query)
    ):
        fail(message)


def setup_info(root):
    package = read_json(root / "package.json")
    config = read_config(root)
    minimum = package.get("unity")
    version = config.get("unityVersion")
    if version is None:
        if minimum not in VERSIONS:
            fail(f"No default CI editor for Unity {minimum!r}; configure unityVersion")
        version = VERSIONS[minimum][0]
    if not isinstance(version, str) or not UNITY_VERSION.fullmatch(version):
        fail(f"Invalid Unity editor version: {version!r}")
    family = UNITY_VERSION.fullmatch(version).group(1)
    if family not in VERSIONS:
        fail(f"No test-framework baseline for Unity {family}")
    if minimum and tuple(map(int, family.split("."))) < tuple(map(int, minimum.split("."))):
        fail(f"Editor {version} is below the package minimum Unity {minimum}")
    if minimum == family and package.get("unityRelease"):
        def release_parts(value):
            match = re.fullmatch(r"(\d+)([abfp])(\d+)", value)
            if match is None:
                fail(f"Invalid unityRelease value {value!r}")
            return int(match[1]), "abfp".index(match[2]), int(match[3])

        if release_parts(version[len(family) + 1:]) < release_parts(package["unityRelease"]):
            fail(f"Editor {version} is below the package minimum {family}.{package['unityRelease']}")
    _, framework, ugui, settings_version = VERSIONS[family]
    dependencies = {f"com.unity.modules.{module}": "1.0.0" for module in MODULES}
    if family == "6000.0":
        dependencies["com.unity.modules.accessibility"] = "1.0.0"
    dependencies.update({"com.unity.test-framework": framework, "com.unity.ugui": ugui})
    dependencies.update(require_string_map(package, "dependencies"))
    dependencies.update(require_string_map(config, "dependencies"))
    # Version defines use the package's original version; the manifest can resolve it from a public Git URL.
    manifest = dict(dependencies)
    git_dependencies = require_string_map(config, "gitDependencies")
    for name, url in git_dependencies.items():
        if name not in dependencies:
            fail(f"gitDependencies override has no versioned dependency: {name}")
        validate_git_url(name, url)
        manifest[name] = url
    return version, family, settings_version, config, dependencies, manifest


def tracked_sources(root):
    tracked = subprocess.check_output(["git", "ls-files", "-z"], cwd=root)
    for raw in tracked.split(b"\0"):
        if not raw:
            continue
        relative = Path(os.fsdecode(raw))
        if any(part.startswith(".") or part.endswith(("~", "~.meta")) for part in relative.parts):
            continue
        if relative.parts[0] in IGNORED_ROOTS:
            continue
        path = root / relative
        if path.is_symlink() or not path.is_file():
            fail(f"Tracked package source is missing or not a regular file: {relative}")
        yield relative


def test_assembly(assembly):
    references = assembly.get("references", [])
    return (
        "nunit.framework.dll" in assembly.get("precompiledReferences", [])
        or "TestAssemblies" in assembly.get("optionalUnityReferences", [])
        or "UNITY_INCLUDE_TESTS" in assembly.get("defineConstraints", [])
        or "UnityEngine.TestRunner" in references
        or "UnityEditor.TestRunner" in references
    )


def semver(value):
    match = SEMVER.fullmatch(value)
    return tuple(map(int, match.groups())) if match else None


def version_matches(value, expression):
    actual = semver(value)
    if actual is None:
        return False
    if not expression.strip():
        return True
    expression = expression.strip()
    exact = re.fullmatch(r"\[([^,\]]+)\]", expression)
    if exact:
        return actual == semver(exact[1])
    lower = semver(expression)
    if lower is not None:
        return actual >= lower
    interval = re.fullmatch(r"([\[(])\s*([^,]*)\s*,\s*([^\])]*?)\s*([\])])", expression)
    if interval:
        left, right = interval[2].strip(), interval[3].strip()
        low, high = semver(left), semver(right)
        if (left and low is None) or (right and high is None):
            fail(f"Unsupported version define range {expression!r}")
        return (not left or actual > low or (actual == low and interval[1] == "[")) and (
            not right or actual < high or (actual == high and interval[4] == "]")
        )
    fail(f"Unsupported version define expression {expression!r}")


def active_symbols(assembly, version, dependencies, config):
    symbols = {"UNITY_INCLUDE_TESTS", "UNITY_EDITOR", "UNITY_EDITOR_LINUX", "UNITY_STANDALONE", "UNITY_STANDALONE_LINUX"}
    symbols.update(require_string_list(config, "defines"))
    for rule in assembly.get("versionDefines", []):
        resource = rule.get("name")
        value = dependencies.get(resource)
        if resource == "Unity":
            value = re.sub(r"[abfp]\d+$", "", version)
        if value is not None and version_matches(value, rule.get("expression", "")):
            symbols.add(rule["define"])
    return symbols


def unsatisfied_constraints(assembly, symbols):
    unsatisfied = []
    for constraint in assembly.get("defineConstraints", []):
        alternatives = [symbol.strip() for symbol in constraint.split("||")]
        matches = []
        for rule in alternatives:
            symbol = rule.removeprefix("!")
            if not SYMBOL.fullmatch(symbol):
                fail(f"Unsupported define constraint: {constraint!r}")
            matches.append((symbol not in symbols) if rule.startswith("!") else (symbol in symbols))
        if not any(matches):
            unsatisfied.append(constraint)
    return unsatisfied


def source_assembly(path, assemblies):
    for directory in path.parents:
        if directory in assemblies:
            return assemblies[directory]
    return None


def has_test_method(path):
    code = COMMENTS.sub(" ", path.read_text(encoding="utf-8-sig", errors="replace"))
    # Only top-level commas belong to an attribute list, not its arguments.
    for opening in re.finditer(r"\[", code):
        base = item_start = opening.end()
        depth = 0
        for delimiter in ATTRIBUTE_DELIMITER.finditer(code, base):
            index = delimiter.start()
            token = delimiter.group()
            if token in "[({":
                depth += 1
            elif token in ",]" and depth == 0:
                if TEST_ATTRIBUTE.match(code[item_start:index]):
                    return True
                if token == "]":
                    break
                item_start = index + 1
            elif token in "])}":
                depth -= 1
                if depth < 0:
                    break
    return False


def detect_modes(root, info):
    version, _, _, config, dependencies, _ = info
    tracked = list(tracked_sources(root))
    assemblies = {}
    for relative in tracked:
        if relative.suffix == ".asmdef":
            if relative.parent in assemblies:
                fail(f"Multiple assembly definitions in {relative.parent}")
            assemblies[relative.parent] = relative
    found = {}
    eligible = set()
    for relative in tracked:
        if relative.suffix == ".cs" and has_test_method(root / relative):
            asmdef = source_assembly(relative, assemblies)
            if asmdef is not None:
                found[asmdef] = found.get(asmdef, 0) + 1
            elif any(part.lower() in ("tests", "test") for part in relative.parts[:-1]):
                fail(f"{relative}: test method found without a tracked assembly definition")
    optional = OPTIONAL_DEFINES | set(require_string_list(config, "optionalDefines"))
    for relative in sorted(assemblies.values()):
        assembly = read_json(root / relative)
        if not test_assembly(assembly):
            if relative in found:
                fail(f"{relative}: test methods found in an assembly not configured for tests")
            continue
        if relative not in found:
            print(f"{relative}: no test method attributes")
            continue
        symbols = active_symbols(assembly, version, dependencies, config)
        unmet = unsatisfied_constraints(assembly, symbols)
        if unmet:
            if all(not constraint.startswith("!") and constraint in optional for constraint in unmet):
                print(f"{relative}: optional constraints not enabled: {', '.join(unmet)}")
                continue
            fail(f"{relative}: required test constraints not enabled: {', '.join(unmet)}")
        included = assembly.get("includePlatforms", [])
        excluded = assembly.get("excludePlatforms", [])
        if included == ["Editor"]:
            mode = "editmode"
        elif not included or "Editor" in included:
            if "Editor" in excluded:
                fail(f"{relative}: Editor excluded; configure a suitable platform runner")
            mode = "playmode"
        else:
            fail(f"{relative}: platform-limited tests need explicit runner support: {included}")
        print(f"{relative}: {mode}, {found[relative]} test source file(s)")
        eligible.add(mode)
    if "testModes" in config:
        requested = set(config["testModes"])
        if requested - eligible:
            fail(f"Configured test modes have no eligible tests: {', '.join(sorted(requested - eligible))}")
        if eligible - requested:
            fail(f"Configured testModes omit eligible test modes: {', '.join(sorted(eligible - requested))}")
    return [mode for mode in MODES if mode in eligible]


def prepare(root, project, info):
    version, _, settings_version, config, dependencies, manifest = info
    for name in dependencies:
        if name.startswith(("com.dtech.", "com.danilchizhikov.")) and name not in config.get("gitDependencies", {}):
            fail(f"Public Git dependency override required in ci-config.json: {name}")
    if project.exists():
        fail(f"CI project already exists: {project}")
    sources = list(tracked_sources(root))
    assets = project / "Assets" / "sources"
    settings = project / "ProjectSettings"
    packages = project / "Packages"
    for directory in (assets, settings, packages):
        directory.mkdir(parents=True)
    for relative in sources:
        destination = assets / relative
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(root / relative, destination)
    write_json(packages / "manifest.json", {"dependencies": manifest})
    (settings / "ProjectVersion.txt").write_text(f"m_EditorVersion: {version}\n", encoding="utf-8")
    defines = require_string_list(config, "defines")
    if defines:
        yaml = (
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n"
            f"  m_ObjectHideFlags: 0\n  serializedVersion: {settings_version}\n"
            "  productName: Unity Package CI\n  scriptingDefineSymbols:\n"
            f"    Standalone: {';'.join(sorted(set(defines)))}\n"
        )
        (settings / "ProjectSettings.asset").write_text(yaml, encoding="utf-8")
    print(f"Prepared Unity {version} project with {len(sources)} tracked package files")


def nunit_outcome(node):
    result, label = node.get("result"), node.get("label")
    if result == "Passed" and not label:
        return "passed"
    if result == "Skipped" and label == "Ignored":
        return "skipped"
    if result == "Skipped:Ignored" and label in (None, "", "Ignored"):
        return "skipped"
    return None


def verify_results(directory):
    files = sorted(directory.rglob("*-results.xml"))
    if not files:
        fail(f"No Unity test results XML produced in {directory}")
    executed = 0
    for path in files:
        run = ET.parse(path).getroot()
        if run.tag != "test-run":
            fail(f"{path}: expected NUnit test-run result")
        # Unity's older NUnit adapter can propagate Ignored to the run and suites
        # even when other tests passed. Verify the actual leaf outcomes instead.
        aggregates = [run, *run.iter("test-suite")]
        cases = list(run.iter("test-case"))
        for node in [*aggregates, *cases]:
            failed = int(node.get("failed", "0"))
            inconclusive = int(node.get("inconclusive", "0"))
            errors = int(node.get("errors", "0"))
            if (
                nunit_outcome(node) is None or failed or inconclusive or errors
                or node.find("failure") is not None
            ):
                fail(
                    f"{path}: test result={node.get('result')}, label={node.get('label')}, "
                    f"failed={failed}, inconclusive={inconclusive}, errors={errors}"
                )
        for node in aggregates:
            outcomes = [nunit_outcome(case) for case in node.iter("test-case")]
            counts = {"total": len(outcomes), "passed": outcomes.count("passed"), "skipped": outcomes.count("skipped")}
            if node is run and ("total" not in node.attrib or "failed" not in node.attrib):
                fail(f"{path}: missing NUnit counts")
            for key, expected in counts.items():
                if key in node.attrib or (node is run and key == "skipped"):
                    if int(node.get(key, "0")) != expected:
                        fail(f"{path}: inconsistent NUnit {key} count")
            if nunit_outcome(node) == "skipped" and counts["skipped"] == 0:
                fail(f"{path}: ignored NUnit result without skipped tests")
        passed = sum(nunit_outcome(case) == "passed" for case in cases)
        skipped = len(cases) - passed
        print(f"{path}: total={len(cases)}, skipped={skipped}, executed={passed}")
        executed += passed
    if executed == 0:
        fail("Detected test mode ran no tests; check compilation and assembly constraints")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=("detect", "prepare", "verify"))
    parser.add_argument("path", type=Path)
    parser.add_argument("--project", type=Path)
    args = parser.parse_args()
    if args.command == "verify":
        verify_results(args.path)
        return
    root = args.path.resolve()
    info = setup_info(root)
    if args.command == "detect":
        modes = json.dumps(detect_modes(root, info))
        result = f"unity-version={info[0]}\nmodes={modes}\n"
        print(result, end="")
        if os.environ.get("GITHUB_OUTPUT"):
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                output.write(result)
    else:
        if args.project is None:
            fail("prepare requires --project")
        prepare(root, args.project.resolve(), info)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, ET.ParseError, subprocess.CalledProcessError) as error:
        print(f"::error::{error}", file=sys.stderr)
        sys.exit(1)
