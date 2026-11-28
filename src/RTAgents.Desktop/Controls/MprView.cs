using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using RTAgents.Desktop.ViewModels;
using RTAgents.Imaging;

namespace RTAgents.Desktop.Controls;

/// <summary>
/// One plane of the multiplanar viewer: CT (window/level) with dose colour wash, isodose lines, structure outlines and
/// the shared crosshair. The image is composed on the CPU (parallel, per slice) into a bitmap that Avalonia/Skia draws on
/// the GPU; outlines are vector geometry so they stay sharp at any zoom.
/// Mouse: wheel = next/previous slice · left click/drag = move crosshair (all views follow) · right drag = window/level.
/// </summary>
public sealed class MprView : Control
{
    public static readonly StyledProperty<ImagingViewModel?> ImagingProperty =
        AvaloniaProperty.Register<MprView, ImagingViewModel?>(nameof(Imaging));

    public static readonly StyledProperty<Plane> PlaneProperty =
        AvaloniaProperty.Register<MprView, Plane>(nameof(Plane), Plane.Axial);

    public ImagingViewModel? Imaging { get => GetValue(ImagingProperty); set => SetValue(ImagingProperty, value); }
    public Plane Plane { get => GetValue(PlaneProperty); set => SetValue(PlaneProperty, value); }

    private WriteableBitmap? _bitmap;
    private (Plane, int, WindowLevel, bool, PlanImage?) _bitmapKey;
    private List<(IPen Pen, StreamGeometry Geometry)> _overlay = [];
    private (Plane, int, int, bool, bool, PlanImage?) _overlayKey;
    private Point? _wlDragStart;
    private WindowLevel _wlAtDragStart;

    static MprView()
    {
        AffectsRender<MprView>(ImagingProperty, PlaneProperty);
        FocusableProperty.OverrideDefaultValue<MprView>(true);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ImagingProperty)
        {
            if (change.OldValue is ImagingViewModel o) o.PropertyChanged -= OnImagingChanged;
            if (change.NewValue is ImagingViewModel n) n.PropertyChanged += OnImagingChanged;
        }
    }

    private void OnImagingChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    private int SliceIndex(PlanImage img) => SliceExtractor.IndexOf(img.Ct.Geometry, Plane, Imaging!.Crosshair);

    /// <summary>Screen rectangle of the slice, fitted to the control with the physical (mm) aspect ratio.</summary>
    private Rect ImageRect(Slice s)
    {
        var b = Bounds;
        var scale = Math.Min(b.Width / s.WidthMm, b.Height / s.HeightMm);
        var w = s.WidthMm * scale;
        var h = s.HeightMm * scale;
        return new Rect((b.Width - w) / 2, (b.Height - h) / 2, w, h);
    }

    public override void Render(DrawingContext ctx)
    {
        ctx.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (Imaging?.Image is not { } img)
        {
            DrawText(ctx, "No image", new Point(10, 10), Brushes.Gray);
            return;
        }

        var g = img.Ct.Geometry;
        int index = SliceIndex(img);
        var ct = SliceExtractor.ExtractCt(img.Ct, Plane, index);
        var rect = ImageRect(ct);

        // 1. CT + dose wash bitmap (recomputed only when slice, window or dose toggle changes).
        var bitmapKey = (Plane, index, Imaging.Window, Imaging.ShowDose, img);
        if (_bitmap is null || bitmapKey != _bitmapKey)
        {
            var dose = Imaging.ShowDose && img.Dose is not null ? SliceExtractor.Resample(img.Dose, g, Plane, index) : null;
            var pixels = new uint[ct.Width * ct.Height];
            Compositor.Compose(ct, dose, Imaging.Window, dose is null ? null : new DoseWash(img.PrescriptionGy), pixels);
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(ct.Width, ct.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = _bitmap.Lock())
            {
                var row = new int[ct.Width];
                for (int y = 0; y < ct.Height; y++)
                {
                    Buffer.BlockCopy(pixels, y * ct.Width * 4, row, 0, ct.Width * 4);
                    Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, ct.Width);
                }
            }
            _bitmapKey = bitmapKey;
        }
        using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            ctx.DrawImage(_bitmap, new Rect(0, 0, ct.Width, ct.Height), rect);

        // 2. Vector overlays in slice pixel coordinates, mapped onto the image rectangle.
        var overlayKey = (Plane, index, Imaging.OverlayVersion, Imaging.ShowStructures, Imaging.ShowIsodoses, img);
        if (overlayKey != _overlayKey)
        {
            _overlay = BuildOverlay(img, index);
            _overlayKey = overlayKey;
        }
        var toScreen = Matrix.CreateScale(rect.Width / ct.Width, rect.Height / ct.Height) * Matrix.CreateTranslation(rect.X, rect.Y);
        using (ctx.PushClip(rect))
        using (ctx.PushTransform(toScreen))
            foreach (var (pen, geo) in _overlay) ctx.DrawGeometry(null, pen, geo);

        // 3. Crosshair.
        var (cu, cv) = SliceExtractor.PixelOf(g, Plane, Imaging.Crosshair);
        var cx = rect.X + (cu + 0.5) * rect.Width / ct.Width;
        var cy = rect.Y + (cv + 0.5) * rect.Height / ct.Height;
        var crossPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 0)), 1);
        ctx.DrawLine(crossPen, new Point(rect.Left, cy), new Point(rect.Right, cy));
        ctx.DrawLine(crossPen, new Point(cx, rect.Top), new Point(cx, rect.Bottom));

        // 4. Labels.
        var pos = SliceExtractor.PointAt(g, Plane, index, cu, cv);
        var where = Plane switch { Plane.Axial => $"z {pos.Z:F1} mm", Plane.Coronal => $"y {pos.Y:F1} mm", _ => $"x {pos.X:F1} mm" };
        DrawText(ctx, $"{Plane}  {index + 1}/{g.SliceCount(Plane)}  {where}", new Point(8, 6), Brushes.White);
        DrawText(ctx, $"W {Imaging.Window.Width:F0}  L {Imaging.Window.Level:F0}", new Point(8, Bounds.Height - 22), Brushes.LightGray);
        var (left, right) = Plane == Plane.Sagittal ? ("A", "P") : ("R", "L");
        DrawText(ctx, left, new Point(rect.Left + 4, rect.Top + rect.Height / 2 - 8), Brushes.Orange);
        DrawText(ctx, right, new Point(rect.Right - 14, rect.Top + rect.Height / 2 - 8), Brushes.Orange);
    }

    private List<(IPen, StreamGeometry)> BuildOverlay(PlanImage img, int index)
    {
        var list = new List<(IPen, StreamGeometry)>();
        if (Imaging!.ShowStructures)
            foreach (var s in Imaging.VisibleStructures)
            {
                var segs = Contours.Isolines(SliceExtractor.ExtractMask(s.Mask, Plane, index), 0.5f);
                if (segs.Count > 0) list.Add((new Pen(new SolidColorBrush(Color.FromUInt32(s.ColorArgb)), 1.2), Geometry(segs)));
            }
        if (Imaging.ShowIsodoses && img.Dose is not null)
        {
            var dose = SliceExtractor.Resample(img.Dose, img.Ct.Geometry, Plane, index);
            foreach (var level in IsodoseLevel.Defaults)
            {
                var segs = Contours.Isolines(dose, (float)(level.Fraction * img.PrescriptionGy));
                if (segs.Count > 0)
                    list.Add((new Pen(new SolidColorBrush(Color.FromUInt32(level.ColorArgb)), 1, new DashStyle([4, 2], 0)), Geometry(segs)));
            }
        }
        return list;
    }

    private static StreamGeometry Geometry(List<Segment> segs)
    {
        var geo = new StreamGeometry();
        using var c = geo.Open();
        foreach (var s in segs)
        {
            c.BeginFigure(new Point(s.X1, s.Y1), false);
            c.LineTo(new Point(s.X2, s.Y2));
            c.EndFigure(false);
        }
        return geo;
    }

    private static void DrawText(DrawingContext ctx, string text, Point at, IBrush brush) =>
        ctx.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 12, brush), at);

    // ---- input ---------------------------------------------------------------------------------------------------

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Imaging?.Image is not { } img) return;
        // Exactly one slice per wheel step, landing on the slice centre (wheel up = superior / anterior / patient right).
        var g = img.Ct.Geometry;
        var step = e.Delta.Y > 0 ? 1 : -1;
        var p = Imaging.Crosshair;
        int index = SliceIndex(img);
        Imaging.Crosshair = Plane switch
        {
            Plane.Axial => p with { Z = g.Origin.Z + Math.Clamp(index + step, 0, g.Nz - 1) * g.Sz },
            Plane.Coronal => p with { Y = g.Origin.Y + Math.Clamp(index - step, 0, g.Ny - 1) * g.Sy },
            _ => p with { X = g.Origin.X + Math.Clamp(index - step, 0, g.Nx - 1) * g.Sx },
        };
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed && Imaging is not null)
        {
            _wlDragStart = e.GetPosition(this);
            _wlAtDragStart = Imaging.Window;
        }
        else if (props.IsLeftButtonPressed) MoveCrosshair(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var props = e.GetCurrentPoint(this).Properties;
        if (_wlDragStart is { } start && Imaging is not null)   // right button went down here and hasn't been released
        {
            var d = e.GetPosition(this) - start;
            Imaging.Window = _wlAtDragStart.Adjust(d.X * 4, -d.Y * 2);   // drag right = wider, drag up = brighter level
        }
        else if (props.IsLeftButtonPressed) MoveCrosshair(e.GetPosition(this));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _wlDragStart = null;
    }

    private void MoveCrosshair(Point screen)
    {
        if (Imaging?.Image is not { } img) return;
        var g = img.Ct.Geometry;
        int index = SliceIndex(img);
        var ct = SliceExtractor.ExtractCt(img.Ct, Plane, index);
        var rect = ImageRect(ct);
        if (!rect.Contains(screen)) return;
        var u = (screen.X - rect.X) / rect.Width * ct.Width - 0.5;
        var v = (screen.Y - rect.Y) / rect.Height * ct.Height - 0.5;
        Imaging.Crosshair = SliceExtractor.PointAt(g, Plane, index, u, v);
    }
}
