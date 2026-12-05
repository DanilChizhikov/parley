# Parley Core integration

The Unity package includes `Editor/Plugins/Parley.Core.dll` for the Editor on Unity 6000.0.
This development assembly is a Release build targeting .NET Standard 2.1 from
[Parley Core revision baecf5a](https://github.com/DanilChizhikov/parley-core/commit/baecf5aa343add0d4c2d4754f74f456960fecfaa6d7cd561dc1cd32eebb23f84).
Its SHA-256 is `a9df420783ad6d8f2ed3cfe2b97171f34c6da9f901560a6790ed1b8b182de663`.
Both the Git UPM package and the release archive import the same DLL and Unity GUID.

Unity copies the earlier chat index and rich transcript snapshots from `Library/Parley/Sessions` to
`.parley/unity/sessions`. Opening an earlier conversation for a new turn imports its backend history into
`.parley/sessions/<id>/messages.jsonl`. Keep the original `Library/Parley/Sessions` files to roll back.
The package writes an ignore file inside `.parley` for new project storage.

Use the permission menu to grant Unity tools to a specific chat. Manual, Accept Edits and Plan are available.
The previous Auto, Bypass Permissions and Don't Ask settings open as Manual.

Global MCP configuration lives in `~/.parley/mcp.json`. A project can override servers by name through
`.parley/mcp.json`. The first turn asks before starting servers defined in these files. Existing enabled server
profiles remain visible in Unity settings. Project skills in `.parley/skills` override the Unity skill library.

If the old Linux installation used a credential file, choose **Import legacy secrets into the keychain** under
Parley preferences. The import keeps existing keychain entries and the original file. Install `secret-tool`
from libsecret and unlock the Secret Service keyring before importing on Linux.
