# Parley review context

Parley is the UPM package `com.dtech.parley` for Unity 6000.0+. The main assembly, `Editor/com.dtech.parley.editor.asmdef`, is restricted to the Editor platform. The package depends on `com.unity.nuget.newtonsoft-json`; see `package.json` for exact versions.

The Editor window uses UI Toolkit. The Claude Code and Codex backends launch CLI processes; the local backend uses an OpenAI-compatible HTTP API. Shared systems handle sessions, MCP, tools, permissions and user preferences.

Existing contracts use `System.Threading.Tasks.Task` and `CancellationToken`. UniTask, Zenject/VContainer and DOTween are not declared dependencies: do not require introducing them or migrating existing code to them.

Inspect the existing `MainThread`, `ChildProcess`, `ProcessReaper`, `ProcessJanitor` and `ReloadGuard` before making findings about threads, processes or domain reload. Read the calling code and resource owner; a method name alone proves nothing.

When changes affect these paths, check preservation of settings and sessions, project trust boundaries, tool permissions, secret handling and compatibility of process launching on macOS, Windows and Linux.

Do not require server validation of game currency, IAP, URP, IL2CPP or mobile gameplay-loop optimizations for Editor code. Apply such criteria only when the relevant code is actually changed.

C# verification uses the Unity EditMode Test Runner; CI uses Unity 6000.0.63f1. Do not suggest the dotnet CLI. Test the review automation itself with `node --test .github/review/review.test.cjs`. Do not claim that tests ran if only code and diff are available.
