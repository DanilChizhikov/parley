using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Parley.Core;

namespace DTech.Parley.Editor
{
    internal sealed class CoreRunningProcess : IRunningProcess
    {
        private readonly Process _process;
        private int _disposed;

        public Stream StandardInput { get; }
        public Stream StandardOutput { get; }
        public Stream StandardError { get; }

        public CoreRunningProcess(Process process)
        {
            _process = process;
            StandardInput = process.StandardInput.BaseStream;
            StandardOutput = process.StandardOutput.BaseStream;
            StandardError = process.StandardError.BaseStream;
        }

        public async ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource<int> exited = new (TaskCreationOptions.RunContinuationsAsynchronously);
            void OnExit(object sender, EventArgs args) => exited.TrySetResult(_process.ExitCode);

            _process.Exited += OnExit;
            try
            {
                _process.EnableRaisingEvents = true;
                if (_process.HasExited)
                {
                    return _process.ExitCode;
                }

                using CancellationTokenRegistration cancellation = cancellationToken.Register(() => exited.TrySetCanceled());
                return await exited.Task;
            }
            finally
            {
                _process.Exited -= OnExit;
            }
        }

        public async ValueTask TerminateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProcessTree.Kill(_process);
            await WaitForExitAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ProcessTree.Kill(_process);
                ProcessReaper.Untrack(_process);
                using (_process)
                using (StandardInput)
                using (StandardOutput)
                using (StandardError)
                {
                }
            }

            return default;
        }
    }
}
