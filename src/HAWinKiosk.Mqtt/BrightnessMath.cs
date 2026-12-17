namespace HAWinKiosk.Mqtt;

/// <summary>Conversions for monitors whose native brightness range is not 0-100.</summary>
internal static class BrightnessMath
{
    internal static bool IsValidRange(uint minimum, uint current, uint maximum) =>
        maximum > minimum && current >= minimum && current <= maximum;

    internal static uint ToNative(int percent, uint minimum, uint maximum)
    {
        percent = Math.Clamp(percent, 0, 100);
        var requested = (uint)Math.Round(maximum * (percent / 100.0), MidpointRounding.AwayFromZero);
        // A positive command must not round down to zero on a coarse scale.
        if (percent > 0 && requested == 0)
            requested = 1;
        return Math.Clamp(requested, minimum, maximum);
    }

    internal static int ToPercent(uint current, uint maximum)
    {
        var percent = (int)Math.Round(current * 100.0 / maximum, MidpointRounding.AwayFromZero);
        return current > 0 ? Math.Clamp(percent, 1, 100) : 0;
    }

    internal static byte? NearestWmiLevel(int percent, byte[] levels)
    {
        percent = Math.Clamp(percent, 0, 100);
        // Avoid choosing zero for a nonzero request, even on a coarse panel.
        byte? best = null;
        foreach (var level in levels)
        {
            if (level > 100 || (percent > 0 && level == 0))
                continue;
            if (best == null || Math.Abs(level - percent) < Math.Abs(best.Value - percent)
                || (Math.Abs(level - percent) == Math.Abs(best.Value - percent) && level > best.Value))
                best = level;
        }
        return best;
    }
}
