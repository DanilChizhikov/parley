using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DTech.Parley.Editor.Sessions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Parley.Core;
using SessionRecord = DTech.Parley.Editor.Sessions.SessionRecord;

namespace DTech.Parley.Editor.Tests
{
    internal sealed class CoreSessionHistoryTests
    {
        [Test]
        public Task LegacyLocalHistoryImportsOnceAndCopiesIntoAnIndependentJournal() => Task.Run(CheckImportAsync);

        private static async Task CheckImportAsync()
        {
            string root = Path.Combine(Path.GetTempPath(), "parley-history-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                SessionRecord source = new () { Kind = ProfileKind.Local };
                source.LocalHistory = new List<JObject>
                {
                    new () { ["role"] = "user", ["content"] = "question" },
                    new () { ["role"] = "assistant", ["content"] = "answer" }
                };
                CoreSessionHistory history = new (root);
                SessionCapabilitySnapshot snapshot = new (Array.Empty<string>(), Array.Empty<string>());
                using CancellationTokenSource deadline = new (TimeSpan.FromSeconds(12));
                CancellationToken token = deadline.Token;
                await using (SessionAccess imported = await history.OpenAsync(source, snapshot, token))
                {
                    Assert.IsTrue(imported.IsWritable);
                    CollectionAssert.AreEqual(new[] { "turn_started", "openai_round", "turn_finished" }, await KindsAsync(imported, token));
                }

                SessionRecord duplicate = new () { Kind = ProfileKind.Local, CopyCoreHistoryFrom = source.Id };
                await using SessionAccess reopened = await history.OpenAsync(source, snapshot, token);
                await using (SessionAccess copy = await history.OpenAsync(duplicate, snapshot, token))
                {
                    Assert.IsTrue(reopened.IsWritable);
                    Assert.IsTrue(copy.IsWritable);
                    Assert.AreNotEqual(reopened.Metadata.Id, copy.Metadata.Id);
                    CollectionAssert.AreEqual(await KindsAsync(reopened, token), await KindsAsync(copy, token));
                }

                await history.DeleteAsync(duplicate, token);
                string journal = Path.Combine(root, ".parley", "sessions", Guid.Parse(duplicate.Id).ToString("D"), "messages.jsonl");
                Assert.IsFalse(File.Exists(journal));
                Assert.AreEqual(3, (await KindsAsync(reopened, token)).Length);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        private static async Task<string[]> KindsAsync(SessionAccess access, CancellationToken cancellationToken)
        {
            List<string> kinds = new ();
            await foreach (SessionHistoryEntry entry in access.ReadHistoryAsync(cancellationToken: cancellationToken))
            {
                kinds.Add(entry.Record.Kind);
            }

            return kinds.ToArray();
        }
    }
}
