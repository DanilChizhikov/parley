# Changelog

## [0.9.0] - 2026-12-30

### Changed

- Updated the bundled Editor-only assembly to the published Parley Core 0.9.0. It includes experimental Personal Dot relay and durable conversation contracts for host integrations; this Unity package does not add a Personal Dot interface.

### Fixed

- Unity CI accepts explicit NUnit ignored-test outcomes while continuing to reject failed or inconsistent results and test modes with no executed tests.

## [0.8.2] - 2026-12-29

### Changed

- Updated the bundled Editor assembly to the published Parley Core 0.8.2, which fixes Claude Code final tool arguments and structured task results, permission-mode reporting after plan approvals, and successful OpenAI-compatible Plan response reporting.

## [0.8.1] - 2026-12-28

### Changed

- Updated the bundled Editor assembly to Parley Core 0.8.1.

### Fixed

- Codex Plan mode keeps its native planning instructions while retaining Parley role and skill guidance. Plans and clarifying questions use the native planning workflow instead of falling back to ordinary chat.

## [0.8.0] - 2026-12-20

### Changed

- Updated the bundled Editor assembly to Parley Core 0.8.0.

### Fixed

- Claude Code asks for a revised plan after receiving answers to clarifying questions. Codex skips plan review for turns that leave clarifying questions to answer.
- An accepted prompt stays in backend session history if you stop the turn after the model starts reasoning.

## [0.7.0] - 2026-12-18

### Changed

- Updated the bundled Editor assembly to the published Parley Core 0.7.0.
- A Claude Code chat now keeps one Claude process across messages, so background agents and commands keep running between your messages.

### Fixed

- Claude Code continues in the chat on its own when its background agents or commands finish. The reply starts with "Claude continued after background work", and the **Tasks** panel shows each background task until it ends.
- A message sent while a background task finishes no longer ends with an empty reply.
- Claude Code replies no longer repeat a sentence.
- Background tasks saved before the Editor restarted show as stopped instead of running forever.

## [0.6.1] - 2026-12-14

### Changed

- Updated the bundled Editor assembly to Parley Core 0.6.1.

### Fixed

- Answer Claude Code questions in Plan mode without switching permission modes. Multiple selections and custom answers stay attached to the original question.
- Approve a plan or send feedback to Claude Code while keeping the separate permission requirement for Unity tools.

## [0.6.0] - 2026-12-14

### Changed

- Bundled the published Parley Core 0.6.0 assembly. Chat questions, task checklists, token usage, plan limits
  and edit previews now use the same parsing and calculations as other Parley clients.

### Fixed

- The **Claude Code default** sign-in now honors the API key helper, gateway environment variables and models
  in your local Claude settings. Failed sign-in reports that Claude authentication is required.

## [0.5.1] - 2026-12-05

### Changed
- Unity chats now use Parley Core for Claude Code, Codex and local models. Existing chat transcripts are copied
  to the new project storage, and backend history is imported when you continue an existing chat.
- Project MCP servers and skills can be configured under `.parley`. The first turn asks before starting MCP servers
  from the global or project configuration.
- Unity editor tools use a separate per-chat grant in the permission menu. Available permission modes follow the
  selected backend.
- Linux profiles use the system keychain. Parley preferences can import secrets from the legacy credential file.

### Fixed
- Model discovery and permission options match the selected profile.
- Claude Code and Codex subscription limits refresh when chats open or are selected. Codex API-key profiles show
  that subscription limits are unavailable.
- Token usage tracks cache and reasoning tokens, and the context indicator shows usage for the active chat.

## [0.5.0] - 2026-11-17

### Added
- Independent chat tabs with their own profile, model, effort and draft. Inactive tabs keep streaming, and closing
  the window keeps background chats alive. Tabs show activity, pending input and unread replies, support keyboard
  shortcuts, and restore their order and active selection after a script reload or editor restart.
- **Duplicate Tab** forks an idle conversation independently: local history is copied, while Claude Code and Codex
  fork their native conversations.
- Context handoffs between chats: send the last 10, 25 or 50 messages to a new tab, or summarize with a Local or
  Claude model first. Message actions also let you preview context, prepare a draft in another tab and send a child
  tab's result back to its parent. Handoffs carry completed text and changed file paths, never pending approvals,
  tool protocol or backend session IDs.
- Role presets in **+ ▾** and **New ▾**, from the packaged reviewer, your skill library and a custom skills
  directory. Roles select a profile and model, preserve their instructions in the session, and can declare allowed
  delegation targets. **Reload skills** refreshes the registry and reports invalid files and name overrides.
- Delegated orchestration across role tabs for Claude Code, Codex and local models. The **Orchestration Bar** shows
  the chain and results, opens each role's tab, supports handoff and result approvals, and provides **Stop Chain**.
- Remaining context in the status bar for each chat: percentage, tokens and a tooltip with the source of the
  reading. Local-model values are marked as estimates.

### Fixed
- The first message waits for chat startup to finish instead of racing backend initialization.
- Account details, model lists and plan limits load when a chat opens or is selected, before its first message.
- Duplicated chats no longer share the source's native conversation, and failed forks report an error.
- Context handoffs and delegated runs enforce the target chat's permission boundaries and handle closed tabs,
  failures and cancellation. Interrupted work and expired approvals are never replayed automatically after a reload.
- Script reloads and asset refreshes wait for all active chats to finish; entering Play Mode is blocked while chats
  are working.

## [0.4.0] - 2026-11-10

### Added
- **Agents** tab in the side panel: the chat's subagents as a graph under the main agent, with their status. Click a
  node to see its prompt, result and recent tool calls. **Open in window** shows the graph in its own window that
  follows the current chat. Works for Claude Code and Codex subagents.
- Undo and redo in the chat input (Ctrl/Cmd+Z, Ctrl/Cmd+Shift+Z or Ctrl/Cmd+Y and the Edit menu). Typing is grouped
  into steps, and `/` and `@` completions can be undone too.

### Fixed
- `/clear` now works the same for Claude Code, Codex and local models: it empties the transcript, resets the title
  and starts the agent with a fresh context. Claude Code no longer resumes the old session after `/clear`.
- Claude Code: a permission mode picked in a new chat while the CLI was starting no longer jumps back to the launch
  mode once the CLI is ready.
- Returning to the editor no longer selects the whole draft in the chat input, so one key press can't wipe it.

## [0.3.1] - 2026-10-23

### Fixed
- The editor no longer hangs on script reload or quit while Claude Code, Codex, an MCP server or a Bash command is
  running: Parley stops its child processes before the reload. Status and version checks of the Claude Code and Codex
  CLIs time out instead of waiting forever.

## [0.3.0] - 2026-10-23

### Added
- **Usage** tab in the side panel: tokens per model, per agent and per turn, the largest tool results, peak context,
  cost and prompt cache rebuilds, for Claude Code, Codex and local models. Claude Code thinking tokens show as
  reasoning. **Copy XML** and **Export XML…** save the report to hand to an agent.
- Search fields in the MCP and Skills tabs.
- `Window/DTech/Parley/AI Chat Debug Preview` (with the `PARLEY_DEBUGG` scripting define): a Parley window driven by a
  scripted agent that shows every chat block, card, side panel state and window without starting a CLI or calling a
  model.
- Presets: **Preset ▾** in the toolbar saves a chat's skills, MCP servers and auto-run skills under a name, applies
  them to any chat in one click, and can be the default for new chats.
- **All** checkbox in the MCP and Skills section headers switches every server or skill of that section at once.
- Auto-run skills per chat: add, skip or remove them for the current chat from the Skills tab.
- Plan limits next to **Send** (Claude Code and Codex subscriptions): a circle split into the 5-hour session (left)
  and the weekly limit (right), each filled by what is left. Click it for a popup with percentages, a countdown and
  the reset time.

### Changed
- Menu items moved under `Window/DTech/Parley/`: **AI Chat** opens the chat window and **Panels** the saved panels.
- Reworked layout of the chat window, the side panel, the preferences and the skill and profile editors.
- The agent is told to call `refresh` once after it finishes its C# edits instead of after every file, so
  recompiling doesn't interrupt it mid-task.

### Fixed
- When several Claude Code or Codex installs are found, Parley uses the newest one and warns in the console when
  Claude Code is older than the supported version.
- Claude Code: MCP servers switched off for a chat are no longer passed to the CLI, and switched-off skills are applied
  through skill overrides. Only plugin skills still get a permission rule.
- Claude Code: Parley's own `unity` tools (`refresh`, `compile_status`, …) could be switched off together with the
  external MCP servers. The CLI then denied every call, so the agent could not compile. `unity` is now never listed as
  an external server, and chats that already had it switched off are repaired when they load.
- Claude Code: attached files and selections are sent as separate document blocks. A message starting with a skill
  command (`/caveman …`) no longer sends the attachment to the model twice, and the command still runs when the
  message has attachments.
- Scrolling the chat with the mouse wheel no longer stops or jumps back to the bottom when the pointer passes over
  question cards, text fields, code blocks or tables.

## [0.2.0] - 2026-10-21

### Added
- Panels: the agent builds editor windows from a JSON spec with `panel_open`, without writing C# or recompiling.
  Panels show bound serialized fields, whole inspectors, asset tables, layout groups and buttons limited to a fixed
  set of actions. Specs are checked before opening, and errors go back to the agent with property path suggestions.
  Save with `panel_save` or from the panel toolbar to `UserSettings/Parley/Panels`, list with `panel_list`, and reopen
  from `Window/DTech/Parley Panels`.
- Commands: `/create-parley-panel <description>` in the composer runs the panel workflow (inspect the targets, write
  the spec, open the window) and leaves saving to you. Commands are an extension point: implement the public
  `IParleyCommand` in any editor assembly and your `/name` joins the composer suggestions.
- Panels keep up with the project by themselves: Parley records a stable id per target and repairs the path after a
  rename or a move, and open panels re-resolve their targets and re-run their queries whenever the project or the
  hierarchy changes, keeping scroll position and foldout state. A target that is gone for now says it will reconnect
  instead of looking broken.
- Panels: new `repeat` item renders its child items once per asset a query finds, so a new config shows up as a new
  section. A panel built from explicit targets now shows a banner when assets of the same type are missing from it.

## [0.1.0] - 2026-10-10

First release.

### Added
- `Window/DTech/Parley`: an AI chat window with streaming markdown (code highlighting, tables, task lists, clickable
  `path:line` references), collapsible thinking, tool cards with unified diffs, subagent output nested under its
  Agent card, cost and context usage, interrupt, and a message queue while the agent works. Follows the editor's
  light or dark skin.
- A side panel with the latest plan, todos, background tasks (with a Stop button), and the chat's MCP servers and
  skills.
- Claude Code backend: runs the `claude` CLI over the Agent SDK stream-json control protocol, with permission
  requests, `AskUserQuestion`, `ExitPlanMode` plan review, and permission mode, model and effort switching. Every
  sign-in method: CLI default, Claude subscription, Console, SSO, long-lived OAuth token (`claude setup-token`), API
  key, LLM gateway (with Ollama and LM Studio presets), `apiKeyHelper`, Amazon Bedrock, Google Vertex AI, Microsoft
  Foundry and Anthropic profiles, plus a per-profile `CLAUDE_CONFIG_DIR`.
- Codex backend: runs `codex app-server`, signed in through the CLI (ChatGPT login, device code) or with an OpenAI API
  key. Each profile gets its own Codex home under `Library/Parley/Codex`, or a `CODEX_HOME` you choose.
- Local-model backend: Parley's own agent loop over any OpenAI-compatible `/v1/chat/completions` server (LM Studio,
  Ollama, llama.cpp, vLLM, custom), with Read, Write, Edit, Glob, Grep, Bash, WebFetch, TodoWrite, AskUserQuestion,
  EnterPlanMode, ExitPlanMode and Skill tools, native or `<tool_call>` text tool calls, vision, a context budget that
  trims old output, `/compact` and `/clear`.
- Permission modes: Ask before edits, Accept edits, Plan, Auto (Claude Code), Bypass permissions (asks to confirm,
  hidden in Claude Code's restricted mode) and Don't ask. Permission cards offer Allow once, Always allow (the rule is
  shown on the button), Deny and Deny with feedback. The plan card offers Approve · auto-accept edits, Approve · review
  each edit, Approve · bypass permissions and Keep planning.
- Unity editor tools for the agent: `console`, `compile_status`, `refresh`, `selection`, `hierarchy`, `inspect` and
  `project_info`. Served to Claude Code as an in-process MCP server, to Codex as dynamic tools and to local models
  natively; each can be switched off.
- Per-chat MCP servers: a library of your own stdio and HTTP servers (secrets in the OS keychain) plus the servers
  from the Claude Code or Codex config, each switched on or off per chat. Local models use Parley's own MCP client.
- Per-chat skills: a library of `SKILL.md` folders (create, import, edit) plus the skills the CLI finds, each switched
  on or off per chat, and auto-run skills with arguments that every new chat runs before its first message.
- Attachments: the selection, console errors, a Scene view or game camera screenshot, files, and drag & drop. `/`
  command autocomplete and `@` asset path completion.
- Sessions saved per project under `Library/Parley/Sessions`, resumed from History and reopened after a script reload
  or an editor restart.
- Script reloads are deferred while a turn runs, so recompiling doesn't stop the agent; the AssetDatabase is refreshed
  after a turn that edited files.
- Secrets kept in the macOS Keychain, the Windows Credential Manager or Secret Service, with a `0600` file fallback.
- Shared project options in `ProjectSettings/ParleySettings.asset`, ignored after an outside change until you trust
  them.
- Toolbar update notifier: a green "Update Available" dropdown with "What changed" (release notes for every newer
  version) and "Update" (updates the package through Package Manager and recompiles scripts).
