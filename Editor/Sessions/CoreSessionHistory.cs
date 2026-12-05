using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Parley.Core;
using CoreRecord = Parley.Core.SessionRecord;

namespace DTech.Parley.Editor.Sessions
{
    internal sealed class CoreSessionHistory
    {
        private readonly FileSessionStore _storage;
        private readonly ProjectSessionStore _project;
        private readonly string _root;

        public CoreSessionHistory(string root)
        {
            CoreFileSystem fileSystem = new ();
            _root = fileSystem.NormalizeSystemAliases(root);
            _storage = new FileSessionStore(_root, fileSystem);
            _project = new ProjectSessionStore(_storage, new CoreSessionLocks());
        }

        public async Task DeleteAsync(SessionRecord record, CancellationToken token)
        {
            Guid id = Guid.Parse(record.CoreSessionId ?? record.Id);
            SessionAccess access;
            try
            {
                access = await _project.AcquireAsync(id, token);
            }
            catch (IOException error) when (error is FileNotFoundException || error is DirectoryNotFoundException)
            {
                return;
            }

            await using (access)
            {
                await access.EnsureWritableAsync(token);
                string directory = Path.Combine(_root, ".parley", "sessions", id.ToString("D"));
                string metadata = Path.Combine(directory, "meta.json");
                string backup = Path.Combine(directory, "deleting-meta.json");
                File.Move(metadata, backup);
                try
                {
                    File.Delete(Path.Combine(directory, "messages.jsonl"));
                }
                catch
                {
                    File.Move(backup, metadata);
                    throw;
                }

                File.Delete(backup);
            }
        }

        public async ValueTask<SessionAccess> OpenAsync(
            SessionRecord record, SessionCapabilitySnapshot snapshot, CancellationToken cancellationToken)
        {
            Guid id = Guid.Parse(record.CoreSessionId ?? record.Id);
            try
            {
                await _storage.OpenAsync(id, cancellationToken);
            }
            catch (IOException error) when (error is FileNotFoundException || error is DirectoryNotFoundException)
            {
                SessionCreateRequest configuration = new (_root, BackendName(record.Kind), snapshot)
                {
                    UseSessionScopedLease = true
                };
                DateTimeOffset createdAt = new (record.CreatedUtc.ToUniversalTime());
                SessionMetadata metadata = new (id, createdAt, configuration);
                try
                {
                    IEnumerable<CoreRecord> records = await GetImportRecordsAsync(record, cancellationToken);
                    await _storage.ImportAsync(metadata, records, cancellationToken);
                }
                catch (IOException) when (Directory.Exists(Path.Combine(_root, ".parley", "sessions", id.ToString("D"))))
                {
                    await _storage.OpenAsync(id, cancellationToken);
                }
            }

            return await _project.AcquireAsync(id, cancellationToken);
        }

        private async Task<IEnumerable<CoreRecord>> GetImportRecordsAsync(SessionRecord record, CancellationToken token)
        {
            if (Guid.TryParse(record.CopyCoreHistoryFrom, out Guid source))
            {
                try
                {
                    List<CoreRecord> records = new ();
                    await foreach (SessionHistoryEntry entry in _storage.ReadHistoryAsync(source, cancellationToken: token))
                    {
                        records.Add(entry.Record);
                    }

                    return records;
                }
                catch (IOException error) when (error is FileNotFoundException || error is DirectoryNotFoundException)
                {
                }
            }

            return ImportHistory(record);
        }

        private static IEnumerable<CoreRecord> ImportHistory(SessionRecord record)
        {
            if (record.CoreSessionId != null)
            {
                yield break;
            }

            if (record.Kind == ProfileKind.Local && record.LocalHistory?.Count > 0)
            {
                foreach (CoreRecord entry in ImportLocalHistory(record.LocalHistory))
                {
                    yield return entry;
                }

                yield break;
            }

            Guid turn = Guid.Empty;
            for (int i = 0; i < record.Entries.Count; i++)
            {
                TranscriptEntry entry = record.Entries[i];
                if (entry.Role == EntryRole.User)
                {
                    if (turn != Guid.Empty)
                    {
                        yield return Finish(turn);
                    }

                    turn = Guid.NewGuid();
                    string prompt = string.Join("\n", entry.Blocks.Where(block => block.Kind == BlockKind.Text).Select(block => block.Text));
                    int imageCount = entry.Blocks.Count(block => block.Kind == BlockKind.Image);
                    yield return new CoreRecord("turn_started", turn)
                    {
                        Prompt = prompt,
                        Mode = CorePermissionModes.ToCore(record.Mode).ToString(),
                        ImageCount = imageCount == 0 ? null : imageCount
                    };
                }
                else if (turn != Guid.Empty)
                {
                    foreach (CoreRecord item in ImportBlocks(entry, turn))
                    {
                        yield return item;
                    }
                }
            }

            if (turn != Guid.Empty)
            {
                if (!string.IsNullOrEmpty(record.BackendSessionId))
                {
                    yield return new CoreRecord("backend_session_started", turn) { BackendSessionId = record.BackendSessionId };
                }

                yield return Finish(turn);
            }
        }

        private static IEnumerable<CoreRecord> ImportLocalHistory(List<JObject> messages)
        {
            Guid turn = Guid.Empty;
            JArray round = new ();
            for (int i = 0; i < messages.Count; i++)
            {
                JObject message = messages[i];
                if (message == null)
                {
                    continue;
                }

                if ((string)message["role"] == "user")
                {
                    if (turn != Guid.Empty)
                    {
                        if (round.Count > 0)
                        {
                            yield return Round(turn, round);
                        }

                        yield return Finish(turn);
                        round = new JArray();
                    }

                    turn = Guid.NewGuid();
                    JToken content = message["content"];
                    string prompt = content is JArray parts
                        ? string.Join("\n", parts.Where(part => (string)part["type"] == "text").Select(part => (string)part["text"]))
                        : (string)content ?? string.Empty;
                    yield return new CoreRecord("turn_started", turn) { Prompt = prompt, Mode = "Manual" };
                }
                else if (turn != Guid.Empty && (string)message["role"] == "assistant")
                {
                    if (round.Count > 0)
                    {
                        yield return Round(turn, round);
                        round = new JArray();
                    }

                    JObject assistant = (JObject)message.DeepClone();
                    if (assistant["content"]?.Type != JTokenType.String)
                    {
                        assistant["content"] = string.Empty;
                    }

                    round.Add(assistant);
                }
                else if (turn != Guid.Empty && round.Count != 0 && (string)message["role"] == "tool")
                {
                    JObject result = (JObject)message.DeepClone();
                    if (result["content"]?.Type != JTokenType.String)
                    {
                        result["content"] = result["content"]?.ToString(Formatting.None) ?? string.Empty;
                    }

                    round.Add(result);
                }
            }

            if (turn != Guid.Empty)
            {
                if (round.Count > 0)
                {
                    yield return Round(turn, round);
                }

                yield return Finish(turn);
            }
        }

        private static IEnumerable<CoreRecord> ImportBlocks(TranscriptEntry entry, Guid turn)
        {
            for (int i = 0; i < entry.Blocks.Count; i++)
            {
                TranscriptBlock block = entry.Blocks[i];
                if (block.Kind == BlockKind.Text && !string.IsNullOrEmpty(block.Text))
                {
                    yield return new CoreRecord("text", turn) { Text = block.Text };
                }
                else if (block.Kind == BlockKind.ToolUse && !string.IsNullOrEmpty(block.ToolName))
                {
                    string callId = block.ToolUseId ?? block.Id;
                    string arguments = block.Input?.ToString(Formatting.None) ?? "{}";
                    yield return new CoreRecord("tool_started", turn)
                    {
                        CallId = callId,
                        Tool = block.ToolName,
                        ArgumentsJson = arguments
                    };

                    if (block.Result != null)
                    {
                        yield return new CoreRecord("tool_completed", turn)
                        {
                            CallId = callId,
                            Result = block.Result,
                            IsError = block.IsError
                        };
                    }
                }
            }
        }

        private static CoreRecord Round(Guid turn, JArray round) =>
            new CoreRecord("openai_round", turn) { Result = round.ToString(Formatting.None) };

        private static CoreRecord Finish(Guid turn) =>
            new CoreRecord("turn_finished", turn) { Status = nameof(TurnStatus.Completed) };

        private static string BackendName(ProfileKind kind) => kind switch
        {
            ProfileKind.ClaudeCode => "claude",
            ProfileKind.Codex => "codex",
            _ => "openai-compatible"
        };
    }
}
