using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Parley.Core;

namespace DTech.Parley.Editor
{
    internal sealed class CoreProcessRunner : IProcessRunner
    {
        public async ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<string> pathTask = null;
            bool windows = false;
            await MainThread.InvokeAsync(() =>
            {
                pathTask = ShellEnvironment.GetLoginPathAsync();
                windows = CommandLine.IsWindows;
            }, cancellationToken);
            string loginPath = await pathTask;
            cancellationToken.ThrowIfCancellationRequested();
            string arguments = CommandLine.Join(request.Arguments, windows);
            ProcessStartInfo start = new (request.FileName, arguments)
            {
                WorkingDirectory = request.WorkingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.Environment["PATH"] = ShellEnvironment.Merge(System.IO.Path.GetDirectoryName(request.FileName), loginPath);
            foreach (var entry in request.Environment)
            {
                if (entry.Value == null)
                {
                    start.Environment.Remove(entry.Key);
                }
                else
                {
                    start.Environment[entry.Key] = entry.Value;
                }
            }

            Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the backend process.");
            ProcessReaper.Track(process);
            return new CoreRunningProcess(process);
        }
    }
}
