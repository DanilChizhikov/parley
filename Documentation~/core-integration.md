# Parley Core integration

The Unity package includes `Editor/Plugins/Parley.Core.dll` for the Editor on Unity 6000.0.
The DLL comes from `lib/netstandard2.1/Parley.Core.dll` in `Parley.Core.0.6.1.nupkg`, published with
[Parley Core 0.6.1](https://github.com/DanilChizhikov/parley-core/releases/tag/0.6.1).
The assembly identifies revision `b375bdd94157a7bdc611cbdce0af6cc80ad755a2d78a8b7392dfa63f9d0a985f`.
Its SHA-256 is `c0e3e288e005832e12e9d19387aea9eb9d11b2cc3fc57b13001f44d281e423cd`.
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
