namespace EdgeGlide.Models;

/// <summary>
/// Finite state machine states for EdgeGlide edge-slide detection.
/// Bypassed is the canonical lockout state equivalent to Rejected until all fingers lift.
/// </summary>
public enum GestureState
{
    Idle = 0,
    PendingEdge = 1,
    ActiveBrightness = 2,
    ActiveVolume = 3,
    Bypassed = 4
}
