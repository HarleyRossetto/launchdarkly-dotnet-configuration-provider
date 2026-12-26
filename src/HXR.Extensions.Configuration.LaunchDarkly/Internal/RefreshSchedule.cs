namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>How often to re-evaluate every flag, for clients that raise no change events.</summary>
internal sealed record RefreshSchedule(TimeSpan Interval, TimeProvider TimeProvider)
{
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1);

    // The longest period a timer accepts.
    public static readonly TimeSpan MaximumInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
}
