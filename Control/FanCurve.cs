namespace OmenTuner.Control;

public sealed class CurvePoint
{
    public int TempC { get; set; }
    public int Percent { get; set; }

    public CurvePoint() { }

    public CurvePoint(int tempC, int percent)
    {
        TempC = tempC;
        Percent = percent;
    }
}

/// <summary>
/// Piecewise-linear temperature → fan-percentage mapping, plus the smoothing that
/// keeps fans from audibly oscillating when the temperature hovers on a knee.
/// </summary>
public sealed class FanCurve
{
    public List<CurvePoint> Points { get; set; } = DefaultPoints();

    public static List<CurvePoint> DefaultPoints() => new()
    {
        new CurvePoint(40, 0),
        new CurvePoint(50, 20),
        new CurvePoint(60, 35),
        new CurvePoint(70, 55),
        new CurvePoint(80, 75),
        new CurvePoint(90, 100),
    };

    /// <summary>Percentage for a temperature, interpolating between the two surrounding points.</summary>
    public int Evaluate(float tempC)
    {
        if (Points.Count == 0) return 0;

        var pts = Points.OrderBy(p => p.TempC).ToList();

        if (tempC <= pts[0].TempC) return Clamp(pts[0].Percent);
        if (tempC >= pts[^1].TempC) return Clamp(pts[^1].Percent);

        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            if (tempC < a.TempC || tempC > b.TempC) continue;

            int span = b.TempC - a.TempC;
            if (span <= 0) return Clamp(b.Percent);

            float t = (tempC - a.TempC) / span;
            return Clamp((int)MathF.Round(a.Percent + t * (b.Percent - a.Percent)));
        }

        return Clamp(pts[^1].Percent);
    }

    public void Normalise()
    {
        Points = Points
            .Where(p => p.TempC is >= 0 and <= 110)
            .GroupBy(p => p.TempC)
            .Select(g => new CurvePoint(g.Key, Clamp(g.Max(p => p.Percent))))
            .OrderBy(p => p.TempC)
            .ToList();

        if (Points.Count == 0) Points = DefaultPoints();
    }

    public FanCurve Clone() => new()
    {
        Points = Points.Select(p => new CurvePoint(p.TempC, p.Percent)).ToList(),
    };

    private static int Clamp(int percent) => Math.Clamp(percent, 0, 100);
}

/// <summary>
/// Damps a noisy temperature signal: reacts quickly to heating, lazily to cooling,
/// so fans ramp up promptly but do not chatter on the way back down.
/// </summary>
public sealed class TemperatureSmoother
{
    private const float RiseAlpha = 0.55f;
    private const float FallAlpha = 0.12f;

    private float? _value;

    public float Push(float sample)
    {
        if (_value is null)
        {
            _value = sample;
            return sample;
        }

        float alpha = sample > _value ? RiseAlpha : FallAlpha;
        _value += (sample - _value.Value) * alpha;
        return _value.Value;
    }

    public void Reset() => _value = null;
}
