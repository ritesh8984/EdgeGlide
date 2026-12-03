using System.Collections;

namespace EdgeGlide.Models;

/// <summary>
/// Represents a single HID input frame containing active touchpad contacts.
/// Implements <see cref="IReadOnlyList{TouchContact}"/> directly for 0- and 1-contact frames
/// to eliminate per-packet list/array allocations on the high-frequency HID input path.
/// </summary>
public sealed class TouchFrame : IReadOnlyList<TouchContact>
{
    private readonly IReadOnlyList<TouchContact>? _explicitContacts;
    private readonly TouchContact _singleContact;
    private readonly int _inlineCount;

    public TouchFrame(
        IntPtr deviceHandle,
        IReadOnlyList<TouchContact> contacts,
        int contactCount,
        long timestampTicks)
    {
        DeviceHandle = deviceHandle;
        _explicitContacts = contacts;
        ContactCount = contactCount;
        TimestampTicks = timestampTicks;
    }

    private TouchFrame(IntPtr deviceHandle, TouchContact singleContact, int inlineCount, int contactCount, long timestampTicks)
    {
        DeviceHandle = deviceHandle;
        _singleContact = singleContact;
        _inlineCount = inlineCount;
        ContactCount = contactCount;
        TimestampTicks = timestampTicks;
    }

    public static TouchFrame CreateEmpty(IntPtr deviceHandle, long timestampTicks) =>
        new(deviceHandle, default, inlineCount: 0, contactCount: 0, timestampTicks);

    public static TouchFrame CreateSingle(IntPtr deviceHandle, TouchContact contact, long timestampTicks) =>
        new(deviceHandle, contact, inlineCount: 1, contactCount: 1, timestampTicks);

    public IntPtr DeviceHandle { get; }
    public IReadOnlyList<TouchContact> Contacts => _explicitContacts ?? this;
    public int ContactCount { get; }
    public long TimestampTicks { get; }

    int IReadOnlyCollection<TouchContact>.Count => _explicitContacts?.Count ?? _inlineCount;

    TouchContact IReadOnlyList<TouchContact>.this[int index]
    {
        get
        {
            if (_explicitContacts is not null)
            {
                return _explicitContacts[index];
            }

            if (_inlineCount == 1 && index == 0)
            {
                return _singleContact;
            }

            throw new ArgumentOutOfRangeException(nameof(index));
        }
    }

    IEnumerator<TouchContact> IEnumerable<TouchContact>.GetEnumerator()
    {
        if (_explicitContacts is not null)
        {
            return _explicitContacts.GetEnumerator();
        }

        if (_inlineCount == 1)
        {
            return SingleContactEnumerator();
        }

        return Enumerable.Empty<TouchContact>().GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<TouchContact>)this).GetEnumerator();

    private IEnumerator<TouchContact> SingleContactEnumerator()
    {
        yield return _singleContact;
    }
}
