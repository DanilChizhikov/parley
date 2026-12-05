using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Parley.Core;
using Parley.Core.Codex;

namespace DTech.Parley.Editor.Agents
{
    internal sealed class CoreSessionHost : ISessionHost
    {
        private readonly IAgentSink _sink;
        private readonly Action<string> _sessionChanged;
        private readonly Func<PermissionMode> _mode;
        private readonly CorePlanLimits _limits;
        private readonly Dictionary<string, TaskCompletionSource<Decision>> _approvals = new ();
        private string _streamKey;
        private BlockKind _streamKind;
        private Guid _turn;
        private TurnResult _turnResult;
        private bool _disposed;

        public Decision PlanDecision { get; private set; }

        public CoreSessionHost(IAgentSink sink, Action<string> sessionChanged, Func<PermissionMode> mode, CorePlanLimits limits)
        {
            _sink = sink;
            _sessionChanged = sessionChanged;
            _mode = mode;
            _limits = limits;
        }

        public ValueTask PublishAsync(SessionEvent message)
        {
            if (_disposed)
            {
                return default;
            }

            return new ValueTask(MainThread.InvokeAsync(() => Publish(message), CancellationToken.None));
        }

        public async ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            JObject input = ReadObject(request.Call.ArgumentsJson);
            string name = request.Call.IsPlanReview ? PendingRequest.ExitPlanModeTool : request.Call.Name;
            PendingRequest pending = new ()
            {
                Id = request.Call.Id,
                ToolUseId = request.Call.Id,
                ToolName = name,
                Input = input
            };
            Decision decision = await AskAsync(pending, cancellationToken);
            if (request.Call.IsPlanReview)
            {
                PlanDecision = decision;
            }

            JObject update = decision.UpdatedInput;
            string arguments = update != null && !JToken.DeepEquals(input, update) ? update.ToString(Formatting.None) : null;
            return new ApprovalDecision(decision.Allow, arguments, decision.Message);
        }

        public async Task<Decision> AskAsync(PendingRequest request, CancellationToken cancellationToken)
        {
            TaskCompletionSource<Decision> completion = new (TaskCreationOptions.RunContinuationsAsynchronously);
            await MainThread.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    completion.TrySetCanceled();
                    return;
                }

                _approvals.Add(request.Id, completion);
                _sink.RequestRaised(request);
            }, cancellationToken);

            using CancellationTokenRegistration registration = cancellationToken.Register(() => completion.TrySetCanceled());
            try
            {
                return await completion.Task;
            }
            finally
            {
                await MainThread.InvokeAsync(() =>
                {
                    if (_approvals.Remove(request.Id) && !_disposed)
                    {
                        _sink.RequestCancelled(request.Id);
                    }
                }, CancellationToken.None);
            }
        }

        public void Respond(PendingRequest request, Decision decision)
        {
            if (_approvals.TryGetValue(request.Id, out TaskCompletionSource<Decision> completion))
            {
                _approvals.Remove(request.Id);
                completion.TrySetResult(decision);
            }
        }

        public void Close()
        {
            _disposed = true;
            foreach (TaskCompletionSource<Decision> approval in _approvals.Values)
            {
                approval.TrySetCanceled();
            }

            _approvals.Clear();
        }

        private void Publish(SessionEvent message)
        {
            if (_disposed)
            {
                return;
            }

            switch (message)
            {
                case TurnStarted started:
                    _turn = started.TurnId;
                    _turnResult = new TurnResult();
                    PlanDecision = null;
                    break;
                case BackendEventReceived received:
                    PublishBackendEvent(received.Event);
                    break;
                case TurnFinished finished:
                    FinishStream();
                    bool cancelled = finished.Status == TurnStatus.Cancelled;
                    bool failed = !cancelled && finished.Status != TurnStatus.Completed;
                    if (failed && finished.ErrorCode != null)
                    {
                        _sink.Notice(NoticeLevel.Warning, "Turn failed (" + finished.ErrorCode + ").");
                    }

                    TurnResult result = _turnResult ?? new TurnResult();
                    _turnResult = null;
                    result.IsError = failed;
                    result.Subtype = cancelled ? "interrupted" : failed ? "error" : "success";
                    result.ResultText = finished.ErrorCode;
                    _sink.TurnCompleted(result);
                    break;
            }
        }

        private void PublishBackendEvent(BackendEvent message)
        {
            switch (message)
            {
                case BackendSessionStarted started:
                    _sessionChanged(started.BackendSessionId);
                    _sink.SessionStarted(new SessionInfo { SessionId = started.BackendSessionId, Mode = _mode(), Cwd = ProjectPaths.Root });
                    break;
                case global::Parley.Core.TextDelta text:
                    Stream(BlockKind.Text, text.Text);
                    break;
                case ReasoningDelta reasoning:
                    Stream(BlockKind.Thinking, reasoning.Text);
                    break;
                case ToolStarted tool:
                    FinishStream();
                    string id = Key(tool.Call.Id);
                    _sink.BlockStarted(new BlockStartRequest(id, BlockKind.ToolUse, null, tool.Call.Id, tool.Call.Name));
                    _sink.BlockFinalized(new BlockFinalizeRequest(id, BlockKind.ToolUse, null, null, tool.Call.Id,
                        tool.Call.Name, ReadObject(tool.Call.ArgumentsJson)));
                    break;
                case global::Parley.Core.ToolInputDelta input:
                    _sink.ToolInputDelta(Key(input.CallId), input.PartialJson);
                    break;
                case ToolCompleted tool:
                    _sink.ToolResult(new ToolResultRequest(tool.CallId, tool.Result, tool.IsError, ReadStructured(tool.Result)));
                    break;
                case global::Parley.Core.UsageReported usage:
                    ReportUsage(usage);
                    break;
                case ContextUsageReported context:
                    _sink.ContextUsage(context.UsedTokens, context.WindowTokens);
                    break;
                case PlanLimitsReported limits:
                    _limits.Report(limits);
                    break;
                case BackendNotice notice:
                    _sink.Notice(NoticeLevel.Warning, notice.Message);
                    break;
                case CodexPlanUpdated plan:
                    foreach (CodexPlanStep step in plan.Steps)
                    {
                        Stream(BlockKind.Thinking, step.Text + " (" + step.Status + ")\n");
                    }
                    break;
            }
        }

        private void ReportUsage(global::Parley.Core.UsageReported usage)
        {
            long input = usage.InputIncludesCachedTokens ? Math.Max(0, usage.InputTokens - usage.CacheReadTokens) : usage.InputTokens;
            _turnResult.InputTokens += input;
            _turnResult.CacheCreationTokens += usage.CacheWriteTokens;
            _turnResult.CacheReadTokens += usage.CacheReadTokens;
            _turnResult.OutputTokens += usage.OutputTokens;
            UsageReport report = new (null, null, null, input, usage.CacheWriteTokens, usage.CacheReadTokens,
                usage.OutputTokens, usage.ReasoningTokens);
            _sink.UsageReported(report);
        }

        private void Stream(BlockKind kind, string text)
        {
            if (_streamKey == null || _streamKind != kind)
            {
                FinishStream();
                _streamKind = kind;
                _streamKey = Guid.NewGuid().ToString("N");
                _sink.BlockStarted(new BlockStartRequest(_streamKey, kind, null, null, null));
            }

            _sink.TextDelta(_streamKey, text);
        }

        private void FinishStream()
        {
            if (_streamKey != null)
            {
                _sink.BlockFinalized(new BlockFinalizeRequest(_streamKey, _streamKind, null, null, null, null, null));
                _streamKey = null;
            }
        }

        private string Key(string id) => _turn.ToString("N") + "/" + id;

        private static JObject ReadObject(string value) => ReadStructured(value) as JObject ?? new JObject();

        private static JToken ReadStructured(string value)
        {
            if (string.IsNullOrEmpty(value) || value[0] != '{' && value[0] != '[')
            {
                return null;
            }

            try
            {
                return JToken.Parse(value);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
