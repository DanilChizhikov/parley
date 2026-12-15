using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DTech.Parley.Editor.Agents.Local;
using DTech.Parley.Editor.Secrets;
using DTech.Parley.Editor.Sessions;
using DTech.Parley.Editor.Settings;
using DTech.Parley.Editor.Tools;
using Parley.Core;
using Parley.Core.Codex;
using UnityEngine;
using SessionRecord = DTech.Parley.Editor.Sessions.SessionRecord;

namespace DTech.Parley.Editor.Agents
{
    internal sealed class CoreAgentBackend : IAgentBackend, IAgentPermissionBoundary
    {
        private readonly ParleyProfile _profile;
        private readonly SessionRecord _record;
        private readonly IAgentSink _sink;
        private readonly Action<string> _followUp;
        private readonly CoreSessionHost _host;
        private readonly CoreBackendFactory _factory;
        private readonly CorePlanLimits _limits;
        private readonly CoreSessionHistory _history;
        private readonly CoreToolRuntime _tools;
        private readonly CoreSecretStore _secrets;
        private AgentSession _session;
        private CancellationTokenSource _turn;
        private SessionAccess _access;
        private SessionToolPolicy _policy;
        private SkillConfiguration _skills = new ();
        private string _model;
        private string _effort;
        private string _sessionId;
        private bool _refresh;
        private bool _disposed;
        private Task _disposal;

        public bool IsRunning { get; private set; }
        public bool IsBusy => _turn != null;
        public string SessionId => _sessionId;
        public Task Disposal => _disposal ?? Task.CompletedTask;
        public PermissionMode Mode { get; private set; }
        public bool HasPendingRestart => _refresh && IsBusy;

        /// <summary>Claude started a turn on its own (a background task finished) and it waits for <see cref="ContinueAsync"/>.</summary>
        public bool HasPendingTurn => !_disposed && _session?.HasPendingTurn == true;

        /// <summary>Called on the main thread when <see cref="HasPendingTurn"/> becomes true and no turn is running.</summary>
        public Action BackgroundTurnPending
        {
            get => _host.BackgroundTurnPending;
            set => _host.BackgroundTurnPending = value;
        }

        public CoreAgentBackend(ParleyProfile profile, SessionRecord record,
            (IAgentSink Sink, ToolCatalog Tools, Action<string> FollowUp) host)
        {
            _profile = profile;
            _record = record;
            _sink = host.Sink;
            _followUp = host.FollowUp;
            _model = profile.Model;
            _effort = profile.Effort;
            Mode = CorePermissionModes.Normalize(record.Mode, profile);
            _sessionId = record.BackendSessionId;
            _secrets = new CoreSecretStore(SecretStores.Default);
            _factory = new CoreBackendFactory(profile, _secrets);
            _limits = new CorePlanLimits(_factory.ReadPlanLimitsAsync, _sink.RateLimitsChanged);
            _host = new CoreSessionHost(_sink, SessionChanged, () => Mode, _limits);
            _history = new CoreSessionHistory(ProjectPaths.Root);
            _tools = new CoreToolRuntime(host.Tools, _host, SetPermissionMode);
        }

        public async Task StartAsync(CancellationToken token)
        {
            if (IsRunning)
            {
                return;
            }

            BackendCapabilities capabilities = new () { Account = _profile.Name };
            capabilities.Modes.AddRange(CorePermissionModes.Available(_profile));
            if (_profile.Kind == ProfileKind.Local)
            {
                string url = CoreBackendFactory.LocalBaseUrl(_profile);
                string keyName = SecretStores.Key(_profile.Id, SecretFields.LocalApiKey);
                string key = await _secrets.GetAsync(keyName, token);
                OpenAiCompatClient discovery = new (url, key);
                capabilities.Commands.Add(new SlashCommandInfo { Name = "compact", Description = "Summarize the conversation", IsBuiltin = true });
                try
                {
                    List<string> models = await discovery.ListModelsAsync(token);
                    for (int i = 0; i < models.Count; i++)
                    {
                        string model = models[i];
                        capabilities.Models.Add(new ModelOption { Value = model, DisplayName = model });
                    }

                    if (string.IsNullOrWhiteSpace(_model) && models.Count != 0)
                    {
                        _model = models[0];
                    }
                }
                catch (Exception error) when (!(error is OperationCanceledException))
                {
                    _sink.Notice(NoticeLevel.Warning, "Could not list local models. Check the profile endpoint.");
                }
            }
            else
            {
                try
                {
                    BackendModelCatalog catalog = await _factory.ReadCliModelsAsync(token);
                    foreach (BackendModel model in catalog.Models)
                    {
                        capabilities.Models.Add(new ModelOption
                        {
                            Value = model.Id, DisplayName = model.DisplayName, Description = model.Description
                        });
                    }

                    capabilities.Efforts.AddRange(catalog.ReasoningEfforts);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    string reason = error is AgentBackendException ? " " + error.Message : string.Empty;
                    _sink.Notice(NoticeLevel.Warning, "Could not load models for " + _profile.Name + "." + reason);
                }
            }

            if (!string.IsNullOrWhiteSpace(_model) && !capabilities.Models.Any(model => model.Value == _model))
            {
                capabilities.Models.Add(new ModelOption { Value = _model, DisplayName = _model });
            }

            token.ThrowIfCancellationRequested();
            IsRunning = true;
            _sink.CapabilitiesChanged(capabilities);
            _sink.SessionStarted(new SessionInfo { SessionId = _sessionId, Model = _model, Mode = Mode, Cwd = ProjectPaths.Root });
            RefreshRateLimits();
        }

        public async Task SendAsync(UserTurn turn, CancellationToken token)
        {
            await StartAsync(token);
            if (_disposed || IsBusy)
            {
                return;
            }

            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            _turn = lifetime;
            _tools.CorrelationId = turn.CorrelationId;
            try
            {
                await EnsureSessionAsync(lifetime.Token);
                SessionContext context = _access.Metadata.CreateContext() with
                {
                    BackendSessionId = _sessionId,
                    ForkBackendSessionId = _sessionId == null ? _record.ForkBackendSessionId : null
                };
                string prompt = BuildPrompt(turn);
                TurnRequest request = new (prompt, context, CorePermissionModes.ToCore(Mode))
                {
                    Images = BuildImages(turn),
                    ToolPolicy = _policy
                };
                TurnFinished result = await _session.RunTurnAsync(request, lifetime.Token);
                if (result.ErrorCode is "codex_auth_required" or "claude_auth_required")
                {
                    _sink.AuthRequired("Sign in again in the backend profile.");
                }

                if (!_disposed && result.Status == TurnStatus.Completed && _host.PlanDecision is Decision decision)
                {
                    SchedulePlanFollowUp(decision);
                }
            }
            catch (AgentBackendException error)
            {
                _sink.Notice(NoticeLevel.Warning, error.Message);
                _sink.TurnCompleted(new TurnResult { IsError = true, Subtype = "error", ResultText = error.Code });
            }
            finally
            {
                _tools.CorrelationId = null;
                _turn = null;
                SignalPendingTurn();
            }
        }

        /// <summary>
        /// Receives a turn Claude started on its own, for example to report on background agents that finished.
        /// It runs on the same Claude process; no prompt is sent.
        /// </summary>
        public async Task ContinueAsync(CancellationToken token)
        {
            if (_disposed || IsBusy || !HasPendingTurn)
            {
                return;
            }

            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            _turn = lifetime;
            try
            {
                SessionContext context = _access.Metadata.CreateContext() with { BackendSessionId = _sessionId };
                TurnRequest request = new (string.Empty, context, CorePermissionModes.ToCore(Mode))
                {
                    ToolPolicy = _policy,
                    Continuation = true
                };
                TurnFinished result = await _session.RunTurnAsync(request, lifetime.Token);
                if (result.ErrorCode is "codex_auth_required" or "claude_auth_required")
                {
                    _sink.AuthRequired("Sign in again in the backend profile.");
                }

                if (!_disposed && result.Status == TurnStatus.Completed && _host.PlanDecision is Decision decision)
                {
                    SchedulePlanFollowUp(decision);
                }
            }
            catch (AgentBackendException error)
            {
                _sink.Notice(NoticeLevel.Warning, error.Message);
                _sink.TurnCompleted(new TurnResult { IsError = true, Subtype = "error", ResultText = error.Code });
            }
            finally
            {
                _turn = null;
                SignalPendingTurn();
            }
        }

        // Output that arrived while a turn ran is only picked up after it, so check once the turn ends.
        private void SignalPendingTurn()
        {
            if (HasPendingTurn)
            {
                _host.OnBackgroundTurnPending();
            }
        }

        public void Interrupt()
        {
            if (_turn?.IsCancellationRequested == true)
            {
                _session?.ForceStopTurn();
                return;
            }

            _turn?.Cancel();
        }

        public async Task ClearContextAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interrupt();
            await ReleaseAsync();
            _record.CoreSessionId = Guid.NewGuid().ToString("N");
            _sessionId = null;
        }

        public void SetPermissionMode(PermissionMode mode)
        {
            PermissionMode next = CorePermissionModes.Normalize(mode, _profile);
            if (next == Mode)
            {
                return;
            }

            if (next is PermissionMode.Plan or PermissionMode.DontAsk || Mode == PermissionMode.BypassPermissions ||
                (Mode == PermissionMode.AcceptEdits && next == PermissionMode.Default))
            {
                Interrupt();
            }

            if (_profile.Kind == ProfileKind.Local)
            {
                _refresh = true;
            }

            Mode = next;
            _sink.ModeChanged(Mode);
        }

        public void SetUnityToolsGranted(bool granted)
        {
            _record.UnityToolsGranted = granted;
            _refresh = true;
            if (!granted)
            {
                Interrupt();
            }
        }

        public void RestrictPermissions(PermissionMode mode)
        {
            Interrupt();
            SetPermissionMode(mode);
        }

        public void SetModel(string model)
        {
            if (_model != model)
            {
                _model = model;
                _refresh = true;
            }
        }

        public void SetEffort(string effort)
        {
            if (_effort != effort)
            {
                _effort = effort;
                _refresh = true;
            }
        }

        public void Respond(PendingRequest request, Decision decision) => _host.Respond(request, decision);

        public void StopTask(string taskId) => Interrupt();

        public void SetMcpConfiguration(McpConfiguration configuration)
        {
            _tools.SetMcpConfiguration(configuration);
            _refresh = true;
        }

        public void RefreshMcpStatus() => _sink.McpStatusChanged(_tools.McpStatuses);

        public void SetSkillConfiguration(SkillConfiguration configuration)
        {
            _skills = configuration;
            _refresh = true;
            RefreshSkills();
        }

        public void RefreshSkills() => _sink.SkillsChanged(_tools.ReadSkills(_skills));

        public void RefreshRateLimits()
        {
            if (_profile.Kind != ProfileKind.Local)
            {
                _ = _limits.RefreshAsync();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _limits.Dispose();
            Interrupt();
            _host.Close();
            _disposal = DisposeAsync();
        }

        private async Task DisposeAsync()
        {
            try
            {
                await ReleaseAsync();
                await _tools.DisposeAsync();
            }
            catch (Exception error)
            {
                Debug.LogWarning("[Parley] Could not release the Core session: " + error.GetType().Name);
            }
        }

        private async Task EnsureSessionAsync(CancellationToken token)
        {
            if (_session != null && !_refresh)
            {
                return;
            }

            if (_session != null)
            {
                await ReleaseAsync();
            }

            if (Mode is not (PermissionMode.Plan or PermissionMode.DontAsk))
            {
                await _tools.RefreshMcpAsync(Mode, token);
                RefreshMcpStatus();
            }

            await _tools.RefreshSkillsAsync(_skills, token);
            RefreshSkills();
            ToolRegistry registry = _tools.CreateRegistry();
            IEnumerable<string> features = _profile.Kind == ProfileKind.Codex
                ? new[] { CodexBackend.NativeToolPolicyCapability } : Array.Empty<string>();
            SessionCapabilitySnapshot snapshot = new (registry.Tools.Select(tool => tool.Name), features);
            snapshot = _tools.AddSkillCapabilities(snapshot);
            SessionAccess access = await _history.OpenAsync(_record, snapshot, token);
            if (!access.IsWritable)
            {
                await access.DisposeAsync();
                throw new AgentBackendException("session_read_only", "Another editor owns this chat. Close it there before sending a new request.");
            }

            try
            {
                string instructions = GetInstructions();
                var selection = (_model, _effort, instructions);
                global::Parley.Core.IAgentBackend backend = await _factory.CreateAsync(selection, token);
                _access = access;
                _policy = new SessionToolPolicy(access, registry, _tools)
                {
                    UnityGranted = _record.UnityToolsGranted && ParleyProjectSettings.instance.UnityToolsEnabled,
                    UseLegacyPermissionModes = true
                };
                _session = new AgentSession(backend, _host, access.CreateBinding());
                _refresh = false;
            }
            catch
            {
                await access.DisposeAsync();
                throw;
            }
        }

        private async Task ReleaseAsync()
        {
            AgentSession session = _session;
            SessionAccess access = _access;
            _session = null;
            _access = null;
            try
            {
                if (session != null)
                {
                    await session.DisposeAsync();
                }
            }
            finally
            {
                if (access != null)
                {
                    await access.DisposeAsync();
                }

                // Releasing the session ends the Claude process and with it every background task.
                if (session != null)
                {
                    await MainThread.InvokeAsync(_host.StopTrackedTasks, CancellationToken.None);
                }
            }
        }

        private void SessionChanged(string id)
        {
            _sessionId = id;
            _record.BackendSessionId = id;
            _record.ForkBackendSessionId = null;
        }

        private void SchedulePlanFollowUp(Decision decision)
        {
            string prompt = decision.Allow ? "Implement the plan." : decision.Message;
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return;
            }

            MainThread.Post(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (decision.Allow)
                {
                    SetPermissionMode(decision.NextMode ?? PermissionMode.Default);
                }

                _followUp(prompt);
            });
        }

        private string BuildPrompt(UserTurn turn)
        {
            StringBuilder prompt = new (turn.Text ?? string.Empty);
            if (_profile.Kind == ProfileKind.ClaudeCode)
            {
                string instructions = GetInstructions();
                if (!string.IsNullOrWhiteSpace(instructions))
                {
                    prompt.Append("\n\n").Append(instructions);
                }
            }

            for (int i = 0; i < turn.Attachments.Count; i++)
            {
                ChatAttachment attachment = turn.Attachments[i];
                if (!string.IsNullOrWhiteSpace(attachment.Text))
                {
                    prompt.Append("\n\n").Append(attachment.Label).Append("\n").Append(attachment.Text);
                }
            }

            for (int i = 0; i < turn.Skills.Count; i++)
            {
                string skill = _tools.RenderSkill(turn.Skills[i]);
                if (!string.IsNullOrEmpty(skill))
                {
                    prompt.Append("\n\n").Append(skill);
                }
            }

            return prompt.ToString();
        }

        private string GetInstructions()
        {
            ParleyProjectSettings settings = ParleyProjectSettings.instance;
            string instructions = settings.AppendSystemPrompt;
            if (_profile.Kind == ProfileKind.Local)
            {
                SkillInfo[] enabled = _tools.ReadSkills(_skills).Where(skill => _skills.IsEnabled(skill.Name)).ToArray();
                SystemPromptRequest request = new (Mode, _tools.Catalog, false, settings, Application.unityVersion, enabled);
                instructions = SystemPromptBuilder.Build(request, relativePathsOnly: true);
            }

            return string.Join("\n\n", new[] { instructions, _skills.RoleInstructions }
                .Where(text => !string.IsNullOrWhiteSpace(text)));
        }

        private static IReadOnlyList<TurnImage> BuildImages(UserTurn turn)
        {
            List<TurnImage> images = new ();
            for (int i = 0; i < turn.Attachments.Count; i++)
            {
                ChatAttachment attachment = turn.Attachments[i];
                if (!string.IsNullOrEmpty(attachment.Base64))
                {
                    byte[] data = Convert.FromBase64String(attachment.Base64);
                    images.Add(new TurnImage(attachment.MediaType, data));
                }
            }

            return images;
        }
    }
}
