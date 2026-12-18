using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DTech.Parley.Editor;
using DTech.Parley.Editor.Agents;
using DTech.Parley.Editor.Agents.Claude;
using DTech.Parley.Editor.Sessions;
using DTech.Parley.Editor.Tools;
using NUnit.Framework;
using UnityEngine.TestTools;
using CoreTask = global::Parley.Core.BackgroundTask;

namespace DTech.Parley.Tests.EditorMode
{
    /// <summary>Claude keeps working between turns: background tasks are reported and its own turns are announced.</summary>
    public sealed class CoreBackgroundActivityTests
    {
        [UnityTest]
        public IEnumerator ReportsBackgroundTasksAndStopsTasksThatEndWithoutANotification()
        {
            RecordingSink sink = new ();
            CoreSessionHost host = CreateHost(sink);
            CoreTask docs = new ("a1", "local_agent", "Review docs") { ToolUseId = "agent_call", Activity = "Reading notes" };
            CoreTask tests = new ("b2", "local_bash", "Run tests") { ToolUseId = "bash_call" };

            host.OnBackgroundTasksChanged(new[] { docs, tests });
            host.OnBackgroundTaskFinished(docs with { Status = "completed", Summary = "Docs are fine." });
            host.OnBackgroundTasksChanged(Array.Empty<CoreTask>());
            yield return WaitFor(() => TaskEvents(sink).Length >= 4);

            CollectionAssert.AreEqual(new[] { "task:a1:running", "task:b2:running", "task:a1:completed", "task:b2:stopped" },
                TaskEvents(sink));
        }

        [Test]
        public void AnnouncesATurnClaudeStartsOnItsOwnOnce()
        {
            RecordingSink sink = new ();
            CoreSessionHost host = CreateHost(sink);
            Guid turn = Guid.NewGuid();
            global::Parley.Core.SessionContext context = new (Guid.NewGuid(), ProjectPaths.Root);

            host.PublishAsync(new global::Parley.Core.TurnStarted(turn, context) { IsContinuation = true });
            global::Parley.Core.BackendNotice marker = new (global::Parley.Core.TurnStarted.ContinuationNotice, "Claude continued.");
            host.PublishAsync(new global::Parley.Core.BackendEventReceived(turn, marker));

            CollectionAssert.AreEqual(new[] { "Info:Claude continued after background work." }, sink.Notices);
        }

        [Test]
        public void ASavedRunningTaskIsShownAsStoppedAfterTheEditorRestarts()
        {
            ParleyProfile profile = ParleyProfile.CreateClaude("Tasks", ClaudeAuthMethod.CliDefault);
            SessionRecord record = new ()
            {
                ProfileId = profile.Id,
                Kind = profile.Kind,
                BackgroundTasks = new List<BackgroundTaskInfo>
                {
                    new () { TaskId = "a1", Status = "running", Description = "Review docs" },
                    new () { TaskId = "b2", Status = "completed", Description = "Run tests" }
                }
            };

            using ChatSession session = new (profile, record, true,
                (selected, saved, sink) => new ClaudeCodeBackend(selected, sink, new ToolCatalog(Array.Empty<IParleyTool>()),
                    saved.BackendSessionId, saved.Mode, true));

            Assert.AreEqual("stopped", session.Tasks.Single(task => task.TaskId == "a1").Status);
            Assert.AreEqual("completed", session.Tasks.Single(task => task.TaskId == "b2").Status);
            Assert.IsFalse(session.HasActiveWork);
        }

        private static CoreSessionHost CreateHost(RecordingSink sink)
        {
            CorePlanLimits limits = new (_ => Task.FromResult<global::Parley.Core.PlanLimitsReported>(null), _ => { });
            return new CoreSessionHost(sink, _ => { }, () => DTech.Parley.Editor.PermissionMode.Default, limits);
        }

        private static string[] TaskEvents(RecordingSink sink) => sink.Events.Where(item => item.StartsWith("task:")).ToArray();

        private static IEnumerator WaitFor(Func<bool> condition)
        {
            for (int frame = 0; frame < 200 && !condition(); frame++)
            {
                yield return null;
            }
        }
    }
}
