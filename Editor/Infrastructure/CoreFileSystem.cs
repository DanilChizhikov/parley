using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Parley.Core;

namespace DTech.Parley.Editor
{
    internal sealed class CoreFileSystem : IStorageFileSystem
    {
        public StringComparison PathComparison => RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        public string GetFullPath(string path) => Path.GetFullPath(path);

        public string GetFullPath(string path, string basePath) => Path.GetFullPath(path, basePath);

        public string NormalizeSystemAliases(string absolutePath)
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.OSX) &&
                (IsAlias(absolutePath, "/tmp") || IsAlias(absolutePath, "/var") || IsAlias(absolutePath, "/etc"))
                ? "/private" + absolutePath : absolutePath;
        }

        public FileAttributes GetAttributes(string path) => File.GetAttributes(path);

        public void CreateDirectory(string path) => Directory.CreateDirectory(path);

        public void MoveDirectory(string source, string destination) => Directory.Move(source, destination);

        public void DeleteDirectoryTree(string path)
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }

        public string ReadAllText(string path) => File.ReadAllText(path);

        public void ReplaceFileAtomically(string path, ReadOnlyMemory<byte> content)
        {
            string temporary = path + ".pending";
            try
            {
                using (FileStream stream = new (temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(content.Span);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    File.Replace(temporary, path, null);
                }
                else
                {
                    File.Move(temporary, path);
                }
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        public void DeleteFile(string path) => File.Delete(path);

        public ValueTask<Stream> OpenAsync(FileOpenRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stream stream = new FileStream(request.Path, request.Mode, request.Access, request.Share, 8192, true);
            return new ValueTask<Stream>(stream);
        }

        private static bool IsAlias(string path, string alias) =>
            path == alias || path.StartsWith(alias + "/", StringComparison.Ordinal);
    }
}
