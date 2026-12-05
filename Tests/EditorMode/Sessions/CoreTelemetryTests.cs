using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DTech.Parley.Editor.Agents;
using DTech.Parley.Editor.Sessions;
using DTech.Parley.Tests.EditorMode;
using NUnit.Framework;
using Parley.Core;
using PermissionMode = DTech.Parley.Editor.PermissionMode;

namespace DTech.Parley.Editor.Tests
{
    internal sealed class CoreTelemetryTests
    {
        [Test]
        public async Task PublishesUsageAndContextForTheChatThatReceivedThem()
        {
            RecordingSink first = new ();
            RecordingSink second = new ();
            using CorePlanLimits firstLimits = new (_ => Task.FromResult<PlanLimitsReported>(null), first.RateLimitsChanged);
            using CorePlanLimits secondLimits = new (_ => Task.FromResult<PlanLimitsReported>(null), second.RateLimitsChanged);
            CoreSessionHost firstHost = new (first, _ => { }, () => PermissionMode.Default, firstLimits);
            CoreSessionHost secondHost = new (second, _ => { }, () => PermissionMode.Default, secondLimits);
            Guid turn = Guid.NewGuid();
            Guid otherTurn = Guid.NewGuid();
            await firstHost.PublishAsync(new TurnStarted(turn, new SessionContext(Guid.NewGuid(), ".")));
            await secondHost.PublishAsync(new TurnStarted(otherTurn, new SessionContext(Guid.NewGuid(), ".")));
            UsageReported one = new (100, 22) { CacheReadTokens = 70, InputIncludesCachedTokens = true, ReasoningTokens = 4 };
            UsageReported two = new (150, 10) { CacheReadTokens = 100, InputIncludesCachedTokens = true, ReasoningTokens = 3 };
            await firstHost.PublishAsync(new BackendEventReceived(turn, one));
            await firstHost.PublishAsync(new BackendEventReceived(turn, two));
            await firstHost.PublishAsync(new BackendEventReceived(turn, new ContextUsageReported(160, 1000)));
            await firstHost.PublishAsync(new BackendEventReceived(turn, new PlanLimitsReported(new PlanLimitWindow(28, null), null)));
            await firstHost.PublishAsync(new TurnFinished(turn, TurnStatus.Completed));
            await secondHost.PublishAsync(new TurnFinished(otherTurn, TurnStatus.Completed));

            UsageLog log = new ();
            UsageTracker tracker = new (null);
            tracker.Bind(log);
            tracker.BeginTurn("question", DateTime.UtcNow);
            foreach (UsageReport report in first.UsageReports)
            {
                tracker.Report(report, "model", DateTime.UtcNow);
            }

            UsageTotals total = UsageSummary.Build(log, 0).Total;
            Assert.AreEqual(2, total.Calls);
            Assert.AreEqual(282, total.Total);
            Assert.AreEqual(7, total.Reasoning);
            Assert.AreEqual(80, first.Turns[0].InputTokens);
            Assert.AreEqual(170, first.Turns[0].CacheReadTokens);
            Assert.AreEqual(32, first.Turns[0].OutputTokens);
            Assert.AreEqual((160L, 1000L), first.ContextUsages[0]);
            Assert.AreEqual(28, first.RateLimitUpdates[0].Session.Value.UsedPercent);
            Assert.IsEmpty(second.UsageReports);
            Assert.IsEmpty(second.ContextUsages);
            Assert.IsEmpty(second.RateLimitUpdates);
            Assert.AreEqual(0, second.Turns[0].InputTokens);
        }

        [Test]
        public async Task RetriesPlanLimitsAfterFailureAndCoalescesConcurrentReads()
        {
            int reads = 0;
            TaskCompletionSource<PlanLimitsReported> pending = new ();
            RecordingSink sink = new ();
            using CorePlanLimits limits = new (_ => ++reads == 1
                ? Task.FromException<PlanLimitsReported>(new IOException()) : pending.Task, sink.RateLimitsChanged);

            await limits.RefreshAsync();
            Assert.IsEmpty(sink.RateLimitUpdates);
            Task refresh = limits.RefreshAsync();
            await limits.RefreshAsync();
            pending.SetResult(new PlanLimitsReported(new PlanLimitWindow(20, null), new PlanLimitWindow(40, null)));
            await refresh;
            await limits.RefreshAsync();

            Assert.AreEqual(2, reads);
            Assert.AreEqual(1, sink.RateLimitUpdates.Count);
            Assert.AreEqual(20, sink.RateLimitUpdates[0].Session.Value.UsedPercent);
            Assert.AreEqual(40, sink.RateLimitUpdates[0].Weekly.Value.UsedPercent);
        }

        [Test]
        public async Task LateRefreshLeavesNewerStreamedLimitsIntact()
        {
            TaskCompletionSource<PlanLimitsReported> pending = new ();
            RecordingSink sink = new ();
            using CorePlanLimits limits = new (_ => pending.Task, sink.RateLimitsChanged);
            Task refresh = limits.RefreshAsync();
            limits.Report(new PlanLimitsReported(new PlanLimitWindow(70, null), null));
            pending.SetResult(new PlanLimitsReported(new PlanLimitWindow(60, null), null));
            await refresh;

            Assert.AreEqual(1, sink.RateLimitUpdates.Count);
            Assert.AreEqual(70, sink.RateLimitUpdates[0].Session.Value.UsedPercent);
        }

        [Test]
        public async Task ClosingChatCancelsPlanLimitsAndDropsLateResults()
        {
            CancellationToken token = default;
            TaskCompletionSource<PlanLimitsReported> pending = new ();
            RecordingSink sink = new ();
            using CorePlanLimits limits = new (cancellationToken =>
            {
                token = cancellationToken;
                return pending.Task;
            }, sink.RateLimitsChanged);
            Task refresh = limits.RefreshAsync();

            limits.Dispose();
            Assert.IsTrue(token.IsCancellationRequested);
            pending.SetResult(new PlanLimitsReported(new PlanLimitWindow(20, null), null));
            await refresh;

            Assert.IsEmpty(sink.RateLimitUpdates);
        }
    }
}
