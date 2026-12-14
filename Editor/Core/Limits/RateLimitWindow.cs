using System;

namespace DTech.Parley.Editor
{
    internal readonly struct RateLimitWindow
    {
        private readonly global::Parley.Core.PlanLimitWindow _window;

        public double UsedPercent { get; }
        public DateTimeOffset? ResetsAt { get; }

        public RateLimitWindow(double usedPercent, DateTimeOffset? resetsAt)
        {
            UsedPercent = double.IsNaN(usedPercent) ? 0.0 : Math.Max(0.0, usedPercent);
            ResetsAt = resetsAt;
            _window = new global::Parley.Core.PlanLimitWindow(UsedPercent, resetsAt);
        }

        public bool IsReset(DateTimeOffset now)
        {
            return _window?.IsReset(now) ?? false;
        }

        public double RemainingPercent(DateTimeOffset now)
        {
            return _window?.RemainingPercent(now) ?? 100.0;
        }
    }
}
