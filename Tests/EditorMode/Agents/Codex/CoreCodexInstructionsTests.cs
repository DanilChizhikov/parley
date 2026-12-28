using DTech.Parley.Editor;
using DTech.Parley.Editor.Agents;
using DTech.Parley.Editor.Secrets;
using NUnit.Framework;
using Parley.Core.Codex;

namespace DTech.Parley.Tests.EditorMode
{
    public sealed class CoreCodexInstructionsTests
    {
        [TestCase("Project guidance and enabled skills")]
        [TestCase("")]
        [TestCase(null)]
        public void CustomInstructionsStayAtThreadScopeWithoutOverridingNativePlan(string instructions)
        {
            ParleyProfile profile = ParleyProfile.CreateCodex("Synthetic Codex", CodexAuthMethod.CliDefault);
            CoreSecretStore secrets = new (new MemorySecretStore());
            CoreBackendFactory factory = new (profile, secrets);

            CodexOptions options = factory.BuildCodexOptions("synthetic-codex",
                ("synthetic-model", "high", instructions));

            Assert.AreEqual(instructions, options.ThreadDeveloperInstructions);
            Assert.IsNull(options.DeveloperInstructions);
            Assert.IsTrue(options.UseNativeToolPolicy);
            Assert.AreEqual("synthetic-codex", options.Executable);
            Assert.AreEqual("synthetic-model", options.Model);
            Assert.AreEqual("high", options.ReasoningEffort);
            Assert.IsNull(options.NativeHome);
            Assert.IsNull(options.ApiKey);
        }
    }
}
