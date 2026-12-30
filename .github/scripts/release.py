"""Prepare or validate a Unity package release from the newest CHANGELOG.md entry."""

import argparse
from datetime import date
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

VERSION_PART = r"(?:0|[1-9][0-9]*)"
VERSION = rf"{VERSION_PART}\.{VERSION_PART}\.{VERSION_PART}"
HEADING = re.compile(rf"^\[({VERSION})\] - ([0-9]{{4}}-[0-9]{{2}}-[0-9]{{2}})$")
PACKAGE_NAME = re.compile(r"[a-z0-9]+(?:[._-][a-z0-9]+)+")
REPOSITORY = re.compile(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+")
SHA = re.compile(r"[0-9a-f]{40}")


class ReleaseError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise ReleaseError(message)


def sections(text):
    result = []
    current = None
    fence = None
    for line in text.splitlines():
        match = re.match(r"^ {0,3}(`{3,}|~{3,})(.*)$", line)
        if fence:
            if match and match[1][0] == fence[0] and len(match[1]) >= len(fence) and not match[2].strip():
                fence = None
        elif match:
            fence = match[1]
        elif re.match(r"^##[ \t]+", line):
            current = []
            result.append((line[2:].strip(), current))
            continue
        if current is not None:
            current.append(line)
    return [(heading, "\n".join(lines).strip()) for heading, lines in result]


def has_notes(notes):
    without_comments = re.sub(r"<!--.*?-->", "", notes, flags=re.DOTALL)
    return any(line.strip() and not line.lstrip().startswith("#") and
               re.search(r"[^\s*_=~`-]", line) for line in without_comments.splitlines())


def read_changelog(path):
    version = notes = None
    seen = set()
    for index, (heading, body) in enumerate(sections(path.read_text(encoding="utf-8"))):
        if index == 0 and heading in ("[Unreleased]", "Unreleased"):
            require(not has_notes(body), "Unreleased has notes; move them into a dated release heading first.")
            continue
        match = HEADING.fullmatch(heading)
        require(match is not None, f"Invalid CHANGELOG.md heading: ## {heading}; expected ## [X.Y.Z] - YYYY-MM-DD")
        entry_version, entry_date = match.groups()
        try:
            date.fromisoformat(entry_date)
        except ValueError as exc:
            raise ReleaseError(f"Invalid release date: {entry_date}") from exc
        require(entry_version not in seen, f"Duplicate CHANGELOG.md version: {entry_version}")
        seen.add(entry_version)
        if version is None:
            version, notes = entry_version, body
    require(version is not None and has_notes(notes), "The newest dated CHANGELOG.md entry must contain release notes.")
    return version, notes + "\n"


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"Duplicate JSON field: {key}")
        result[key] = value
    return result


def read_json(text):
    return json.loads(text, object_pairs_hook=unique_object)


def member_spans(text):
    decoder = json.JSONDecoder(object_pairs_hook=unique_object)
    skip = lambda offset: re.match(r"\s*", text[offset:]).end() + offset
    pos = skip(0) + 1
    result = {}
    while text[skip(pos)] != "}":
        start = skip(pos)
        key, end = decoder.raw_decode(text, start)
        value_start = skip(skip(end) + 1)
        _, value_end = decoder.raw_decode(text, value_start)
        result[key] = (start, end, value_start, value_end)
        pos = skip(value_end)
        if text[pos] != ",":
            break
        pos += 1
    return result


def prepare_package(path, version, repository, update):
    text = path.read_bytes().decode("utf-8")
    package = read_json(text)
    require(isinstance(package, dict), "package.json must contain an object.")
    name = package.get("name")
    require(isinstance(name, str) and PACKAGE_NAME.fullmatch(name), "Invalid package.json name.")
    require(isinstance(package.get("version"), str), "package.json must contain a string version.")
    url = f"https://github.com/{repository}/releases/tag/v{version}"
    if not update:
        require(package["version"] == version, f"package.json version must equal {version}.")
        require(package.get("changelogUrl") == url, f"package.json changelogUrl must equal {url}.")
        return name

    current = re.fullmatch(rf"({VERSION})(?:-[A-Za-z0-9.-]+)?(?:\+[A-Za-z0-9.-]+)?", package["version"])
    require(current is not None, "Invalid current package.json version.")
    current_version = tuple(map(int, current[1].split(".")))
    release_version = tuple(map(int, version.split(".")))
    require(release_version >= current_version, "Newest changelog version is lower than package.json version.")

    fields = member_spans(text)
    _, _, version_start, version_end = fields["version"]
    replacement = json.dumps(version)
    changes = []
    if "changelogUrl" in fields:
        _, _, url_start, url_end = fields["changelogUrl"]
        changes.append((url_start, url_end, json.dumps(url)))
    else:
        key_start, key_end, _, _ = fields["version"]
        prefix = text[:key_start]
        whitespace = re.search(r"\s*$", prefix).group()
        colon = text[key_end:version_start]
        replacement += "," + whitespace + '"changelogUrl"' + colon + json.dumps(url)
    changes.append((version_start, version_end, replacement))
    for start, end, value in sorted(changes, reverse=True):
        text = text[:start] + value + text[end:]
    updated = read_json(text)
    require(updated["version"] == version and updated["changelogUrl"] == url, "Could not update package.json.")
    path.write_bytes(text.encode("utf-8"))
    return name


def read_asset_path(path):
    config = read_json(path.read_text(encoding="utf-8"))
    require(isinstance(config, dict), "Release config must contain an object.")
    asset_path = config.get("assetPath")
    require(isinstance(asset_path, str) and asset_path.startswith("Assets/"), "assetPath must be under Assets/.")
    require(all(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9 _.-]*", part) for part in asset_path.split("/")),
            "Invalid release config assetPath.")
    return asset_path


def git(*args, **kwargs):
    return subprocess.run(["git", *args], check=True, text=True, capture_output=True, **kwargs).stdout.strip()


def tag_targets(version):
    refs = [f"refs/tags/v{version}", f"refs/tags/{version}", f"refs/tags/Release-{version}"]
    wanted = refs + [ref + "^{}" for ref in refs]
    values = {}
    for line in git("ls-remote", "--tags", "origin", *wanted).splitlines():
        sha, ref = line.split("\t", 1)
        if ref in wanted:
            require(SHA.fullmatch(sha), "Invalid remote tag object ID.")
            values[ref] = sha
    result = {}
    for ref in refs:
        remote = values.get(ref + "^{}") or values.get(ref)
        check = subprocess.run(["git", "show-ref", "--verify", "--quiet", ref], capture_output=True)
        require(check.returncode in (0, 1), f"Could not read local tag {ref}.")
        local = git("rev-parse", f"{ref}^{{commit}}") if check.returncode == 0 else None
        require(not remote or not local or remote == local, f"Local and remote tag disagree: {ref}.")
        result[ref] = remote or local
    return result


def validate_tags(version, mode):
    targets = tag_targets(version)
    bare = targets[f"refs/tags/{version}"]
    tag = targets[f"refs/tags/v{version}"]
    require(not bare, f"Tag {version} already exists.")
    require(not targets[f"refs/tags/Release-{version}"], f"Tag Release-{version} already exists.")
    head = git("rev-parse", "HEAD")
    require(not tag or (mode == "stable" and tag == head), f"Tag v{version} already exists or targets another commit.")
    return head, tag


def release_info(args):
    repository = os.environ.get("GITHUB_REPOSITORY", "")
    require(REPOSITORY.fullmatch(repository), "Set GITHUB_REPOSITORY to owner/repository.")
    version, notes = read_changelog(Path("CHANGELOG.md"))
    prefix = "hotfix" if args.source == "master" else "release"
    branch = f"{prefix}/{version}" if args.mode == "start" else args.branch
    require(branch in (f"release/{version}", f"hotfix/{version}"), "Release branch does not match newest changelog version.")
    asset_path = read_asset_path(Path(".github/release-config.json"))
    head, tag_target = validate_tags(version, "stable" if args.mode == "publish" else args.mode)
    name = prepare_package(Path("package.json"), version, repository, args.mode == "start")
    info = {"version": version, "tag": f"v{version}", "branch": branch, "asset_path": asset_path,
            "artifact_name": f"{name}.{version}.unitypackage"}
    return repository, info, notes, head, tag_target


def gh(repository, *args, check=True):
    return subprocess.run(["gh", "release", *args, "--repo", repository], check=check,
                          text=True, capture_output=True)


def view_release(repository, tag):
    result = gh(repository, "view", tag, "--json", "assets,body,isDraft,isPrerelease,name,targetCommitish", check=False)
    if result.returncode == 0:
        return json.loads(result.stdout)
    require(result.stderr.strip() == "release not found", "Could not inspect existing GitHub Release: " + result.stderr.strip())
    return None


def validate_release_assets(release, artifact):
    assets = release["assets"]
    require(len(assets) == 1 and assets[0]["name"] == artifact.name and assets[0]["size"] == artifact.stat().st_size,
            "Existing release has different or missing assets.")
    return assets[0]


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as data:
        for chunk in iter(lambda: data.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def render_notes(repository, info, notes, artifact):
    tag = info["tag"]
    require(artifact.is_file() and not artifact.is_symlink() and artifact.name == info["artifact_name"] and
            artifact.stat().st_size > 0, "Missing or incorrectly named Unity package artifact.")
    base = f"https://github.com/{repository}"
    url = f"{base}/releases/download/{tag}/{artifact.name}"
    version = tuple(map(int, info["version"].split(".")))
    previous = next((candidate for candidate in git("tag", "--merged", "HEAD", "--sort=-version:refname").splitlines()
                     if re.fullmatch(rf"v{VERSION}", candidate) and
                     tuple(map(int, candidate[1:].split("."))) < version), None)
    body = [
        f"## Stable · Parley Unity {tag}",
        "",
        "For Unity 6000.0 and later. See the [installation guide](" + base + "/tree/" + tag + "#getting-started) for provider requirements.",
        "",
        "## Download",
        "",
        "| Installation method | Package |",
        "| --- | --- |",
        f"| Unity Package Manager (Git URL) | `{base}.git#{tag}` |",
        f"| Unity package import | [{artifact.name}]({url}) |",
        "",
        "The Unity Package Manager resolves dependencies automatically. A manual unitypackage import also requires `com.unity.nuget.newtonsoft-json` in the target project.",
        "",
        "## SHA-256",
        "",
        "```text",
        f"{sha256(artifact)}  {artifact.name}",
        "```",
        "",
        "## Changelog",
        "",
        notes.rstrip(),
    ]
    if previous:
        body.extend(["", f"**Full comparison:** [{previous}...{tag}]({base}/compare/{previous}...{tag})"])
    return "\n".join(body) + "\n"


def verify_release(repository, tag, release, artifact, notes, draft=False):
    expected_state = "draft" if draft else "published"
    require(release["isDraft"] == draft and not release["isPrerelease"], f"Release is not a stable {expected_state} release.")
    require(release["name"] == tag and (release.get("body") or "").rstrip("\r\n") == notes.rstrip("\r\n"),
            "Release title or notes differ from the generated changelog and download description.")
    asset = validate_release_assets(release, artifact)
    digest = asset.get("digest")
    expected_digest = "sha256:" + sha256(artifact)
    if digest:
        require(digest == expected_digest, "Release asset digest differs.")
    else:
        with tempfile.TemporaryDirectory(prefix="verify-unity-release-") as temp:
            gh(repository, "download", tag, "--pattern", artifact.name, "--dir", temp)
            downloaded = Path(temp, artifact.name)
            require(downloaded.is_file() and sha256(downloaded) == expected_digest[7:],
                    "Release asset content differs.")


def publish_release(repository, info, notes_path, notes, head, tag_target, artifact):
    tag = info["tag"]
    require(artifact.is_file() and artifact.name == info["artifact_name"] and artifact.stat().st_size > 0,
            "Missing or incorrectly named Unity package artifact.")
    existing = view_release(repository, tag)
    if existing and not existing["isDraft"]:
        require(tag_target == head, "Published release does not target this commit.")
        verify_release(repository, tag, existing, artifact, notes)
        return
    if existing:
        require(existing["targetCommitish"] == head, "Draft release targets another commit.")
        require(all(asset["name"] == artifact.name for asset in existing["assets"]), "Draft release has unexpected assets.")
    else:
        args = ["create", tag, "--draft", "--target", head, "--title", tag, "--notes-file", str(notes_path)]
        if tag_target:
            args.append("--verify-tag")
        gh(repository, *args)
    gh(repository, "edit", tag, "--title", tag, "--notes-file", str(notes_path), "--prerelease=false")
    gh(repository, "upload", tag, str(artifact), "--clobber")
    draft = view_release(repository, tag)
    require(draft is not None and draft["isDraft"] and draft["targetCommitish"] == head, "Draft release changed unexpectedly.")
    verify_release(repository, tag, draft, artifact, notes, draft=True)
    validate_tags(info["version"], "stable")
    gh(repository, "edit", tag, "--draft=false", "--prerelease=false", "--latest")
    _, published_tag = validate_tags(info["version"], "stable")
    require(published_tag == head, "Published tag does not target this commit.")
    release = view_release(repository, tag)
    require(release is not None, "Published release not found.")
    verify_release(repository, tag, release, artifact, notes)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("start", "validate", "stable", "publish"))
    parser.add_argument("--source", choices=("develop", "master"))
    parser.add_argument("--branch")
    parser.add_argument("--notes", required=True, type=Path)
    parser.add_argument("--artifact", type=Path)
    args = parser.parse_args()
    require(args.mode != "start" or args.source is not None, "--source is required for release start.")
    require(args.mode != "publish" or args.artifact is not None, "--artifact is required for publication.")
    repository, info, notes, head, tag_target = release_info(args)
    if args.mode == "publish":
        notes = render_notes(repository, info, notes, args.artifact)
    args.notes.write_text(notes, encoding="utf-8")
    if args.mode == "publish":
        publish_release(repository, info, args.notes, notes, head, tag_target, args.artifact)
    output_path = os.environ.get("GITHUB_OUTPUT")
    if output_path:
        with open(output_path, "a", encoding="utf-8") as output:
            for name, value in info.items():
                output.write(f"{name}={value}\n")
    print(json.dumps(info))


if __name__ == "__main__":
    try:
        main()
    except (ReleaseError, OSError, ValueError, subprocess.CalledProcessError) as exc:
        message = str(exc)
        if isinstance(exc, subprocess.CalledProcessError) and exc.stderr:
            message += ": " + exc.stderr.strip()
        raise SystemExit("Release failed: " + message)
