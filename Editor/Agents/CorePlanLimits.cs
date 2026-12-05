using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Parley.Core;
using UnityEngine;

namespace DTech.Parley.Editor.Agents
{
    internal sealed class CorePlanLimits : IDisposable
    {
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
        private readonly Func<CancellationToken, Task<PlanLimitsReported>> _read;
        private readonly Action<RateLimits> _report;
        private CancellationTokenSource _refresh;
        private DateTimeOffset _lastRefresh;
        private int _revision;
        private bool _disposed;

        public CorePlanLimits(Func<CancellationToken, Task<PlanLimitsReported>> read, Action<RateLimits> report)
        {
            _read = read;
            _report = report;
        }

        public void Dispose()
        {
            _disposed = true;
            _refresh?.Cancel();
        }

        public async Task RefreshAsync()
        {
            if (_disposed || _refresh != null || DateTimeOffset.UtcNow - _lastRefresh < RefreshInterval)
            {
                return;
            }

            using CancellationTokenSource refresh = new ();
            _refresh = refresh;
            int revision = _revision;
            try
            {
                PlanLimitsReported result = await _read(refresh.Token);
                if (!_disposed && _revision == revision && result != null)
                {
                    Report(result);
                    _lastRefresh = DateTimeOffset.UtcNow;
                }
            }
            catch (Exception error) when (error is AgentBackendException or OperationCanceledException or IOException or JsonException)
            {
            }
            catch (Exception error)
            {
                Debug.LogWarning("[Parley] Could not read plan limits: " + error.GetType().Name);
            }
            finally
            {
                _refresh = null;
            }
        }

        public void Report(PlanLimitsReported limits)
        {
            if (_disposed)
            {
                return;
            }

            _revision++;
            RateLimits update = new (Window(limits.Session), Window(limits.Weekly), limits.Unavailable, DateTimeOffset.Now);
            _report(update);
        }

        private static RateLimitWindow? Window(PlanLimitWindow window) =>
            window == null ? null : new RateLimitWindow(window.UsedPercent, window.ResetsAt);
    }
}
