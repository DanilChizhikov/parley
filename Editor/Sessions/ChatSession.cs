using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DTech.Parley.Editor.Agents.Claude;
using DTech.Parley.Editor.Agents.Codex;
using DTech.Parley.Editor.Agents.Local;
using DTech.Parley.Editor.Commands;
using DTech.Parley.Editor.Mcp;
using DTech.Parley.Editor.Secrets;
using DTech.Parley.Editor.Settings;
using DTech.Parley.Editor.Skills;
using DTech.Parley.Editor.Tools;
using DTech.Parley.Editor.Orchestration;
using Newtonsoft.Json.Linq;
using UnityEditor;
#if PARLEY_DEBUGG
using DTech.Parley.Editor.Agents.Preview;
#endif

namespace DTech.Parley.Editor.Sessions
{
	internal sealed class ChatSession : IAgentSink, IDisposable
	{
		public event Action<TranscriptEntry> OnEntryAdded;
		public event Action<TranscriptEntry, TranscriptBlock> OnBlockAdded;
		public event Action<TranscriptBlock> OnBlockChanged;
		public event Action<PendingRequest> OnRequestRaised;
		public event Action OnStateChanged;
		public event Action OnCleared;
		public event Action OnTurnCompleted;

		private const double DeltaFlushIntervalSeconds = 0.05;
		private const string ClearCommandName = "clear";

		private readonly Dictionary<string, TranscriptBlock> _blocksByKey = new ();
		private readonly Dictionary<string, TranscriptBlock> _blocksByToolId = new ();
		private readonly Dictionary<string, TranscriptBlock> _requestBlocks = new ();
		private readonly Dictionary<string, PendingRequest> _requests = new ();
		private readonly Dictionary<string, TodoItem> _pendingTaskCreates = new ();
		private readonly Dictionary<TranscriptBlock, StringBuilder> _pendingText = new ();
		private readonly Dictionary<TranscriptBlock, StringBuilder> _pendingInput = new ();
		private readonly List<TranscriptBlock> _flushedBlocks = new ();
		private readonly List<TodoItem> _todos = new ();
		private readonly Dictionary<string, BackgroundTaskInfo> _tasks = new ();
		private readonly List<McpServerStatus> _mcpStatuses = new ();
		private readonly List<SkillInfo> _skills = new ();
		private readonly List<SlashCommandInfo> _commands = new ();
		private readonly CancellationTokenSource _lifetime = new ();
		private readonly UsageTracker _usage = new (ProjectPaths.Root);
		private Task _startup;

		public ParleyProfile Profile { get; }

		public SessionRecord Record { get; }

		public IAgentBackend Backend { get; }

		public bool IsPreview { get; }

		public BackendCapabilities Capabilities { get; private set; } = new ();

		public SessionInfo Info { get; private set; }

		public PermissionMode Mode => Record.Mode;

		public string Model { get; private set; }

		public string Effort { get; private set; }

		public bool IsBusy => _sending > 0 || Backend?.IsBusy == true;

		public string SessionId => Record.Id;
		public string Title => Record.Title;
		public ProfileKind Provider => Profile.Kind;
		public IReadOnlyList<TranscriptEntry> Messages => Record.Entries;
		public string ParentSessionId => Record.ParentSessionId;
		public string ActiveSkillId => Record.ActiveSkillId ?? Record.RoleSkillId;
		public ChatExecutionStatus ExecutionStatus => Record.ExecutionStatus;
		public bool HasActiveWork
		{
			get
			{
				if (IsBusy || IsStarting || _requests.Count > 0)
				{
					return true;
				}

				foreach (BackgroundTaskInfo task in _tasks.Values)
				{
					if (task.Status == "running" || task.Status == "pending")
					{
						return true;
					}
				}

				return false;
			}
		}

		public bool IsStarting { get; private set; }

		public TurnResult LastTurn { get; private set; }

		public long ContextUsed { get; private set; }

		public long ContextMax { get; private set; }

		public RateLimits RateLimits { get; private set; }

		public string AuthMessage { get; private set; }

		public IReadOnlyList<TodoItem> Todos => _todos;

		public IReadOnlyCollection<BackgroundTaskInfo> Tasks => _tasks.Values;

		public IReadOnlyCollection<PendingRequest> OpenRequests => _requests.Values;

		public IReadOnlyList<McpServerStatus> McpStatuses => _mcpStatuses;

		public IReadOnlyList<SkillInfo> Skills => _skills;

		public IReadOnlyList<SlashCommandInfo> Commands
		{
			get
			{
				ParleyCommandRegistry.Merge(_commands, Capabilities.Commands);
				if (!HasCommand(_commands, ClearCommandName))
				{
					_commands.Add(new SlashCommandInfo { Name = ClearCommandName, Description = "Clear this chat and start a fresh context", IsBuiltin = true });
				}

				return _commands;
			}
		}

		private TranscriptEntry _currentAssistant;
		private int _sending;
		private bool _disposed;
		private bool _hasExecutionError;
		private bool _deltaFlushScheduled;
		private double _lastDeltaFlush;
		private string _appliedMcpFingerprint;
		private string _appliedSkillFingerprint;
		private SkillConfiguration _skillConfiguration = new ();
        internal OrchestrationEngine Orchestration { get; set; }
        private bool _ignoreTurnCallbacks;
        private readonly Dictionary<string, DelegationStreamParser> _delegationParsers = new();
        private readonly HashSet<CancellationTokenSource> _pendingSends = new();

		public ChatSession(ParleyProfile profile, SessionRecord record, bool preview = false,
			Func<ParleyProfile, SessionRecord, IAgentSink, IAgentBackend> backendFactory = null)
		{
			Profile = UnityEngine.JsonUtility.FromJson<ParleyProfile>(UnityEngine.JsonUtility.ToJson(profile));
			profile = Profile;
			IsPreview = preview;
			bool isNew = record == null;
			Record = record ?? new SessionRecord { Mode = ParleyUserSettings.instance.DefaultMode };
			if (Record.Kind != profile.Kind)
			{
				Record.BackendSessionId = null;
				Record.ForkBackendSessionId = null;
				Record.LocalHistory = null;
			}

			Record.ProfileId = profile.Id;
			Record.Kind = profile.Kind;
			Record.Usage ??= new UsageLog();
			_usage.Bind(Record.Usage);
			Model = Record.HasModelSelection ? Record.Model : profile.Model;
			Effort = Record.HasModelSelection ? Record.Effort : profile.Effort;
			profile.Model = Model;
			profile.Effort = Effort;
			Record.BackgroundTasks ??= new List<BackgroundTaskInfo>();
			foreach (BackgroundTaskInfo task in Record.BackgroundTasks)
			{
				// A saved task cannot still be running: its Claude process ended with the previous editor session.
				if (task.Status == "running" || task.Status == "pending")
				{
					task.Status = "stopped";
				}

				_tasks[task.TaskId] = task;
			}
			ExpireUnresolvedRequests();
			#if PARLEY_DEBUGG
			Backend = backendFactory != null ? backendFactory(profile, Record, this) :
				preview ? new PreviewBackend(profile, this, Record.Mode) : CreateBackend(profile);
			#else
			Backend = backendFactory != null ? backendFactory(profile, Record, this) : CreateBackend(profile);
			#endif
			

			Record.Mode = Backend.Mode;
			ChatPreset preset = isNew ? ParleyUserSettings.instance.DefaultPreset : null;
			if (preset != null)
			{
				ChatPresets.ApplyTo(Record, preset);
			}

			InitializeMcp();
			ApplyMcp();
			InitializeSkills(isNew && preset == null);
			ApplySkills();
		}

		private IAgentBackend CreateBackend(ParleyProfile profile)
		{
			ToolCatalog catalog = CreateToolCatalog(profile.Kind == ProfileKind.Local);
			Agents.CoreAgentBackend backend = new (profile, Record, (this, catalog, text => _ = SendAsync(text, null)));
			backend.BackgroundTurnPending = () => _ = ContinueInBackgroundAsync();
			return backend;
		}

		/// <summary>
		/// Shows a turn Claude started on its own after background work finished (no user message). It waits while a
		/// turn of the chat is running; the backend asks again when that turn ends.
		/// </summary>
		private async Task ContinueInBackgroundAsync()
		{
			if (_disposed || IsBusy || IsStarting || !(Backend is Agents.CoreAgentBackend core) || !core.HasPendingTurn)
			{
				return;
			}

			_ignoreTurnCallbacks = false;
			_hasExecutionError = false;
			_sending++;
			Record.ExecutionStatus = ChatExecutionStatus.Streaming;
			RaiseState();
			try
			{
				await core.ContinueAsync(_lifetime.Token);
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception exception)
			{
				ReportStartFailure(exception);
			}
			finally
			{
				_sending--;
				RaiseState();
			}
		}

        internal ToolCatalog CreateToolCatalog(bool local)
        {
            ToolCatalog catalog = local ? ToolCatalog.CreateForLocalAgent(ParleyProjectSettings.instance)
                : ToolCatalog.CreateForMcp(ParleyProjectSettings.instance);
            List<IParleyTool> tools = new(catalog.Tools);
            tools.Add(new DelegateToAgentTool((request, turnId) => Orchestration == null || string.IsNullOrEmpty(turnId)
                ? throw new InvalidOperationException("Orchestration is unavailable.")
                : Orchestration.Submit(this, request, turnId)));
            return new ToolCatalog(tools);
        }

		public void Dispose()
		{
			if (_disposed)
			{
				return;
			}

			Save();
			_disposed = true;
            Orchestration?.CancelSession(this);
			_lifetime.Cancel();
			Backend.Dispose();
			_lifetime.Dispose();
			OnEntryAdded = null;
			OnBlockAdded = null;
			OnBlockChanged = null;
			OnRequestRaised = null;
			OnStateChanged = null;
			OnCleared = null;
			OnTurnCompleted = null;
		}

		public static bool IsClearCommand(string text)
		{
			return string.Equals((text ?? string.Empty).Trim(), "/" + ClearCommandName, StringComparison.OrdinalIgnoreCase);
		}

		public async Task EnsureStartedAsync(bool waitForStartup = false)
		{
			if (_disposed)
			{
				return;
			}

			if (!IsPreview && EditorApplication.isPlayingOrWillChangePlaymode)
			{
				AddNotice(NoticeLevel.Warning, "Return to Edit Mode before starting an agent.");
				return;
			}

			Task startup = _startup;
			if (waitForStartup && startup != null)
			{
				try
				{
					await startup;
				}
				catch (Exception)
				{
				}

				return;
			}

			if (Backend.IsRunning || IsStarting)
			{
				return;
			}

			IsStarting = true;
			RaiseState();
			try
			{
				_startup = Backend.StartAsync(_lifetime.Token);
				await _startup;
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception exception)
			{
				if (!_disposed)
				{
					ReportStartFailure(exception);
				}
			}
			finally
			{
				_startup = null;
				IsStarting = false;
				RaiseState();
			}
		}

		public async Task SendAsync(string text, List<ChatAttachment> attachments)
		{
			if (!IsPreview && EditorApplication.isPlayingOrWillChangePlaymode)
			{
				AddNotice(NoticeLevel.Warning, "Return to Edit Mode before sending a message.");
				return;
			}

			if (IsClearCommand(text) && (attachments == null || attachments.Count == 0))
			{
				await ClearAsync();
				return;
			}

            if (Orchestration != null && !Orchestration.BeginTurn(this))
            {
                AddNotice(NoticeLevel.Warning, "Finish or stop the active workflow before sending another message.");
                return;
            }
            _ignoreTurnCallbacks = false;
            _delegationParsers.Clear();

			UserTurn turn = new UserTurn { Text = text ?? string.Empty, Attachments = attachments ?? new List<ChatAttachment>(),
                CorrelationId = Record.OrchestrationTurnId };
			List<SkillInvocation> autoSkills = null;
			if (Record.PendingAutoSkills != null && Record.PendingAutoSkills.Count > 0)
			{
				autoSkills = new List<SkillInvocation>(Record.PendingAutoSkills);
				Record.PendingAutoSkills.Clear();
				AddAutoSkills(turn, autoSkills);
			}

			AddUserEntry(turn);
			_usage.BeginTurn(turn.Text, DateTime.UtcNow);
			if (string.IsNullOrEmpty(Record.RoleSkillId)
				&& (Record.Entries.Count <= 2 || Record.Title == SessionRecord.DefaultTitle))
			{
				Record.Title = SessionStore.MakeTitle(turn.Text);
			}

			string expanded = ParleyCommandRegistry.Expand(turn.Text);
			if (expanded != null)
			{
				turn.Text = expanded;
			}

			bool deliverContext = Record.ContextSnapshot != null && !Record.ContextDelivered;
			if (deliverContext)
			{
				turn.Text = Record.ContextSnapshot.Markdown + "\n# New request\n\n" + turn.Text;
			}

			AuthMessage = null;
			_hasExecutionError = false;
			Record.ActiveSkillId = turn.Skills.Count > 0 ? turn.Skills[0].Name : null;
			_sending++;
			Record.ExecutionStatus = ChatExecutionStatus.Streaming;
            using CancellationTokenSource sendCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _pendingSends.Add(sendCancellation);
			RaiseState();
			try
			{
                Task startup = _startup;
                if (startup != null)
                {
                    await startup;
                }
                sendCancellation.Token.ThrowIfCancellationRequested();
				if (deliverContext)
				{
					Record.ContextDelivered = true;
				}
				await Backend.SendAsync(turn, sendCancellation.Token);
			}
			catch (OperationCanceledException)
			{
				if (deliverContext)
				{
					Record.ContextDelivered = false;
				}
				RestoreAutoSkills(autoSkills);
                Orchestration?.CancelSession(this);
			}
			catch (Exception exception)
			{
				if (deliverContext)
				{
					Record.ContextDelivered = false;
				}
				RestoreAutoSkills(autoSkills);
				ReportStartFailure(exception);
				Orchestration?.FailTurn(this, exception.Message);
			}
			finally
			{
				_pendingSends.Remove(sendCancellation);
				_sending--;
				RaiseState();
			}
		}

		public async Task ClearAsync()
		{
			if (IsBusy || IsStarting)
			{
				AddNotice(NoticeLevel.Warning, "Wait for the current reply to finish before clearing the chat.");
				return;
			}

            Orchestration?.CancelSession(this);
			FlushDeltas();
			try
			{
				await Backend.ClearContextAsync(_lifetime.Token);
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (Exception exception)
			{
				AddNotice(NoticeLevel.Warning, "Could not reset the agent context: " + exception.Message);
				return;
			}

			Record.Entries.Clear();
			Record.CopyCoreHistoryFrom = null;
			Record.BackendSessionId = null;
			Record.ForkBackendSessionId = null;
			Record.LocalHistory = null;
			Record.LatestPlan = null;
			Record.ContextSnapshot = null;
			Record.ContextDelivered = false;
            Record.OrchestrationRunId = null;
            Record.OrchestrationTurnId = null;
			Record.Title = SessionRecord.DefaultTitle;
			_currentAssistant = null;
			_blocksByKey.Clear();
			_blocksByToolId.Clear();
			_requestBlocks.Clear();
			_requests.Clear();
			_pendingTaskCreates.Clear();
			_pendingText.Clear();
			_pendingInput.Clear();
			_flushedBlocks.Clear();
			_todos.Clear();
			_tasks.Clear();
			ContextUsed = 0;
			ContextMax = 0;
			LastTurn = null;
			Save();
			OnCleared?.Invoke();
			RaiseState();
		}

		public void Interrupt()
		{
            Orchestration?.CancelSession(this);
            FenceTurn();
			Backend.Interrupt();
		}

        internal void FenceTurn()
        {
            _ignoreTurnCallbacks = true;
            foreach (CancellationTokenSource source in new List<CancellationTokenSource>(_pendingSends)) source.Cancel();
            foreach (DelegationStreamParser parser in _delegationParsers.Values) parser.Cancel();
            _delegationParsers.Clear();
            FlushDeltas();
            foreach (PendingRequest request in _requests.Values)
            {
                if (_requestBlocks.TryGetValue(request.Id, out TranscriptBlock block)) block.Resolution = "Cancelled";
            }
            _requests.Clear();
            foreach (BackgroundTaskInfo task in _tasks.Values)
                if (task.Status == "running" || task.Status == "pending") task.Status = "cancelled";
            Record.ActiveSkillId = null;
        }

		public void RefreshExecutionState()
		{
			ChatExecutionStatus previous = ExecutionStatus;
			UpdateExecutionState();
			if (previous != ExecutionStatus)
			{
				OnStateChanged?.Invoke();
			}
		}

		public void SetMode(PermissionMode mode)
		{
			Backend.SetPermissionMode(Orchestration?.LimitMode(this, mode) ?? mode);
		}

		public void SetModel(string model)
		{
			if (!string.Equals(Model, model, StringComparison.Ordinal))
			{
				ContextUsed = 0;
				ContextMax = 0;
			}
			Model = model;
			Backend.SetModel(model);
			Save();
			RaiseState();
		}

		public void SetEffort(string effort)
		{
			Effort = effort;
			Backend.SetEffort(effort);
			Save();
			RaiseState();
		}

		public void StopTask(string taskId)
		{
			Backend.StopTask(taskId);
		}

		public bool IsMcpServerEnabled(string definitionId)
		{
			return Record.EnabledMcpServerIds.Contains(definitionId);
		}

		public bool IsExternalMcpServerEnabled(string name)
		{
			return !Record.DisabledExternalMcpServers.Contains(name);
		}

		public void SetMcpServerEnabled(string definitionId, bool enabled)
		{
			SetMcpServersEnabled(new[] { definitionId }, enabled);
		}

		public void SetMcpServersEnabled(IEnumerable<string> definitionIds, bool enabled)
		{
			if (SetMembership(Record.EnabledMcpServerIds, definitionIds, enabled))
			{
				ApplyMcp();
				Save();
			}
		}

		public void SetExternalMcpServerEnabled(string name, bool enabled)
		{
			SetExternalMcpServersEnabled(new[] { name }, enabled);
		}

		public void SetExternalMcpServersEnabled(IEnumerable<string> names, bool enabled)
		{
			if (SetMembership(Record.DisabledExternalMcpServers, names, !enabled))
			{
				ApplyMcp();
				Save();
			}
		}

		public void ReapplyMcp()
		{
			ApplyMcp();
		}

		public void RefreshMcpStatus()
		{
			Backend.RefreshMcpStatus();
		}

		public McpServerStatus FindMcpStatus(string name, bool external)
		{
			foreach (McpServerStatus status in _mcpStatuses)
			{
				if (status.IsExternal == external && status.Name == name)
				{
					return status;
				}
			}

			return null;
		}

		public bool IsLibrarySkillEnabled(string name)
		{
			return Record.EnabledLibrarySkills.Contains(name);
		}

		public bool IsExternalSkillEnabled(string name)
		{
			return !Record.DisabledExternalSkills.Contains(name);
		}

		public bool IsSkillEnabled(string name)
		{
			return _skillConfiguration.IsEnabled(name);
		}

		public void SetLibrarySkillEnabled(string name, bool enabled)
		{
			SetLibrarySkillsEnabled(new[] { name }, enabled);
		}

		public void SetLibrarySkillsEnabled(IEnumerable<string> names, bool enabled)
		{
			if (SetMembership(Record.EnabledLibrarySkills, names, enabled))
			{
				ApplySkills();
				Save();
			}
		}

		public void SetExternalSkillEnabled(string name, bool enabled)
		{
			SetExternalSkillsEnabled(new[] { name }, enabled);
		}

		public void SetExternalSkillsEnabled(IEnumerable<string> names, bool enabled)
		{
			if (SetMembership(Record.DisabledExternalSkills, names, !enabled))
			{
				ApplySkills();
				Save();
			}
		}

		public void ApplyPreset(ChatPreset preset)
		{
			ChatPresets.ApplyTo(Record, preset);
			ApplyMcp();
			ApplySkills();
			Save();
		}

		public bool IsAutoSkillPending(string name)
		{
			return Record.PendingAutoSkills != null && Record.PendingAutoSkills.Exists(skill => skill.Name == name);
		}

		public void SetAutoSkill(string name, string arguments, bool queue)
		{
			if (string.IsNullOrWhiteSpace(name))
			{
				return;
			}

			name = name.Trim().TrimStart('/');
			arguments = (arguments ?? string.Empty).Trim();
			Record.PendingAutoSkills ??= new List<SkillInvocation>();
			SkillInvocation configured = Record.AutoSkills.Find(skill => skill.Name == name);
			if (configured == null)
			{
				Record.AutoSkills.Add(new SkillInvocation { Name = name, Arguments = arguments });
			}
			else
			{
				configured.Arguments = arguments;
			}

			SkillInvocation pending = Record.PendingAutoSkills.Find(skill => skill.Name == name);
			if (pending == null && queue)
			{
				Record.PendingAutoSkills.Add(new SkillInvocation { Name = name, Arguments = arguments });
			}
			else if (pending != null)
			{
				pending.Arguments = arguments;
			}

			Save();
			RaiseState();
		}

		public void RemoveAutoSkill(string name)
		{
			bool removed = Record.AutoSkills.RemoveAll(skill => skill.Name == name) > 0;
			removed |= Record.PendingAutoSkills != null && Record.PendingAutoSkills.RemoveAll(skill => skill.Name == name) > 0;
			if (removed)
			{
				Save();
				RaiseState();
			}
		}

		public void RenameLibrarySkill(string previousName, string name)
		{
			int index = Record.EnabledLibrarySkills.IndexOf(previousName);
			if (index >= 0)
			{
				Record.EnabledLibrarySkills[index] = name;
			}

			RenameInvocations(Record.AutoSkills, previousName, name);
			RenameInvocations(Record.PendingAutoSkills, previousName, name);
			ApplySkills();
			Save();
		}

		public void ReapplySkills()
		{
			ApplySkills();
		}

		public void RefreshSkills()
		{
			Backend.RefreshSkills();
		}

		public void RefreshRateLimits()
		{
			Backend.RefreshRateLimits();
		}

		public void SkipPendingAutoSkill(string name)
		{
			if (Record.PendingAutoSkills != null && Record.PendingAutoSkills.RemoveAll(skill => skill.Name == name) > 0)
			{
				Save();
				RaiseState();
			}
		}

		public void ClearAuthMessage()
		{
			AuthMessage = null;
			RaiseState();
		}

		public PendingRequest FindRequest(string requestId)
		{
			return requestId != null && _requests.TryGetValue(requestId, out PendingRequest request) ? request : null;
		}

		public void Respond(string requestId, Decision decision, string resolution)
		{
			if (!_requests.TryGetValue(requestId, out PendingRequest request))
			{
				return;
			}

			_requests.Remove(requestId);
			Backend.Respond(request, decision);
			if (_requestBlocks.TryGetValue(requestId, out TranscriptBlock block))
			{
				block.Resolution = resolution ?? (decision.Allow ? "Allowed" : "Denied");
				OnBlockChanged?.Invoke(block);
			}

			RaiseState();
		}

		public void Save()
		{
			if (_disposed)
			{
				return;
			}

			FlushDeltas();
			Record.BackendSessionId = Backend.SessionId;
			if (Record.BackendSessionId != null)
			{
				Record.ForkBackendSessionId = null;
			}
			Record.Model = Model;
			Record.Effort = Effort;
			Record.HasModelSelection = true;
			Record.BackgroundTasks = new List<BackgroundTaskInfo>(_tasks.Values);
			if (IsPreview)
			{
				return;
			}
			if (Backend is LocalAgentBackend local)
			{
				Record.LocalHistory = new List<JObject>(local.History);
			}

			SessionStore.Save(Record);
			if (Record.Entries.Count > 0)
			{
				ParleyUserSettings.instance.LastSessionId = Record.Id;
			}
		}

		private void InitializeMcp()
		{
			Record.DisabledExternalMcpServers ??= new List<string>();
			Record.DisabledExternalMcpServers.RemoveAll(McpServerResolver.IsReserved);
			if (Record.EnabledMcpServerIds != null)
			{
				return;
			}

			Record.EnabledMcpServerIds = new List<string>();
			foreach (McpServerDefinition definition in ParleyUserSettings.instance.McpServers)
			{
				if (definition.EnabledByDefault)
				{
					Record.EnabledMcpServerIds.Add(definition.Id);
				}
			}
		}

		private void ApplyMcp()
		{
			McpConfiguration configuration = BuildMcpConfiguration();
			string fingerprint = McpServerResolver.Fingerprint(configuration);
			if (fingerprint != _appliedMcpFingerprint)
			{
				_appliedMcpFingerprint = fingerprint;
				Backend.SetMcpConfiguration(configuration);
			}

			RaiseState();
		}

		private McpConfiguration BuildMcpConfiguration()
		{
			McpConfiguration configuration = new McpConfiguration();
			ParleyUserSettings settings = ParleyUserSettings.instance;
			ISecretStore store = SecretStores.Default;
			Record.EnabledMcpServerIds.RemoveAll(id => settings.FindMcpServer(id) == null);
			foreach (string id in Record.EnabledMcpServerIds)
			{
				configuration.Servers.Add(McpServerResolver.Resolve(settings.FindMcpServer(id), store));
			}

			if (Profile.Kind != ProfileKind.Local)
			{
				foreach (string name in Record.DisabledExternalMcpServers)
				{
					if (!configuration.HasServer(name) && !McpServerResolver.IsReserved(name))
					{
						configuration.DisabledExternal.Add(name);
					}
				}
			}

			return configuration;
		}

		private static void RenameInvocations(List<SkillInvocation> skills, string previousName, string name)
		{
			if (skills == null || previousName == name)
			{
				return;
			}

			bool exists = skills.Exists(skill => skill.Name == name);
			if (exists)
			{
				skills.RemoveAll(skill => skill.Name == previousName);
				return;
			}

			foreach (SkillInvocation skill in skills)
			{
				if (skill.Name == previousName)
				{
					skill.Name = name;
				}
			}
		}

		private static bool SetMembership(List<string> list, IEnumerable<string> names, bool member)
		{
			bool changed = false;
			foreach (string name in names)
			{
				if (member && !list.Contains(name))
				{
					list.Add(name);
					changed = true;
				}
				else if (!member)
				{
					changed |= list.Remove(name);
				}
			}

			return changed;
		}

		private void InitializeSkills(bool useDefaultAutoSkills)
		{
			ParleyUserSettings settings = ParleyUserSettings.instance;
			Record.DisabledExternalSkills ??= new List<string>();
			if (Record.EnabledLibrarySkills == null)
			{
				Record.EnabledLibrarySkills = new List<string>();
				foreach (string name in SkillLibrary.Names())
				{
					if (settings.IsLibrarySkillDefault(name))
					{
						Record.EnabledLibrarySkills.Add(name);
					}
				}
			}

			if (useDefaultAutoSkills)
			{
				Record.PendingAutoSkills = new List<SkillInvocation>();
				foreach (AutoSkill skill in settings.AutoSkills)
				{
					if (!string.IsNullOrWhiteSpace(skill.Name))
					{
						Record.PendingAutoSkills.Add(new SkillInvocation { Name = skill.Name.Trim(), Arguments = skill.Arguments ?? string.Empty });
					}
				}
			}

			if (Record.AutoSkills == null)
			{
				Record.AutoSkills = new List<SkillInvocation>();
				foreach (SkillInvocation skill in Record.PendingAutoSkills ?? new List<SkillInvocation>())
				{
					Record.AutoSkills.Add(new SkillInvocation { Name = skill.Name, Arguments = skill.Arguments });
				}
			}
		}

		private void ApplySkills()
		{
			_skillConfiguration = BuildSkillConfiguration();
			string fingerprint = _skillConfiguration.Fingerprint();
			if (fingerprint != _appliedSkillFingerprint)
			{
				_appliedSkillFingerprint = fingerprint;
				Backend.SetSkillConfiguration(_skillConfiguration);
			}

			RaiseState();
		}

		private SkillConfiguration BuildSkillConfiguration()
		{
			SkillConfiguration configuration = new SkillConfiguration { LibraryRoot = SkillLibrary.Root, LibraryFolder = SkillLibrary.Folder };
			configuration.RoleInstructions = Record.RoleInstructions;
            if (Record.RoleAllowedTargets?.Count > 0)
            {
                configuration.RoleInstructions += "\n\n# Delegation\nAllowed targets: " +
                    string.Join(", ", Record.RoleAllowedTargets) + ". Use delegate_to_agent with context_mode " +
                    "summary or last_messages. If native tools are unavailable, emit a standalone " +
                    "<parley_delegate target=\"skill:name\" mode=\"last_messages\">task</parley_delegate> tag " +
                    "outside code fences. Finish the turn after delegation; child results arrive in a new turn.";
            }
			foreach (string name in SkillLibrary.Names())
			{
				configuration.LibraryNames.Add(name);
			}

			Record.EnabledLibrarySkills.RemoveAll(name => !configuration.LibraryNames.Contains(name));
			foreach (string name in configuration.LibraryNames)
			{
				if (!Record.EnabledLibrarySkills.Contains(name))
				{
					configuration.Disabled.Add(name);
				}
			}

			foreach (string name in Record.DisabledExternalSkills)
			{
				if (!configuration.LibraryNames.Contains(name))
				{
					configuration.Disabled.Add(name);
				}
			}

			return configuration;
		}

		private void AddAutoSkills(UserTurn turn, List<SkillInvocation> skills)
		{
			List<string> commands = new ();
			foreach (SkillInvocation skill in skills)
			{
				if (IsSkillEnabled(skill.Name))
				{
					turn.Skills.Add(new SkillInvocation { Name = skill.Name, Arguments = skill.Arguments });
					commands.Add(skill.ToCommand());
				}
			}

			if (commands.Count > 0)
			{
				AddNotice(NoticeLevel.Info, "Auto skills: " + string.Join(", ", commands));
			}
		}

		private void RestoreAutoSkills(List<SkillInvocation> skills)
		{
			if (skills == null || Record.PendingAutoSkills == null)
			{
				return;
			}

			for (int i = skills.Count - 1; i >= 0; i--)
			{
				if (!IsAutoSkillPending(skills[i].Name))
				{
					Record.PendingAutoSkills.Insert(0, skills[i]);
				}
			}
		}

		private static bool HasCommand(List<SlashCommandInfo> commands, string name)
		{
			foreach (SlashCommandInfo command in commands)
			{
				if (string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}

			return false;
		}

		private void ReportStartFailure(Exception exception)
		{
			_hasExecutionError = true;
			Record.ExecutionStatus = ChatExecutionStatus.Error;
			AddNotice(NoticeLevel.Error, exception.Message);
			if (exception is AgentSetupException)
			{
				AuthMessage = exception.Message;
			}
		}

		private void AddUserEntry(UserTurn turn)
		{
			_currentAssistant = null;
			TranscriptEntry entry = new TranscriptEntry { Role = EntryRole.User };
			if (!string.IsNullOrEmpty(turn.Text))
			{
				entry.Blocks.Add(new TranscriptBlock { Kind = BlockKind.Text, Text = turn.Text, IsFinished = true });
			}

			foreach (ChatAttachment attachment in turn.Attachments)
			{
				entry.Blocks.Add(attachment.Kind == AttachmentKind.Image
					? new TranscriptBlock { Kind = BlockKind.Image, Text = attachment.Label, MediaType = attachment.MediaType, Data = attachment.Base64, IsFinished = true }
					: new TranscriptBlock { Kind = BlockKind.Notice, Text = "Attached: " + attachment.Label, IsFinished = true });
			}

			Record.Entries.Add(entry);
			OnEntryAdded?.Invoke(entry);
		}

		private void AddAssistantBlock(TranscriptBlock block)
		{
			if (_currentAssistant == null)
			{
				_currentAssistant = new TranscriptEntry { Role = EntryRole.Assistant };
				Record.Entries.Add(_currentAssistant);
				OnEntryAdded?.Invoke(_currentAssistant);
			}

			_currentAssistant.Blocks.Add(block);
			OnBlockAdded?.Invoke(_currentAssistant, block);
		}

		private void AddNotice(NoticeLevel level, string text)
		{
			if (string.IsNullOrWhiteSpace(text))
			{
				return;
			}

			_currentAssistant = null;
			TranscriptEntry entry = new TranscriptEntry { Role = EntryRole.Notice };
			entry.Blocks.Add(new TranscriptBlock { Kind = BlockKind.Notice, Level = level, Text = text.Trim(), IsFinished = true });
			Record.Entries.Add(entry);
			OnEntryAdded?.Invoke(entry);
		}

		private void ExpireUnresolvedRequests()
		{
			foreach (TranscriptEntry entry in Record.Entries)
			{
				foreach (TranscriptBlock block in entry.Blocks)
				{
					if (block.Kind == BlockKind.Request && string.IsNullOrEmpty(block.Resolution))
					{
						block.Resolution = "No longer pending (the agent restarted)";
					}

					if (block.Kind == BlockKind.ToolUse && !block.IsFinished)
					{
						block.IsFinished = true;
					}
				}
			}
		}

		private void TrackToolUse(TranscriptBlock block)
		{
			JObject input = block.Input;
			switch (block.ToolName)
			{
				case "TodoWrite":
					var checklist = global::Parley.Core.ToolPlan.Parse(input.ToString(Newtonsoft.Json.Formatting.None));
					if (checklist?.Items != null)
					{
						_todos.Clear();
						int index = 0;
						for (int i = 0; i < checklist.Items.Count; i++)
						{
							var todo = checklist.Items[i];
							_todos.Add(new TodoItem
							{
								Id = todo.Id ?? (index++).ToString(),
								Content = todo.Text,
								Status = todo.Status ?? "pending",
								ActiveForm = todo.ActiveForm,
							});
						}

						RaiseState();
					}

					break;
				case "TaskCreate":
					_pendingTaskCreates[block.ToolUseId ?? string.Empty] = new TodoItem
					{
						Content = (string)input["subject"] ?? (string)input["description"],
						ActiveForm = (string)input["activeForm"] ?? (string)input["active_form"],
						Status = "pending",
					};

					break;
				case "TaskUpdate":
					string taskId = (string)input["taskId"] ?? (string)input["id"] ?? (string)input["task_id"];
					TodoItem item = _todos.Find(todo => todo.Id == taskId);
					if (item == null)
					{
						break;
					}

					string status = (string)input["status"];
					if (status == "deleted")
					{
						_todos.Remove(item);
					}
					else
					{
						item.Status = status ?? item.Status;
						item.ActiveForm = (string)input["activeForm"] ?? (string)input["active_form"] ?? item.ActiveForm;
						item.Content = (string)input["subject"] ?? item.Content;
					}

					RaiseState();
					break;
				case PendingRequest.ExitPlanModeTool:
					string plan = (string)input["plan"];
					if (!string.IsNullOrEmpty(plan))
					{
						Record.LatestPlan = plan;
						RaiseState();
					}

					break;
			}
		}

		private void TrackToolResult(TranscriptBlock block)
		{
			if (block.ToolName != "TaskCreate" || block.IsError || !_pendingTaskCreates.TryGetValue(block.ToolUseId ?? string.Empty, out TodoItem item))
			{
				return;
			}

			_pendingTaskCreates.Remove(block.ToolUseId ?? string.Empty);
			string id = ((block.StructuredResult as JObject)?["task"] as JObject)?["id"]?.ToString();
			if (string.IsNullOrEmpty(id))
			{
				return;
			}

			item.Id = id;
			_todos.Add(item);
			RaiseState();
		}

		private bool ContainsSkill(string name)
		{
			foreach (SkillInfo skill in _skills)
			{
				if (skill.Name == name)
				{
					return true;
				}
			}

			return false;
		}

		private void RaiseState()
		{
			if (_disposed)
			{
				return;
			}

			UpdateExecutionState();
			OnStateChanged?.Invoke();
		}

		private void UpdateExecutionState()
		{
			if (!HasActiveWork)
			{
				Record.ActiveSkillId = null;
			}

			if (_requests.Count > 0)
			{
				Record.ExecutionStatus = ChatExecutionStatus.WaitingApproval;
			}
			else if (HasActiveWork)
			{
				Record.ExecutionStatus = ChatExecutionStatus.Streaming;
			}
			else if (Record.ExecutionStatus == ChatExecutionStatus.Streaming ||
				Record.ExecutionStatus == ChatExecutionStatus.WaitingApproval)
			{
				Record.ExecutionStatus = _hasExecutionError || LastTurn?.IsError == true ? ChatExecutionStatus.Error :
					LastTurn?.Subtype == "interrupted" ? ChatExecutionStatus.Interrupted : ChatExecutionStatus.Idle;
			}
		}

		private void QueueDelta(Dictionary<TranscriptBlock, StringBuilder> pending, TranscriptBlock block, string delta)
		{
			if (!pending.TryGetValue(block, out StringBuilder buffer))
			{
				buffer = new StringBuilder();
				pending[block] = buffer;
			}

			buffer.Append(delta);
			if (!_deltaFlushScheduled)
			{
				_deltaFlushScheduled = true;
				EditorApplication.update += DeltaFlushTick;
			}
		}

		private void DeltaFlushTick()
		{
			if (EditorApplication.timeSinceStartup - _lastDeltaFlush >= DeltaFlushIntervalSeconds)
			{
				FlushDeltas();
			}
		}

		private void FlushDeltas()
		{
			if (_deltaFlushScheduled)
			{
				_deltaFlushScheduled = false;
				EditorApplication.update -= DeltaFlushTick;
			}

			_lastDeltaFlush = EditorApplication.timeSinceStartup;
			if (_pendingText.Count == 0 && _pendingInput.Count == 0)
			{
				return;
			}

			foreach (KeyValuePair<TranscriptBlock, StringBuilder> pair in _pendingText)
			{
				pair.Key.Text += pair.Value.ToString();
				_flushedBlocks.Add(pair.Key);
			}

			foreach (KeyValuePair<TranscriptBlock, StringBuilder> pair in _pendingInput)
			{
				pair.Key.PartialInputJson += pair.Value.ToString();
				_flushedBlocks.Add(pair.Key);
			}

			_pendingText.Clear();
			_pendingInput.Clear();
			try
			{
				foreach (TranscriptBlock block in _flushedBlocks)
				{
					OnBlockChanged?.Invoke(block);
				}
			}
			finally
			{
				_flushedBlocks.Clear();
			}
		}

		void IAgentSink.CapabilitiesChanged(BackendCapabilities capabilities)
		{
			Capabilities = capabilities ?? new BackendCapabilities();
			RaiseState();
		}

		void IAgentSink.SessionStarted(SessionInfo info)
		{
			Info = info;
			if (!string.IsNullOrEmpty(info.Model))
			{
				Model = info.Model;
			}

			Record.Mode = info.Mode;
			if (Capabilities.Commands.Count == 0)
			{
				foreach (string command in info.SlashCommands)
				{
					Capabilities.Commands.Add(new SlashCommandInfo { Name = command });
				}
			}

			RaiseState();
		}

		void IAgentSink.BlockStarted(BlockStartRequest request)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
			if (_blocksByKey.ContainsKey(request.Key))
			{
				return;
			}

			TranscriptBlock block = new TranscriptBlock
			{
				Kind = request.Kind,
				ParentToolUseId = request.ParentToolUseId,
				ToolUseId = request.ToolUseId,
				ToolName = request.ToolName,
			};

			_blocksByKey[request.Key] = block;
			if (!string.IsNullOrEmpty(request.ToolName))
			{
				_blocksByToolId[request.ToolUseId] = block;
			}

			AddAssistantBlock(block);
		}

		void IAgentSink.TextDelta(string key, string delta)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
			if (string.IsNullOrEmpty(delta))
			{
				return;
			}

			if (!_blocksByKey.TryGetValue(key, out TranscriptBlock block))
			{
				block = new TranscriptBlock { Kind = BlockKind.Text };
				_blocksByKey[key] = block;
				AddAssistantBlock(block);
			}

			QueueDelta(_pendingText, block, delta);
            if (Orchestration != null && Record.RoleAllowedTargets?.Count > 0 &&
                block.Kind == BlockKind.Text && string.IsNullOrEmpty(block.ParentToolUseId))
            {
                if (!_delegationParsers.TryGetValue(key, out DelegationStreamParser parser))
                    _delegationParsers[key] = parser = new DelegationStreamParser();
                parser.Feed(delta);
            }
		}

		void IAgentSink.ToolInputDelta(string key, string partialJson)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
			if (_blocksByKey.TryGetValue(key, out TranscriptBlock block) && !string.IsNullOrEmpty(partialJson))
			{
				QueueDelta(_pendingInput, block, partialJson);
			}
		}

		void IAgentSink.BlockFinalized(BlockFinalizeRequest request)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
			FlushDeltas();
			bool streamedTextMatches = _blocksByKey.TryGetValue(request.Key, out TranscriptBlock streamedBlock) &&
                (string.IsNullOrEmpty(request.Text) || streamedBlock.Text == request.Text);
			if (!_blocksByKey.TryGetValue(request.Key, out TranscriptBlock block))
			{
				block = new TranscriptBlock { Kind = request.Kind, ParentToolUseId = request.ParentToolUseId };
				_blocksByKey[request.Key] = block;
				AddAssistantBlock(block);
			}

			if (request.Kind == BlockKind.ToolUse)
			{
				block.ToolUseId = request.ToolUseId;
				block.ToolName = request.ToolName;
				block.Input = request.Input ?? new JObject();
				block.PartialInputJson = null;
				if (!string.IsNullOrEmpty(request.ToolUseId))
				{
					_blocksByToolId[request.ToolUseId] = block;
				}

				try
				{
					TrackToolUse(block);
				}
				catch (Exception exception)
				{
					UnityEngine.Debug.LogWarning($"[Parley] Could not read {request.ToolName} input: {exception.Message}");
				}
			}
			else if (!string.IsNullOrEmpty(request.Text) || string.IsNullOrEmpty(block.Text))
			{
				block.Text = request.Text ?? string.Empty;
			}

			block.IsFinished = request.Kind != BlockKind.ToolUse;
			_usage.BlockFinalized(request);
			OnBlockChanged?.Invoke(block);
            if (Orchestration != null && request.Kind == BlockKind.Text &&
                string.IsNullOrEmpty(request.ParentToolUseId) && string.IsNullOrEmpty(block.ParentToolUseId))
            {
                if (!streamedTextMatches || !_delegationParsers.TryGetValue(request.Key, out DelegationStreamParser parser))
                {
                    parser = new DelegationStreamParser();
                    parser.Feed(block.Text);
                }
                foreach (DelegationRequest parsed in parser.Complete())
                {
                    try
                    {
                        Orchestration?.Submit(this, new DelegationRequest(request.Key + ":" + parsed.RequestId,
                            parsed.TargetSkill, parsed.TaskSummary, parsed.ContextMode));
                    }
                    catch (InvalidOperationException exception) { AddNotice(NoticeLevel.Warning, exception.Message); }
                }
                _delegationParsers.Remove(request.Key);
            }
		}

		void IAgentSink.ToolResult(ToolResultRequest request)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
			_usage.ToolResult(request);
			if (string.IsNullOrEmpty(request.ToolUseId) || !_blocksByToolId.TryGetValue(request.ToolUseId, out TranscriptBlock block))
			{
				return;
			}

			block.Result = request.Text;
			block.IsError = request.IsError;
			block.StructuredResult = request.Structured;
			block.IsFinished = true;
			TrackToolResult(block);
			OnBlockChanged?.Invoke(block);
		}

		void IAgentSink.RequestRaised(PendingRequest request)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
			_requests[request.Id] = request;
			TranscriptBlock block = new TranscriptBlock
			{
				Kind = BlockKind.Request,
				RequestId = request.Id,
				ToolName = request.ToolName,
				ToolUseId = request.ToolUseId,
				Input = request.Input,
				ParentToolUseId = null,
			};

			_requestBlocks[request.Id] = block;
			if (request.Kind == RequestKind.PlanApproval)
			{
				string plan = (string)request.Input["plan"];
				if (!string.IsNullOrEmpty(plan))
				{
					Record.LatestPlan = plan;
				}
			}

			AddAssistantBlock(block);
			OnRequestRaised?.Invoke(request);
			RaiseState();
		}

		void IAgentSink.RequestCancelled(string requestId)
		{
			if (!_requests.Remove(requestId))
			{
				return;
			}

			if (_requestBlocks.TryGetValue(requestId, out TranscriptBlock block) && string.IsNullOrEmpty(block.Resolution))
			{
				block.Resolution = "Cancelled";
				OnBlockChanged?.Invoke(block);
			}

			RaiseState();
		}

		void IAgentSink.BackgroundTaskChanged(BackgroundTaskInfo task)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
			if (string.IsNullOrEmpty(task.TaskId))
			{
				return;
			}

			if (_tasks.TryGetValue(task.TaskId, out BackgroundTaskInfo existing))
			{
				existing.ToolUseId ??= task.ToolUseId;
				existing.Status = task.Status ?? existing.Status;
				existing.Description = task.Description ?? existing.Description;
				existing.LastToolName = task.LastToolName ?? existing.LastToolName;
				existing.Summary = task.Summary ?? existing.Summary;
				existing.TaskType = task.TaskType ?? existing.TaskType;
			}
			else
			{
				_tasks[task.TaskId] = task;
			}

			RaiseState();
		}

		void IAgentSink.ModeChanged(PermissionMode mode)
		{
            PermissionMode limited = Orchestration?.LimitMode(this, mode) ?? mode;
            if (limited != mode)
            {
                Backend.SetPermissionMode(limited);
                return;
            }
            PermissionMode previous = Record.Mode;
			Record.Mode = mode;
            Orchestration?.PermissionsChanged(this, previous);
			RaiseState();
		}

		void IAgentSink.ContextUsage(long usedTokens, long maxTokens)
		{
			ContextUsed = usedTokens;
			ContextMax = maxTokens;
			RaiseState();
		}

		void IAgentSink.RateLimitsChanged(RateLimits limits)
		{
			if (limits == null)
			{
				return;
			}

			RateLimits = RateLimits == null ? limits : RateLimits.MergedWith(limits);
			RaiseState();
		}

		void IAgentSink.UsageReported(UsageReport report)
		{
			if (_usage.Report(report, Model, DateTime.UtcNow))
			{
				RaiseState();
			}
		}

		void IAgentSink.McpStatusChanged(IReadOnlyList<McpServerStatus> servers)
		{
			_mcpStatuses.Clear();
			_mcpStatuses.AddRange(servers);
			if (Profile.Kind != ProfileKind.Local)
			{
				foreach (string name in Record.DisabledExternalMcpServers)
				{
					if (FindMcpStatus(name, true) == null && !McpServerResolver.IsReserved(name))
					{
						_mcpStatuses.Add(new McpServerStatus { Name = name, State = McpConnectionState.Disabled, IsExternal = true });
					}
				}
			}

			RaiseState();
		}

		void IAgentSink.SkillsChanged(IReadOnlyList<SkillInfo> skills)
		{
			_skills.Clear();
			_skills.AddRange(skills);
			foreach (string name in Record.DisabledExternalSkills)
			{
				if (!ContainsSkill(name) && name.IndexOf(':') < 0)
				{
					_skills.Add(new SkillInfo { Name = name });
				}
			}

			RaiseState();
		}

		void IAgentSink.Notice(NoticeLevel level, string text)
		{
			AddNotice(level, text);
		}

		void IAgentSink.TurnCompleted(TurnResult result)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
			LastTurn = result;
			Record.ExecutionStatus = result.IsError ? ChatExecutionStatus.Error :
				result.Subtype == "interrupted" ? ChatExecutionStatus.Interrupted : ChatExecutionStatus.Idle;
			_usage.CompleteTurn(result);
			if (result.CostUsd.HasValue)
			{
				Record.CostUsd = result.CostUsd.Value;
			}

			_currentAssistant = null;
			Save();
			if (!IsPreview)
			{
				ChatTabInstaller.RequestAssetRefresh();
			}
			RaiseState();
			OnTurnCompleted?.Invoke();
            Orchestration?.TurnCompleted(this, result);
		}

		void IAgentSink.AuthRequired(string message)
		{
			AuthMessage = string.IsNullOrWhiteSpace(message) ? "Sign-in required." : message;
			RaiseState();
		}

		void IAgentSink.Exited(string reason, bool unexpected)
		{
            if (_disposed || _ignoreTurnCallbacks) return;
            Orchestration?.FailTurn(this, reason ?? "Agent exited.");
			foreach (BackgroundTaskInfo task in _tasks.Values)
			{
				if (task.Status == "running" || task.Status == "pending")
				{
					task.Status = "interrupted";
					Record.ExecutionStatus = ChatExecutionStatus.Interrupted;
				}
			}

			foreach (PendingRequest request in _requests.Values)
			{
				if (_requestBlocks.TryGetValue(request.Id, out TranscriptBlock block))
				{
					block.Resolution = "Interrupted (the agent exited)";
					OnBlockChanged?.Invoke(block);
				}
			}

			_requests.Clear();

			if (unexpected)
			{
				_hasExecutionError = true;
				Record.ExecutionStatus = ChatExecutionStatus.Error;
				AddNotice(NoticeLevel.Error, reason);
			}

			RaiseState();
		}
	}
}
