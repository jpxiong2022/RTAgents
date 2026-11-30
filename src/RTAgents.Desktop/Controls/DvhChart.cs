using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using RTAgents.Core.Api;
using RTAgents.Core.Domain;

namespace RTAgents.Desktop.Controls;

/// <summary>
/// Cumulative DVH (same drawing as the web dashboard's DvhChart): one line per structure, dose-volume goals as markers
/// (green met, red not met), legend underneath.
/// </summary>
public sealed class DvhChart : Control
{
    public static readonly StyledProperty<DvhExport?> DvhProperty = AvaloniaProperty.Register<DvhChart, DvhExport?>(nameof(Dvh));
    public static readonly StyledProperty<IReadOnlyList<GoalEvaluation>?> GoalsProperty =
        AvaloniaProperty.Register<DvhChart, IReadOnlyList<GoalEvaluation>?>(nameof(Goals));

    static DvhChart() => AffectsRender<DvhChart>(DvhProperty, GoalsProperty);

    public DvhExport? Dvh { get => GetValue(DvhProperty); set => SetValue(DvhProperty, value); }
    public IReadOnlyList<GoalEvaluation>? Goals { get => GetValue(GoalsProperty); set => SetValue(GoalsProperty, value); }

    // Categorical palette: the web app's --series-1..8 (light and dark).
    private static readonly string[] Light = ["#1f77b4", "#d62728", "#2ca02c", "#9467bd", "#ff7f0e", "#17becf", "#8c564b", "#e377c2"];
    private static readonly string[] Dark = ["#5aa7e6", "#f06a5b", "#5fd17f", "#b89cf0", "#f5a25b", "#4fd2e0", "#c8957f", "#f09ad2"];

    private const double L = 44, R = 12, T = 24, AxisH = 34, LegendRow = 20;

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 680 : available.Width, 320 + LegendRows(available.Width) * LegendRow);

    private int LegendRows(double width)
    {
        var n = Dvh?.Curves.Count ?? 0;
        if (n == 0 || double.IsInfinity(width) || width <= 0) return 1;
        var perRow = Math.Max(1, (int)((width - L) / 130));
        return (n + perRow - 1) / perRow;
    }

    public override void Render(DrawingContext ctx)
    {
        var text = Brush("Text", Brushes.Black);
        var muted = Brush("TextMuted", Brushes.Gray);
        var grid = new Pen(Brush("Border", Brushes.LightGray), 1);
        var dvh = Dvh;
        if (dvh is null || dvh.Curves.Count == 0)
        {
            Text(ctx, "No dose-volume histogram yet.", new Point(4, 4), muted, 13);
            return;
        }

        var palette = ActualThemeVariant == ThemeVariant.Dark ? Dark : Light;
        var legendH = LegendRows(Bounds.Width) * LegendRow;
        double w = Bounds.Width, h = Bounds.Height - legendH;
        var maxDose = Math.Max(10, Math.Ceiling(dvh.Curves.SelectMany(c => c.Points).Select(p => p[0]).DefaultIfEmpty(70).Max() / 10) * 10);
        double X(double d) => L + d / maxDose * (w - L - R);
        double Y(double v) => T + (100 - v) / 100 * (h - T - AxisH);

        for (double d = 0; d <= maxDose; d += 10)
        {
            ctx.DrawLine(grid, new Point(X(d), T), new Point(X(d), h - AxisH));
            Text(ctx, d.ToString("F0", CultureInfo.InvariantCulture), new Point(X(d) - 8, h - AxisH + 4), muted, 11);
        }
        for (int v = 0; v <= 100; v += 20)
        {
            ctx.DrawLine(grid, new Point(L, Y(v)), new Point(w - R, Y(v)));
            Text(ctx, v.ToString(CultureInfo.InvariantCulture), new Point(L - 28, Y(v) - 7), muted, 11);
        }
        Text(ctx, "Dose (Gy)", new Point((L + w - R) / 2 - 26, h - 16), muted, 11);
        Text(ctx, "Volume (%)", new Point(2, 2), muted, 11);

        for (int i = 0; i < dvh.Curves.Count; i++)
        {
            var c = dvh.Curves[i];
            if (c.Points.Count < 2) continue;
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(X(c.Points[0][0]), Y(c.Points[0][1])), false);
                foreach (var p in c.Points.Skip(1)) g.LineTo(new Point(X(p[0]), Y(p[1])));
                g.EndFigure(false);
            }
            ctx.DrawGeometry(null, new Pen(new SolidColorBrush(Color.Parse(palette[i % palette.Length])), 2), geo);
        }

        var ok = Brush("Ok", Brushes.Green);
        var bad = Brush("Bad", Brushes.Red);
        var ring = new Pen(Brush("Surface", Brushes.White), 1.5);
        foreach (var (dose, vol, met) in Markers(Goals))
        {
            if (dose < 0 || dose > maxDose || vol < 0 || vol > 100) continue;
            ctx.DrawEllipse(met ? ok : bad, ring, new Point(X(dose), Y(vol)), 4.5, 4.5);
        }

        // Legend: swatch + structure ID, wrapped into rows.
        double lx = L, ly = h + 4;
        for (int i = 0; i < dvh.Curves.Count; i++)
        {
            if (lx + 120 > w && lx > L) { lx = L; ly += LegendRow; }
            ctx.FillRectangle(new SolidColorBrush(Color.Parse(palette[i % palette.Length])), new Rect(lx, ly + 4, 12, 12), 2);
            Text(ctx, dvh.Curves[i].StructureId, new Point(lx + 16, ly + 1), text, 12);
            lx += 130;
        }
    }

    /// <summary>Dose-volume goals as points: VxGy ≤ y% → (x, y); Dx% ≥ y Gy → (y, x). Other metrics have no point.</summary>
    public static IEnumerable<(double Dose, double Volume, bool Met)> Markers(IReadOnlyList<GoalEvaluation>? goals)
    {
        foreach (var g in goals ?? [])
        {
            if (!DvhMetric.TryParse(g.Metric, out var m) || m?.Parameter is not { } p) continue;
            if (m.Kind == DvhMetricKind.VolumeAtDose) yield return (p, g.Target, g.Met);
            else if (m.Kind == DvhMetricKind.DoseAtVolume) yield return (g.Target, p, g.Met);
        }
    }

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var r) && r is IBrush b ? b : fallback;

    private static void Text(DrawingContext ctx, string s, Point at, IBrush brush, double size) =>
        ctx.DrawText(new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, size, brush), at);
}
