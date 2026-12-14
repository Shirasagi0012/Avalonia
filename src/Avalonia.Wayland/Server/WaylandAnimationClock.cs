using System;
using System.Threading;

namespace Avalonia.Wayland.Server;

// One deadline per render pass. Unrelated Wayland events must not restart the wait.
internal struct WaylandAnimationClock
{
    private TimeSpan? _deadline;

    public void RequestTick(TimeSpan started, int refreshMilliHz)
    {
        // wl_output.mode reports the refresh rate in mHz, or zero if unknown.
        var period = TimeSpan.FromSeconds(1000d / (refreshMilliHz > 0 ? refreshMilliHz : 60000));
        var deadline = started + period;
        if (_deadline == null || deadline < _deadline)
            _deadline = deadline;
    }

    public readonly bool IsDue(TimeSpan now) => now >= _deadline;

    public readonly int GetTimeoutMs(TimeSpan now) => _deadline is { } deadline
        ? Math.Max(0, (int)Math.Ceiling((deadline - now).TotalMilliseconds))
        : Timeout.Infinite;
}
