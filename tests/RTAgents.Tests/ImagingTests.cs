using RTAgents.Imaging;

namespace RTAgents.Tests;

public class ImagingTests
{
    private static readonly PlanImage Phantom = SyntheticPhantom.Prostate();

    [Fact]
    public void Geometry_maps_voxels_and_points_both_ways()
    {
        var g = new VolumeGeometry(10, 8, 6, 2, 2.5, 3, new Vec3(-10, -10, -9));
        var p = g.Position(3, 4, 5);
        Assert.Equal(new Vec3(-4, 0, 6), p);
        Assert.Equal((3.0, 4.0, 5.0), g.ToVoxel(p));
        Assert.Equal(5, SliceExtractor.IndexOf(g, Plane.Axial, p));
        Assert.Equal(4, SliceExtractor.IndexOf(g, Plane.Coronal, p));
        Assert.Equal(3, SliceExtractor.IndexOf(g, Plane.Sagittal, p));
        foreach (var plane in Enum.GetValues<Plane>())
        {
            var idx = SliceExtractor.IndexOf(g, plane, p);
            var (u, v) = SliceExtractor.PixelOf(g, plane, p);
            Assert.Equal(p, SliceExtractor.PointAt(g, plane, idx, u, v));
        }
    }

    [Fact]
    public void Slices_follow_radiology_orientation()
    {
        var g = Phantom.Ct.Geometry;
        var ptvCenter = new Vec3(0, 12, 0);
        // Axial: anterior (bladder, smaller y) is above posterior (rectum) on screen.
        var axialBladder = SliceExtractor.ExtractMask(Mask("bladder"), Plane.Axial, SliceExtractor.IndexOf(g, Plane.Axial, new Vec3(0, -18, 30)));
        var axialRectum = SliceExtractor.ExtractMask(Mask("RECTUM"), Plane.Axial, SliceExtractor.IndexOf(g, Plane.Axial, new Vec3(0, 44, 30)));
        Assert.True(Rows(axialBladder).Average() < Rows(axialRectum).Average());
        // Patient left (+x, FemHead_Lt) is on screen right in axial and coronal.
        var k = SliceExtractor.IndexOf(g, Plane.Axial, new Vec3(0, 8, -4));
        Assert.True(Cols(SliceExtractor.ExtractMask(Mask("FemHead_Lt"), Plane.Axial, k)).Average() > g.Nx / 2.0);
        Assert.True(Cols(SliceExtractor.ExtractMask(Mask("FemHead_Rt"), Plane.Axial, k)).Average() < g.Nx / 2.0);
        // Coronal/sagittal: superior (bladder) above the prostate.
        var cor = SliceExtractor.IndexOf(g, Plane.Coronal, ptvCenter);
        Assert.True(Rows(SliceExtractor.ExtractMask(Mask("bladder"), Plane.Coronal, SliceExtractor.IndexOf(g, Plane.Coronal, new Vec3(0, -18, 42)))).Average()
                    < Rows(SliceExtractor.ExtractMask(Mask("PTV_7000"), Plane.Coronal, cor)).Average());
        // Sagittal: anterior on the left.
        var sag = SliceExtractor.IndexOf(g, Plane.Sagittal, ptvCenter);
        Assert.True(Cols(SliceExtractor.ExtractMask(Mask("bladder"), Plane.Sagittal, sag)).Average()
                    < Cols(SliceExtractor.ExtractMask(Mask("RECTUM"), Plane.Sagittal, sag)).Average());
        Assert.Equal(g.Sz, SliceExtractor.ExtractCt(Phantom.Ct, Plane.Coronal, cor).SpacingV);
    }

    [Fact]
    public void Dose_is_resampled_from_its_own_grid_onto_ct_slices()
    {
        var g = Phantom.Ct.Geometry;
        Assert.NotEqual(g, Phantom.Dose!.Geometry);
        var center = new Vec3(0, 12, 0);
        var k = SliceExtractor.IndexOf(g, Plane.Axial, center);
        var dose = SliceExtractor.Resample(Phantom.Dose, g, Plane.Axial, k);
        var (u, v) = SliceExtractor.PixelOf(g, Plane.Axial, center);
        Assert.InRange(dose[(int)u, (int)v], 0.97 * 70, 1.06 * 70);                    // PTV centre ≈ Rx
        Assert.Equal(0f, dose[2, 2]);                                                 // outside the dose grid
        Assert.InRange(SliceExtractor.Trilinear(Phantom.Dose, Phantom.Dose.Geometry.ToVoxel(center)), 0.97 * 70, 1.06 * 70);
    }

    [Fact]
    public void Phantom_dose_covers_the_target_and_spares_organs()
    {
        double MeanDose(string id)
        {
            var m = Mask(id); var g = m.Geometry; double sum = 0; int n = 0;
            for (int k = 0; k < g.Nz; k += 2) for (int j = 0; j < g.Ny; j += 2) for (int i = 0; i < g.Nx; i += 2)
                if (m[i, j, k] != 0) { sum += SliceExtractor.Trilinear(Phantom.Dose!, Phantom.Dose!.Geometry.ToVoxel(g.Position(i, j, k))); n++; }
            return sum / n;
        }
        Assert.InRange(MeanDose("PTV_7000"), 68, 74);
        Assert.True(MeanDose("RECTUM") < 50);
        Assert.True(MeanDose("FemHead_Lt") < 30);
        Assert.Equal(-1000, Phantom.Ct[0, 0, 0]);                                      // air outside the body
    }

    [Fact]
    public void Window_and_dose_wash_compose_pixels()
    {
        Assert.Equal(0, WindowLevel.SoftTissue.Map(-1000));
        Assert.Equal(255, WindowLevel.SoftTissue.Map(1000));
        Assert.Equal(0u, new DoseWash(70).ColorFor(10));                               // below 30% of Rx: no tint
        Assert.NotEqual(0u, new DoseWash(70).ColorFor(70));

        var ct = new Slice(2, 1, 1, 1, [40f, 40f]);
        var dose = new Slice(2, 1, 1, 1, [0f, 70f]);
        var px = new uint[2];
        Compositor.Compose(ct, dose, WindowLevel.SoftTissue, new DoseWash(70), px);
        Assert.Equal(px[0] & 0xFF, (px[0] >> 16) & 0xFF);                             // untinted: grey
        Assert.NotEqual(px[1] & 0xFF, (px[1] >> 16) & 0xFF);                          // tinted: coloured
    }

    [Fact]
    public void Isolines_cross_at_the_interpolated_position()
    {
        // Linear ramp 0..9 along x: the 4.5 isoline lies at x = 4.5 + 0.5 (pixel centres at +0.5).
        var values = new float[10 * 4];
        for (int y = 0; y < 4; y++) for (int x = 0; x < 10; x++) values[y * 10 + x] = x;
        var segs = Contours.Isolines(new Slice(10, 4, 1, 1, values), 4.5f);
        Assert.Equal(3, segs.Count);
        Assert.All(segs, s => { Assert.Equal(5.0f, s.X1, 3); Assert.Equal(5.0f, s.X2, 3); });

        // A filled disk gives a closed outline whose length ≈ its circumference.
        var disk = new float[64 * 64];
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) disk[y * 64 + x] = (x - 32) * (x - 32) + (y - 32) * (y - 32) <= 20 * 20 ? 1 : 0;
        var ring = Contours.Isolines(new Slice(64, 64, 1, 1, disk), 0.5f);
        var length = ring.Sum(s => Math.Sqrt(Math.Pow(s.X2 - s.X1, 2) + Math.Pow(s.Y2 - s.Y1, 2)));
        Assert.InRange(length, 2 * Math.PI * 20 * 0.95, 2 * Math.PI * 20 * 1.1);
    }

    private static Volume<byte> Mask(string id) => Phantom.Structures.Single(s => s.Id == id).Mask;
    private static IEnumerable<int> Rows(Slice s) => Enumerable.Range(0, s.Width * s.Height).Where(p => s.Values[p] > 0).Select(p => p / s.Width).DefaultIfEmpty(-1);
    private static IEnumerable<int> Cols(Slice s) => Enumerable.Range(0, s.Width * s.Height).Where(p => s.Values[p] > 0).Select(p => p % s.Width).DefaultIfEmpty(-1);
}
