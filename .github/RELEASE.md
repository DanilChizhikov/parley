# Unity package releases

The first dated version in `CHANGELOG.md` is the release version, and the Markdown below that heading supplies the release changelog. The published description adds installation links, SHA-256 of the built artifact and a comparison link when an earlier version tag is an ancestor. Do not enter the version or notes in GitHub Actions or edit `package.json` manually for a release.

```markdown
## [1.2.3] - 2026-12-25

### Fixed

- Describe the user-facing improvement.
```

Use a real calendar date and a unique `X.Y.Z` version. An optional empty `## [Unreleased]` section above the release is allowed. Move any unreleased notes to the dated release section before running the workflow. Existing tags `vX.Y.Z`, `X.Y.Z` or `Release-X.Y.Z` cannot be reused for a new release.

## Setup

- Set `.github/release-config.json` to the path where the package assets are imported, for example `{"assetPath":"Assets/Parley"}`. The artifact name is derived from `package.json`.
- Add a repository Actions secret named `RELEASE_TOKEN` with Contents and Pull requests write access. Its events must trigger Actions; the default `GITHUB_TOKEN` does not trigger PR workflows. A scoped token or GitHub App token with those permissions can be used.
- For initial adoption, merge the workflow changes into `master`, then merge `master` into `develop` before starting a release. The source branch must include the master workflow commit to avoid reverting the release tooling.

## Release

1. Prepare and commit the dated changelog entry with its release notes in the source branch.
2. Open Actions → **release-start** → **Run workflow**, select the `master` workflow branch and choose the source. Select `develop` for a normal release or `master` for a hotfix (also use `master` in a single-branch repository).
3. The workflow updates `package.json` version and `changelogUrl`, creates `release/X.Y.Z` or `hotfix/X.Y.Z`, pushes that branch without force and opens a PR into `master` with the changelog notes. A retry reuses an identical release branch and its open PR.
4. Wait for the Release preflight and other required checks. Preflight validates the version, tag availability and package metadata, then builds the `.unitypackage` without Unity. It rejects missing, orphaned or duplicate asset metadata. UPM-only `~` folders are not imported.
5. Merge the PR yourself when all required checks pass. The closed/merged PR starts the Release workflow, which repeats validation and packages the actual merge commit, then publishes `vX.Y.Z` with the exact generated description (including the selected changelog) and the `.unitypackage` asset. No release is published while the PR is open. Editing the PR description does not change the published notes.
6. If the release workflow fails, re-run the failed jobs. A same-commit draft is reused; an already published release is accepted only if its tag, notes and asset match. A conflicting tag or release is rejected; do not force-push or retag it.
7. After publication, an open synchronization PR from `master` into `develop` is reused or created if needed. Merge it yourself before the next release. Single-branch repositories skip synchronization.
