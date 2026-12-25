namespace Genie.App.Backend;

/// <summary>What <see cref="BackendAttendance"/> wants done.</summary>
public enum AttendanceAction
{
    None,
    /// <summary>The first frontend attached: log in.</summary>
    Begin,
    /// <summary>The frontend left: hold scripts and walks.</summary>
    Hold,
    /// <summary>It came back within <see cref="BackendAttendance.Grace"/>: go on.</summary>
    Resume,
    /// <summary>It didn't: leave scripts paused, cancel walks, drop queued commands.</summary>
    Abandon,
    /// <summary>It came back after that: everything <see cref="Abandon"/> does, then relay again.</summary>
    Return,
    /// <summary>Nobody came (back) in time: end the session and exit.</summary>
    Expire,
}

/// <summary>
/// The attendance rules of <c>--backend</c> (docs/POLICY.md §4) as a small state
/// machine: no timer, socket or engine, so the rules can be tested by themselves.
/// That no command is sent while nobody is attached does not depend on this
/// class; <see cref="Genie.Core.GenieCore.MaySend"/> asks the listener directly.
/// The limits are constants on purpose: there is no setting for them.
/// </summary>
public sealed class BackendAttendance(Func<DateTime> now)
{
    /// <summary>How long scripts and walks wait for the frontend to come back.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    /// <summary>How long the session, or the wait for a first frontend, lasts with nobody attached.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    private DateTime _aloneSince = now();
    private bool _attached, _begun, _abandoned, _expired;

    public AttendanceAction Attached()
    {
        if (_attached || _expired) return AttendanceAction.None;
        _attached = true;
        if (!_begun) { _begun = true; return AttendanceAction.Begin; }
        // By the clock too: a computer that slept through it had no tick.
        var late = _abandoned || now() - _aloneSince >= Grace;
        _abandoned = false;
        return late ? AttendanceAction.Return : AttendanceAction.Resume;
    }

    public AttendanceAction Detached()
    {
        if (!_attached) return AttendanceAction.None;
        _attached   = false;
        _aloneSince = now();
        return AttendanceAction.Hold;
    }

    public AttendanceAction Tick()
    {
        if (_attached || _expired) return AttendanceAction.None;
        var alone = now() - _aloneSince;
        if (alone >= Limit) { _expired = true; return AttendanceAction.Expire; }
        if (_begun && !_abandoned && alone >= Grace) { _abandoned = true; return AttendanceAction.Abandon; }
        return AttendanceAction.None;
    }
}
