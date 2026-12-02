namespace EdgeGlide.Services;

/// <summary>
/// Abstraction for internal laptop display brightness reads and writes.
/// </summary>
public interface IBrightnessService : IDisposable
{
    bool IsSupported { get; }
    string StatusSummary { get; }

    void RefreshSupport();
    double? ReadBrightnessPercent();
    bool SetBrightnessPercent(byte targetPercent);
}
