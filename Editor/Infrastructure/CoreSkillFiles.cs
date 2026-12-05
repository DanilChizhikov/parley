using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Parley.Core.Skills;

namespace DTech.Parley.Editor
{
    internal sealed class CoreSkillFiles : ISkillFiles
    {
        public IReadOnlyList<string> ListDirectories(string root)
        {
            CheckPath(root);
            return Directory.GetDirectories(root);
        }

        public ValueTask<Stream> OpenReadAsync(string file, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckPath(file);
            Stream stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            return new ValueTask<Stream>(stream);
        }

        private static void CheckPath(string path)
        {
            CoreFileSystem fileSystem = new ();
            string absolute = fileSystem.NormalizeSystemAliases(Path.GetFullPath(path));
            for (string current = absolute; current != null; current = Path.GetDirectoryName(current))
            {
                FileAttributes attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("A skill path uses a symbolic link.");
                }
            }
        }
    }
}
