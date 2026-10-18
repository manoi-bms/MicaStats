using System;

namespace Kil0bitSystemMonitor.Tests;

/// <summary>A clock tests move by hand; timers are not driven.</summary>
internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
