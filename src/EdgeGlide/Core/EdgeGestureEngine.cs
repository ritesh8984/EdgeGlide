using System.Diagnostics;
using EdgeGlide.Models;

namespace EdgeGlide.Core;

/// <summary>
/// Deterministic 5-state finite state machine evaluating Precision Touchpad frames
/// into edge-slide brightness/volume deltas and cursor-freeze transitions.
/// Pure and side-effect-free for deterministic unit testing.
/// </summary>
public sealed class EdgeGestureEngine
{
    public const double EntryHysteresis = 0.03;
    public const double ActiveCorridorOverflow = 0.15;
    public const double DeadZoneY = 0.025;
    public const double DeadZoneX = 0.020;
    public const double VerticalDominanceRatio = 1.5;
    public const double PendingTimeoutMs = 300.0;
    public const double BaseFullScaleFactor = 1.15;

    private readonly Action<bool> _setCursorFreeze;
    private readonly long _ticksPerSecond;
    private readonly object _syncLock = new();

    private AppSettings _settings;
    private GestureState _state = GestureState.Idle;
    private EdgeSide _activeEdge = EdgeSide.None;
    private int _activeContactId;
    private double _anchorX;
    private double _anchorY;
    private double _lastY;
    private long _pendingStartTicks;
    private bool _isBrightnessSupported = true;

    public EdgeGestureEngine(
        AppSettings? initialSettings = null,
        Action<bool>? setCursorFreeze = null,
        long? ticksPerSecond = null)
    {
        _settings = (initialSettings ?? new AppSettings()).CloneNormalized();
        _setCursorFreeze = setCursorFreeze ?? (_ => { });
        _ticksPerSecond = ticksPerSecond is > 0 ? ticksPerSecond.Value : Stopwatch.Frequency;
    }

    public GestureState State
    {
        get
        {
            lock (_syncLock)
            {
                return _state;
            }
        }
    }

    public EdgeSide ActiveEdge
    {
        get
        {
            lock (_syncLock)
            {
                return _activeEdge;
            }
        }
    }

    public bool IsBrightnessSupported
    {
        get
        {
            lock (_syncLock)
            {
                return _isBrightnessSupported;
            }
        }
        set
        {
            lock (_syncLock)
            {
                _isBrightnessSupported = value;
            }
        }
    }

    public event Action<GestureState, EdgeSide>? GestureStateChanged;
    public event Action<EdgeSide, double>? EdgeSlideDelta;

    public void UpdateSettings(AppSettings newSettings)
    {
        ArgumentNullException.ThrowIfNull(newSettings);

        GestureState? emittedState = null;
        EdgeSide emittedEdge = EdgeSide.None;

        lock (_syncLock)
        {
            _settings = newSettings.CloneNormalized();
            if (!_settings.Enabled && _state != GestureState.Idle)
            {
                TransitionLocked(GestureState.Idle, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
            }
        }

        if (emittedState.HasValue)
        {
            GestureStateChanged?.Invoke(emittedState.Value, emittedEdge);
        }
    }

    public GestureState ResolveTargetState(EdgeSide edge)
    {
        lock (_syncLock)
        {
            return ResolveTargetStateLocked(edge);
        }
    }

    public void ProcessFrame(TouchFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        GestureState? emittedState = null;
        EdgeSide emittedEdge = EdgeSide.None;
        EdgeSide deltaEdge = EdgeSide.None;
        double deltaAmount = 0.0;
        bool hasDelta = false;

        lock (_syncLock)
        {
            if (!_settings.Enabled)
            {
                if (_state != GestureState.Idle)
                {
                    TransitionLocked(GestureState.Idle, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                }

                goto EmitEvents;
            }

            // All fingers lifted: always return cleanly to Idle and unfreeze cursor.
            if (frame.ContactCount == 0 || frame.Contacts.Count == 0)
            {
                if (_state != GestureState.Idle)
                {
                    TransitionLocked(GestureState.Idle, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                }

                goto EmitEvents;
            }

            // Lockout state persists until every finger leaves the touchpad.
            if (_state == GestureState.Bypassed)
            {
                goto EmitEvents;
            }

            // Any multi-finger contact rejects immediately until full lift.
            if (frame.ContactCount != 1 || frame.Contacts.Count != 1)
            {
                TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                goto EmitEvents;
            }

            TouchContact contact = frame.Contacts[0];
            if (!contact.TipSwitch || !contact.Confidence)
            {
                TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                goto EmitEvents;
            }

            double edgeWidth = _settings.EdgeZoneWidthPercent / 100.0;

            switch (_state)
            {
                case GestureState.Idle:
                {
                    EdgeSide edge = ClassifyEdge(contact.X, edgeWidth);
                    if (edge == EdgeSide.None)
                    {
                        TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                        break;
                    }

                    GestureState target = ResolveTargetStateLocked(edge);
                    if (target == GestureState.ActiveBrightness && !_isBrightnessSupported)
                    {
                        TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                        break;
                    }

                    _anchorX = contact.X;
                    _anchorY = contact.Y;
                    _lastY = contact.Y;
                    _activeContactId = contact.ContactId;
                    _pendingStartTicks = frame.TimestampTicks;

                    TransitionLocked(GestureState.PendingEdge, edge, freeze: true, out emittedState, out emittedEdge);
                    break;
                }

                case GestureState.PendingEdge:
                {
                    if (contact.ContactId != _activeContactId)
                    {
                        TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                        break;
                    }

                    double elapsedMs = (frame.TimestampTicks - _pendingStartTicks) * 1000.0 / _ticksPerSecond;
                    if (elapsedMs > PendingTimeoutMs)
                    {
                        TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                        break;
                    }

                    if (!IsWithinEntryHysteresis(contact.X, _activeEdge, edgeWidth))
                    {
                        TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                        break;
                    }

                    double absDx = Math.Abs(contact.X - _anchorX);
                    double absDy = Math.Abs(contact.Y - _anchorY);
                    double inwardDx = _activeEdge == EdgeSide.Left
                        ? (contact.X - _anchorX)
                        : (_anchorX - contact.X);

                    // Reject horizontal or diagonal inward escapes before locking vertical slide.
                    if (inwardDx > DeadZoneX && absDy < absDx * VerticalDominanceRatio)
                    {
                        TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                        break;
                    }

                    if (absDy >= DeadZoneY && absDy >= absDx * VerticalDominanceRatio)
                    {
                        GestureState activeState = ResolveTargetStateLocked(_activeEdge);
                        _lastY = contact.Y;
                        TransitionLocked(activeState, _activeEdge, freeze: true, out emittedState, out emittedEdge);
                    }

                    break;
                }

                case GestureState.ActiveBrightness:
                case GestureState.ActiveVolume:
                {
                    if (contact.ContactId != _activeContactId ||
                        !IsWithinActiveCorridor(contact.X, _activeEdge, edgeWidth))
                    {
                        TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                        break;
                    }

                    double rawDeltaY = _lastY - contact.Y;
                    _lastY = contact.Y;

                    if (Math.Abs(rawDeltaY) > 1e-6)
                    {
                        deltaEdge = _activeEdge;
                        deltaAmount = rawDeltaY * _settings.Sensitivity * BaseFullScaleFactor;
                        hasDelta = true;
                    }

                    break;
                }
            }
        }

    EmitEvents:
        if (emittedState.HasValue)
        {
            GestureStateChanged?.Invoke(emittedState.Value, emittedEdge);
        }

        if (hasDelta)
        {
            EdgeSlideDelta?.Invoke(deltaEdge, deltaAmount);
        }
    }

    public bool CheckTimeouts(long nowTicks)
    {
        GestureState? emittedState = null;
        EdgeSide emittedEdge = EdgeSide.None;

        lock (_syncLock)
        {
            if (_state == GestureState.PendingEdge)
            {
                double elapsedMs = (nowTicks - _pendingStartTicks) * 1000.0 / _ticksPerSecond;
                if (elapsedMs >= PendingTimeoutMs)
                {
                    TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
                }
            }
        }

        if (emittedState.HasValue)
        {
            GestureStateChanged?.Invoke(emittedState.Value, emittedEdge);
            return true;
        }

        return false;
    }

    public void ForceBypass()
    {
        GestureState? emittedState = null;
        EdgeSide emittedEdge = EdgeSide.None;

        lock (_syncLock)
        {
            if (_state is GestureState.PendingEdge or GestureState.ActiveBrightness or GestureState.ActiveVolume)
            {
                TransitionLocked(GestureState.Bypassed, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
            }
            else
            {
                _setCursorFreeze(false);
            }
        }

        if (emittedState.HasValue)
        {
            GestureStateChanged?.Invoke(emittedState.Value, emittedEdge);
        }
    }

    public void ForceIdle()
    {
        GestureState? emittedState = null;
        EdgeSide emittedEdge = EdgeSide.None;

        lock (_syncLock)
        {
            if (_state != GestureState.Idle)
            {
                TransitionLocked(GestureState.Idle, EdgeSide.None, freeze: false, out emittedState, out emittedEdge);
            }
            else
            {
                _setCursorFreeze(false);
            }
        }

        if (emittedState.HasValue)
        {
            GestureStateChanged?.Invoke(emittedState.Value, emittedEdge);
        }
    }

    private GestureState ResolveTargetStateLocked(EdgeSide edge) => edge switch
    {
        EdgeSide.Left => _settings.SwapLeftRightEdges ? GestureState.ActiveVolume : GestureState.ActiveBrightness,
        EdgeSide.Right => _settings.SwapLeftRightEdges ? GestureState.ActiveBrightness : GestureState.ActiveVolume,
        _ => GestureState.Bypassed
    };

    private static EdgeSide ClassifyEdge(double x, double edgeWidth)
    {
        if (x <= edgeWidth)
        {
            return EdgeSide.Left;
        }

        if (x >= 1.0 - edgeWidth)
        {
            return EdgeSide.Right;
        }

        return EdgeSide.None;
    }

    private static bool IsWithinEntryHysteresis(double x, EdgeSide edge, double edgeWidth) => edge switch
    {
        EdgeSide.Left => x <= edgeWidth + EntryHysteresis,
        EdgeSide.Right => x >= (1.0 - edgeWidth) - EntryHysteresis,
        _ => false
    };

    private static bool IsWithinActiveCorridor(double x, EdgeSide edge, double edgeWidth) => edge switch
    {
        EdgeSide.Left => x <= edgeWidth + ActiveCorridorOverflow,
        EdgeSide.Right => x >= (1.0 - edgeWidth) - ActiveCorridorOverflow,
        _ => false
    };

    private void TransitionLocked(
        GestureState nextState,
        EdgeSide nextEdge,
        bool freeze,
        out GestureState? emittedState,
        out EdgeSide emittedEdge)
    {
        _setCursorFreeze(freeze);

        if (_state != nextState || _activeEdge != nextEdge)
        {
            _state = nextState;
            _activeEdge = nextEdge;
            emittedState = nextState;
            emittedEdge = nextEdge;
        }
        else
        {
            emittedState = null;
            emittedEdge = EdgeSide.None;
        }
    }
}
