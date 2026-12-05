# Parley Core integration

The Unity package includes `Editor/Plugins/Parley.Core.dll` for the Editor on Unity 6000.0.
This development assembly is a Release build targeting .NET Standard 2.1. It includes the plan
limits and token usage fixes on top of
[Parley Core revision 3777e0f](https://github.com/DanilChizhikov/parley-core/commit/3777e0f398b8b4e75e67b7170f743a8e9f1aa2754526d252bd66ae125f8d42d0).
Its SHA-256 is `a696e3191d99067cfa81a76882524c628d34e7a86b36ef2e851d708a0868f840`.
Both the Git UPM package and the release archive import the same DLL and Unity GUID.

Unity copies the earlier chat index and rich transcript snapshots from `Library/Parley/Sessions` to
`.parley/unity/sessions`. Opening an earlier conversation for a new turn imports its backend history into
`.parley/sessions/<id>/messages.jsonl`. Keep the original `Library/Parley/Sessions` files to roll back.
The package writes an ignore file inside `.parley` for new project storage.

Use the permission menu to grant Unity tools to a specific chat. The available modes depend on the backend.
Claude supports its native Auto mode. Bypass Permissions requires confirmation and remains unavailable for
Claude profiles running in restricted mode. Unity tools still require their separate chat grant.

Global MCP configuration lives in `~/.parley/mcp.json`. A project can override servers by name through
`.parley/mcp.json`. The first turn asks before starting servers defined in these files. Existing enabled server
profiles remain visible in Unity settings. Project skills in `.parley/skills` override the Unity skill library.

If the old Linux installation used a credential file, choose **Import legacy secrets into the keychain** under
Parley preferences. The import keeps existing keychain entries and the original file. Install `secret-tool`
from libsecret and unlock the Secret Service keyring before importing on Linux.
