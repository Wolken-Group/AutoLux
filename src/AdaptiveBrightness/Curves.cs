using System.Globalization;

namespace AdaptiveBrightness;

/// <summary>Maps measurements (lux, time of day) to a target brightness in percent.</summary>
internal static class Curves
{
    /// <summary>Lux to percent, interpolated on a log10(lux + 1) axis (perception is roughly logarithmic).</summary>
    public static double FromLux(IReadOnlyList<CurvePoint> curve, double lux)
    {
        if (curve.Count == 0) return 50;
        lux = Math.Max(0, lux);
        if (lux <= curve[0].Lux) return curve[0].Percent;
        if (lux >= curve[^1].Lux) return curve[^1].Percent;

        for (int i = 1; i < curve.Count; i++)
        {
            if (lux > curve[i].Lux) continue;
            double x0 = Math.Log10(curve[i - 1].Lux + 1), x1 = Math.Log10(curve[i].Lux + 1);
            double x = Math.Log10(lux + 1);
            double t = x1 > x0 ? (x - x0) / (x1 - x0) : 1;
            return curve[i - 1].Percent + t * (curve[i].Percent - curve[i - 1].Percent);
        }
        return curve[^1].Percent;
    }

    /// <summary>Time of day to percent, linear and cyclic over midnight.</summary>
    public static double FromTime(IReadOnlyList<TimePoint> curve, DateTime now)
    {
        var pts = curve
            .Select(p => (min: ParseMinutes(p.Time), p.Percent))
            .Where(p => p.min >= 0)
            .OrderBy(p => p.min)
            .ToList();
        if (pts.Count == 0) return 50;
        if (pts.Count == 1) return pts[0].Percent;

        double m = now.TimeOfDay.TotalMinutes;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            double aMin = a.min;
            double bMin = b.min <= a.min ? b.min + 1440 : b.min; // wrap around midnight
            double mm = m < aMin ? m + 1440 : m;
            if (mm >= aMin && mm < bMin)
            {
                double t = (mm - aMin) / (bMin - aMin);
                return a.Percent + t * (b.Percent - a.Percent);
            }
        }
        return pts[0].Percent;
    }

    private static double ParseMinutes(string s)
    {
        if (TimeSpan.TryParseExact(s, new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var ts))
            return ts.TotalMinutes;
        return -1;
    }
}
