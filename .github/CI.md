# Unity CI

The `Unity Tests` workflow runs for pushes to `master` and `develop` and pull requests targeting those branches or `feature/**`. It checks the release tooling and detects the test assemblies in the current package. Each detected EditMode or PlayMode runs as a separate Linux job.

## Configure GitHub

Set repository Actions secrets `UNITY_LICENSE`, `UNITY_EMAIL` and `UNITY_PASSWORD` for the GameCI Unity activation method you use. The workflow uses the built-in `GITHUB_TOKEN` for test check reporting. There is no need for a personal access token or a private template-project clone.

For branch protection, use the final `Unity tests` check. This check also reports success for a package that genuinely has no configured tests. Fork pull requests cannot use the repository's Unity secrets: if a package has tests, the check reports that a maintainer must test an approved same-repository branch. It does not execute the fork's code with secrets or silently pass the missing Unity test run.

## Test project

The CI script creates an isolated Unity project with tracked package files in `Assets/sources`, preserving their meta files. Generated build output, hidden directories, documentation and samples in tilde-suffixed directories are not imported. The project has a generated package manifest and editor version setting. No template-project access token is used.

Unless overridden, `package.json` determines the editor and its CI baseline:

| Minimum Unity version | CI editor | Test Framework | uGUI |
| --- | --- | --- | --- |
| 2022.3 | 2022.3.62f2 | 1.1.33 | 1.0.0 |
| 6000.0 | 6000.0.63f1 | 1.6.0 | 2.0.0 |

The actual package's declared dependency versions replace baseline defaults. Unity modules are provided by the selected editor.

## Package-specific configuration

Most packages do not need a configuration file. Where required, add `.github/ci-config.json` with any of these keys:

- `unityVersion`: explicit compatible editor version, not below the package minimum.
- `dependencies`: additional or overriding package dependencies for the isolated project.
- `gitDependencies`: map a versioned dependency to a public HTTPS Unity Git package URL pinned to a semantic version tag (for example, `v1.1.1`) or a full 40-character commit SHA. Empty references, branch names and URLs containing credentials are rejected. A full SHA gives stronger reproducibility than a tag.
- `defines`: scripting symbols needed by the package's CI assemblies.
- `optionalDefines`: extra symbols that explicitly gate optional tests which do not run in CI.
- `testModes`: optional assertion of the expected set of detected modes. Missing or additional modes are errors, not a reason to skip tests.

For example, a package with a CI feature flag and a package available only through its public Git tag:

```json
{
  "defines": ["MY_PACKAGE_ENABLED"],
  "dependencies": {
    "com.unity.inputsystem": "1.19.0"
  },
  "gitDependencies": {
    "com.dtech.blackboard": "https://github.com/DanilChizhikov/blackboard.git#v1.1.1"
  }
}
```

The versioned Git dependency must also appear in the package's dependencies or the CI dependencies map.

The detector uses the test assembly's platform and test attributes, and recognizes enabled package-version defines. Tests explicitly gated by `UNITY_INCLUDE_PERFORMANCE_TESTS`, `LINKGUARD_ZENJECT_ENABLED` or `LINKGUARD_ADDRESSABLES_ENABLED` are optional by default. An unknown unsatisfied test define, missing required assembly, unsupported platform, or missing expected test mode fails detection instead of quietly removing test coverage. When a mode is detected, its test results must contain actual executed tests with an NUnit Passed result and zero failures.

## Verify locally

The scripts do not need Unity or network access for detection and their fixture tests:

```sh
python3 -I .github/scripts/release-tests.py
python3 -I .github/scripts/test-prepare-ci.py
python3 -I .github/scripts/prepare-ci.py detect .
```

Generate an isolated project for manual Editor testing (choose a new disposable path):

```sh
python3 -I .github/scripts/prepare-ci.py prepare . --project /tmp/my-package-ci-project
```

The script copies only tracked package sources. Do not place company or other unapproved package sources in the isolated project. Open the generated project with the displayed editor version, and run the discovered modes from Unity Test Runner.
