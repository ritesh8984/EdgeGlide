namespace EdgeGlide.Models;

/// <summary>
/// Represents a single normalized Precision Touchpad contact parsed from a HID input report.
/// </summary>
public readonly record struct TouchContact(
    int ContactId,
    int RawX,
    int RawY,
    double X,
    double Y,
    bool TipSwitch,
    bool Confidence);
