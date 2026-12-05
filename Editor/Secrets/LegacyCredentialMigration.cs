using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace DTech.Parley.Editor.Secrets
{
    internal static class LegacyCredentialMigration
    {
        private static string SourcePath => Path.Combine(ProjectPaths.HomeFolder, ".config", "dtech-parley", "credentials.json");

        public static bool HasSource => File.Exists(SourcePath);

        public static (int Imported, int Failed) Import(ISecretStore destination)
        {
            string json = File.ReadAllText(SourcePath);
            Dictionary<string, string> entries = JsonConvert.DeserializeObject<Dictionary<string, string>>(json);
            int imported = 0;
            int failed = 0;
            foreach (var entry in entries ?? new Dictionary<string, string>())
            {
                if (string.IsNullOrWhiteSpace(entry.Key) || string.IsNullOrEmpty(entry.Value) ||
                    destination.TryGet(entry.Key, out _))
                {
                    continue;
                }

                if (destination.Set(entry.Key, entry.Value, out _))
                {
                    imported++;
                }
                else
                {
                    failed++;
                }
            }

            return (imported, failed);
        }
    }
}
