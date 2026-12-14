using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DTech.Parley.Editor.Agents;
using DTech.Parley.Editor.UI;
using DTech.Parley.Tests.EditorMode;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Parley.Core;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using PermissionMode = DTech.Parley.Editor.PermissionMode;

namespace DTech.Parley.Editor.Tests
{
    internal sealed class CoreInteractiveRequestTests
    {
        private const string QUESTIONS = "{\"questions\":[" +
            "{\"id\":\"a\",\"question\":\"Color?\",\"options\":[{\"label\":\"Blue\"},{\"label\":\"Red\"}]}," +
            "{\"id\":\"b\",\"question\":\"Sizes?\",\"multiSelect\":true,\"options\":[{\"label\":\"Small\"}]}]}";

        [Test]
        public async Task QuestionCardSubmitsSelectedAndCustomAnswersThroughCore()
        {
            RecordingSink sink = new ();
            CoreSessionHost host = new (sink, _ => { }, () => PermissionMode.Plan, null);
            using CancellationTokenSource deadline = new (TimeSpan.FromSeconds(5));
            ToolCall call = new ("q", PendingRequest.AskUserQuestionTool, QUESTIONS);
            ApprovalRequest request = new (Guid.NewGuid(), call);
            ValueTask<ApprovalDecision> pending = host.RequestApprovalAsync(request, deadline.Token);
            EditorWindow window = ScriptableObject.CreateInstance<EditorWindow>();
            try
            {
                PendingRequest question = sink.Requests.Single();
                Assert.AreEqual(RequestKind.Question, question.Kind);
                QuestionCard card = new (question, (answer, _) => host.Respond(question, answer));
                window.Show();
                window.rootVisualElement.Add(card);
                Button submit = card.Q<Button>(className: "pl-button--primary");
                Assert.IsFalse(submit.enabledSelf);
                var options = card.Query<Toggle>().ToList();
                options.Single(option => option.text == "Blue").value = true;
                Assert.IsFalse(submit.enabledSelf);
                options.Single(option => option.text == "Small").value = true;
                card.Query<TextField>(className: "pl-question__other-field").ToList().Last().value = "Custom";
                Assert.IsTrue(submit.enabledSelf);
                typeof(Clickable).GetMethod("SimulateSingleClick", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(submit.clickable, new object[] { null, 0 });

                ApprovalDecision decision = await pending;
                Assert.IsTrue(decision.Allowed);
                JObject updated = JObject.Parse(decision.UpdatedArgumentsJson);
                Assert.IsTrue(JToken.DeepEquals(question.Input["questions"], updated["questions"]));
                Assert.AreEqual("Blue", (string)updated["answers"]["Color?"]);
                CollectionAssert.AreEqual(new[] { "Small", "Custom" }, updated["answers"]["Sizes?"].ToObject<string[]>());
            }
            finally
            {
                host.Close();
                window.Close();
            }
        }

        [Test]
        public async Task DeniedPlanReviewPreservesFeedbackWithoutApprovingTools()
        {
            RecordingSink sink = new ();
            CoreSessionHost host = new (sink, _ => { }, () => PermissionMode.Plan, null);
            Decision denial = Decision.Deny("Revise the plan");
            sink.OnRequest = pending => host.Respond(pending, denial);
            ToolCall call = new ("plan", "ExitPlanMode", "{\"plan\":\"Review\"}") { IsPlanReview = true };
            ApprovalRequest request = new (Guid.NewGuid(), call);
            ApprovalDecision result = await host.RequestApprovalAsync(request, CancellationToken.None);

            Assert.AreEqual(RequestKind.PlanApproval, sink.Requests.Single().Kind);
            Assert.AreSame(denial, host.PlanDecision);
            Assert.IsFalse(result.Allowed);
            Assert.AreEqual(denial.Message, result.Message);
        }
    }
}
