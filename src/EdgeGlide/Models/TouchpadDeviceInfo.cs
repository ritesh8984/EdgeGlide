namespace EdgeGlide.Models;

/// <summary>
/// Metadata and calibrated HID logical coordinate bounds for a Precision Touchpad device.
/// </summary>
public sealed class TouchpadDeviceInfo
{
    public required IntPtr DeviceHandle { get; init; }
    public required string DeviceName { get; init; }
    public required uint VendorId { get; init; }
    public required uint ProductId { get; init; }
    public required ushort UsagePage { get; init; }
    public required ushort Usage { get; init; }
    public required int XMin { get; init; }
    public required int XMax { get; init; }
    public required int YMin { get; init; }
    public required int YMax { get; init; }
    public required int MaxContacts { get; init; }
    public required bool SupportsConfidence { get; init; }

    public string FormatSummary() =>
        $"Handle=0x{DeviceHandle.ToInt64():X}, VID=0x{VendorId:X4}, PID=0x{ProductId:X4}, " +
        $"Usage=0x{UsagePage:X2}/0x{Usage:X2}, X=[{XMin}..{XMax}], Y=[{YMin}..{YMax}], " +
        $"Slots={MaxContacts}, Confidence={(SupportsConfidence ? "Yes" : "No")}";
}
