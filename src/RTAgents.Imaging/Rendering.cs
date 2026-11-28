namespace RTAgents.Imaging;

/// <summary>CT display window in Hounsfield units.</summary>
public readonly record struct WindowLevel(double Width, double Level)
{
    public static WindowLevel SoftTissue { get; } = new(400, 40);
    public static WindowLevel Bone { get; } = new(1800, 400);
    public static WindowLevel Lung { get; } = new(1500, -600);

    public byte Map(double hu)
    {
        var lo = Level - Width / 2;
        var t = (hu - lo) / Width;
        return (byte)Math.Clamp(Math.Round(t * 255), 0, 255);
    }

    public WindowLevel Adjust(double dWidth, double dLevel) => new(Math.Max(1, Width + dWidth), Level + dLevel);
}

/// <summary>Dose colour wash: doses at or above <see cref="ThresholdFraction"/> × Rx are tinted, cold (blue) to hot (red).</summary>
public sealed record DoseWash(double PrescriptionGy, double ThresholdFraction = 0.3, double Opacity = 0.4, double MaxFraction = 1.07)
{
    /// <summary>Opaque ARGB colour for a dose, or 0 below the threshold.</summary>
    public uint ColorFor(double doseGy)
    {
        var f = doseGy / PrescriptionGy;
        if (f < ThresholdFraction) return 0;
        var t = Math.Clamp((f - ThresholdFraction) / (MaxFraction - ThresholdFraction), 0, 1);
        return Jet(t);
    }

    /// <summary>Blue → cyan → green → yellow → red.</summary>
    public static uint Jet(double t)
    {
        double r = Math.Clamp(1.5 - Math.Abs(4 * t - 3), 0, 1);
        double g = Math.Clamp(1.5 - Math.Abs(4 * t - 2), 0, 1);
        double b = Math.Clamp(1.5 - Math.Abs(4 * t - 1), 0, 1);
        return 0xFF000000u | ((uint)(r * 255) << 16) | ((uint)(g * 255) << 8) | (uint)(b * 255);
    }
}

/// <summary>Isodose line levels as fractions of the prescription, with their display colours.</summary>
public sealed record IsodoseLevel(double Fraction, uint ColorArgb)
{
    public static IReadOnlyList<IsodoseLevel> Defaults { get; } =
    [
        new(1.05, 0xFFFF00FF), new(0.95, 0xFFFF2020), new(0.80, 0xFFFFA500), new(0.50, 0xFF20D020), new(0.30, 0xFF2080FF),
    ];
}

public static class Compositor
{
    /// <summary>
    /// Writes the CT slice in grey (window/level) with the dose wash blended on top, as BGRA8888 premultiplied pixels
    /// (the layout of Avalonia/Skia bitmaps). <paramref name="dose"/> must be on the same pixel grid as <paramref name="ct"/>
    /// (see <see cref="SliceExtractor.Resample"/>).
    /// </summary>
    public static void Compose(Slice ct, Slice? dose, WindowLevel window, DoseWash? wash, Span<uint> bgra)
    {
        if (bgra.Length < ct.Width * ct.Height) throw new ArgumentException("Pixel buffer too small.");
        if (dose is not null && (dose.Width != ct.Width || dose.Height != ct.Height)) throw new ArgumentException("Dose slice must match the CT slice.");
        var a = wash is null ? 0 : wash.Opacity;
        for (int p = 0; p < ct.Width * ct.Height; p++)
        {
            uint g = window.Map(ct.Values[p]);
            uint r = g, gg = g, b = g;
            if (dose is not null && wash is not null)
            {
                var c = wash.ColorFor(dose.Values[p]);
                if (c != 0)
                {
                    r = (uint)(r * (1 - a) + ((c >> 16) & 0xFF) * a);
                    gg = (uint)(gg * (1 - a) + ((c >> 8) & 0xFF) * a);
                    b = (uint)(b * (1 - a) + (c & 0xFF) * a);
                }
            }
            bgra[p] = 0xFF000000u | (r << 16) | (gg << 8) | b;
        }
    }
}

/// <summary>A line segment in slice pixel coordinates (pixel centres at integer + 0.5).</summary>
public readonly record struct Segment(float X1, float Y1, float X2, float Y2);

/// <summary>Marching squares: contour lines of a slice at a level — structure outlines (mask 0.5) and isodose lines.</summary>
public static class Contours
{
    public static List<Segment> Isolines(Slice s, float level)
    {
        var segs = new List<Segment>();
        var v = s.Values;
        int w = s.Width;
        for (int y = 0; y < s.Height - 1; y++)
        for (int x = 0; x < w - 1; x++)
        {
            float a = v[y * w + x], b = v[y * w + x + 1], c = v[(y + 1) * w + x + 1], d = v[(y + 1) * w + x];
            int code = (a >= level ? 8 : 0) | (b >= level ? 4 : 0) | (c >= level ? 2 : 0) | (d >= level ? 1 : 0);
            if (code is 0 or 15) continue;
            // Edge crossing points (pixel centres at +0.5).
            float cx = x + 0.5f, cy = y + 0.5f;
            (float, float) Top() => (cx + T(a, b), cy);
            (float, float) Right() => (cx + 1, cy + T(b, c));
            (float, float) Bottom() => (cx + T(d, c), cy + 1);
            (float, float) Left() => (cx, cy + T(a, d));
            float T(float p, float q) => Math.Abs(q - p) < 1e-6f ? 0.5f : Math.Clamp((level - p) / (q - p), 0f, 1f);
            void Add((float, float) p, (float, float) q) => segs.Add(new Segment(p.Item1, p.Item2, q.Item1, q.Item2));

            switch (code)
            {
                case 1: case 14: Add(Left(), Bottom()); break;
                case 2: case 13: Add(Bottom(), Right()); break;
                case 3: case 12: Add(Left(), Right()); break;
                case 4: case 11: Add(Top(), Right()); break;
                case 6: case 9: Add(Top(), Bottom()); break;
                case 7: case 8: Add(Left(), Top()); break;
                case 5: Add(Left(), Top()); Add(Bottom(), Right()); break;     // saddles: resolve consistently
                case 10: Add(Top(), Right()); Add(Left(), Bottom()); break;
            }
        }
        return segs;
    }
}
