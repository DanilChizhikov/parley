using System.Collections.Generic;
using DTech.Parley.Editor.Sessions;
using NUnit.Framework;

namespace DTech.Parley.Editor.Tests
{
    internal sealed class CorePermissionModesTests
    {
        [TestCase(ProfileKind.Local)]
        [TestCase(ProfileKind.Codex)]
        public void NonClaudeProfilesOfferTheirOriginalModes(ProfileKind kind)
        {
            ParleyProfile profile = new () { Kind = kind };
            List<PermissionMode> modes = CorePermissionModes.Available(profile);
            CollectionAssert.AreEqual(new[]
            {
                PermissionMode.Default, PermissionMode.AcceptEdits, PermissionMode.Plan,
                PermissionMode.BypassPermissions, PermissionMode.DontAsk
            }, modes);
        }

        [Test]
        public void ClaudeOffersAutoAndHonorsRestrictedBypass()
        {
            ParleyProfile profile = new () { Kind = ProfileKind.ClaudeCode, ExtraArguments = "--restricted" };
            List<PermissionMode> modes = CorePermissionModes.Available(profile);
            CollectionAssert.Contains(modes, PermissionMode.Auto);
            CollectionAssert.Contains(modes, PermissionMode.DontAsk);
            CollectionAssert.DoesNotContain(modes, PermissionMode.BypassPermissions);
            Assert.AreEqual(PermissionMode.Default, CorePermissionModes.Normalize(PermissionMode.BypassPermissions, profile));
        }

        [Test]
        public void RestoredModesMapToDistinctCorePolicies()
        {
            Assert.AreEqual(global::Parley.Core.PermissionMode.Auto, CorePermissionModes.ToCore(PermissionMode.Auto));
            Assert.AreEqual(global::Parley.Core.PermissionMode.BypassPermissions, CorePermissionModes.ToCore(PermissionMode.BypassPermissions));
            Assert.AreEqual(global::Parley.Core.PermissionMode.DontAsk, CorePermissionModes.ToCore(PermissionMode.DontAsk));
        }
    }
}
