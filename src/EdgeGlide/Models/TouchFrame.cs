namespace EdgeGlide.Models;

/// <summary>
/// Represents a single HID input frame containing active touchpad contacts.
/// </summary>
public sealed class TouchFrame
{
    public TouchFrame(
        IntPtr deviceHandle,
        IReadOnlyList<TouchContact> contacts,
        int contactCount,
        long timestampTicks)
    {
        DeviceHandle = deviceHandle;
        Contacts = contacts;
        ContactCount = contactCount;
        TimestampTicks = timestampTicks;
    }

    public IntPtr DeviceHandle { get; }
    public IReadOnlyList<TouchContact> Contacts { get; }
    public int ContactCount { get; }
    public long TimestampTicks { get; }
}
