namespace RTAgents.Imaging;

/// <summary>
/// Cuts axial, coronal and sagittal slices. Screen orientation follows radiology convention:
/// axial — patient right on screen left, anterior at top; coronal — patient right on screen left, superior at top;
/// sagittal — anterior on screen left, superior at top.
/// </summary>
public static class SliceExtractor
{
    /// <summary>Slice of a volume on its own grid (no interpolation). Used for CT and structure masks.</summary>
    public static Slice Extract<T>(Volume<T> volume, Plane plane, int index, Func<T, float> convert) where T : unmanaged
    {
        var g = volume.Geometry;
        var d = volume.Data;
        index = Math.Clamp(index, 0, g.SliceCount(plane) - 1);
        switch (plane)
        {
            case Plane.Axial:
            {
                var v = new float[g.Nx * g.Ny];
                int baseK = index * g.Nx * g.Ny;
                for (int j = 0; j < g.Ny; j++)
                for (int i = 0; i < g.Nx; i++)
                    v[j * g.Nx + i] = convert(d[baseK + j * g.Nx + i]);
                return new Slice(g.Nx, g.Ny, g.Sx, g.Sy, v);
            }
            case Plane.Coronal:
            {
                var v = new float[g.Nx * g.Nz];
                for (int k = 0; k < g.Nz; k++)
                {
                    int row = (g.Nz - 1 - k) * g.Nx;      // superior at top
                    int src = g.Index(0, index, k);
                    for (int i = 0; i < g.Nx; i++) v[row + i] = convert(d[src + i]);
                }
                return new Slice(g.Nx, g.Nz, g.Sx, g.Sz, v);
            }
            default:
            {
                var v = new float[g.Ny * g.Nz];
                for (int k = 0; k < g.Nz; k++)
                {
                    int row = (g.Nz - 1 - k) * g.Ny;
                    for (int j = 0; j < g.Ny; j++) v[row + j] = convert(d[g.Index(index, j, k)]);
                }
                return new Slice(g.Ny, g.Nz, g.Sy, g.Sz, v);
            }
        }
    }

    public static Slice ExtractCt(Volume<short> ct, Plane plane, int index) => Extract(ct, plane, index, v => v);
    public static Slice ExtractMask(Volume<byte> mask, Plane plane, int index) => Extract(mask, plane, index, v => v);

    /// <summary>
    /// Samples <paramref name="source"/> (e.g. a dose grid, which usually differs from the CT grid) on the pixels of the
    /// CT slice <paramref name="index"/> of <paramref name="target"/>, with trilinear interpolation. Outside the source grid: 0.
    /// </summary>
    public static Slice Resample(Volume<float> source, VolumeGeometry target, Plane plane, int index)
    {
        index = Math.Clamp(index, 0, target.SliceCount(plane) - 1);
        var (w, h, su, sv) = plane switch
        {
            Plane.Axial => (target.Nx, target.Ny, target.Sx, target.Sy),
            Plane.Coronal => (target.Nx, target.Nz, target.Sx, target.Sz),
            _ => (target.Ny, target.Nz, target.Sy, target.Sz),
        };
        var values = new float[w * h];
        var sg = source.Geometry;
        bool sameGrid = sg == target;
        Parallel.For(0, h, v =>
        {
            for (int u = 0; u < w; u++)
            {
                var (i, j, k) = plane switch
                {
                    Plane.Axial => (u, v, index),
                    Plane.Coronal => (u, index, target.Nz - 1 - v),
                    _ => (index, u, target.Nz - 1 - v),
                };
                values[v * w + u] = sameGrid ? source.Data[sg.Index(i, j, k)] : Trilinear(source, sg.ToVoxel(target.Position(i, j, k)));
            }
        });
        return new Slice(w, h, su, sv, values);
    }

    public static float Trilinear(Volume<float> vol, (double I, double J, double K) p)
    {
        var g = vol.Geometry;
        if (p.I < 0 || p.J < 0 || p.K < 0 || p.I > g.Nx - 1 || p.J > g.Ny - 1 || p.K > g.Nz - 1) return 0f;
        int i0 = (int)p.I, j0 = (int)p.J, k0 = (int)p.K;
        int i1 = Math.Min(i0 + 1, g.Nx - 1), j1 = Math.Min(j0 + 1, g.Ny - 1), k1 = Math.Min(k0 + 1, g.Nz - 1);
        float fx = (float)(p.I - i0), fy = (float)(p.J - j0), fz = (float)(p.K - k0);
        var d = vol.Data;
        float c00 = Lerp(d[g.Index(i0, j0, k0)], d[g.Index(i1, j0, k0)], fx);
        float c10 = Lerp(d[g.Index(i0, j1, k0)], d[g.Index(i1, j1, k0)], fx);
        float c01 = Lerp(d[g.Index(i0, j0, k1)], d[g.Index(i1, j0, k1)], fx);
        float c11 = Lerp(d[g.Index(i0, j1, k1)], d[g.Index(i1, j1, k1)], fx);
        return Lerp(Lerp(c00, c10, fy), Lerp(c01, c11, fy), fz);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// <summary>Slice index in <paramref name="plane"/> that contains a patient point, e.g. to link three views to one crosshair.</summary>
    public static int IndexOf(VolumeGeometry g, Plane plane, Vec3 p)
    {
        var (i, j, k) = g.ToVoxel(p);
        return plane switch
        {
            Plane.Axial => Math.Clamp((int)Math.Round(k, MidpointRounding.AwayFromZero), 0, g.Nz - 1),
            Plane.Coronal => Math.Clamp((int)Math.Round(j, MidpointRounding.AwayFromZero), 0, g.Ny - 1),
            _ => Math.Clamp((int)Math.Round(i, MidpointRounding.AwayFromZero), 0, g.Nx - 1),
        };
    }

    /// <summary>Patient point under pixel (u, v) of slice <paramref name="index"/>.</summary>
    public static Vec3 PointAt(VolumeGeometry g, Plane plane, int index, double u, double v) => plane switch
    {
        Plane.Axial => g.Position(u, v, index),
        Plane.Coronal => g.Position(u, index, g.Nz - 1 - v),
        _ => g.Position(index, u, g.Nz - 1 - v),
    };

    /// <summary>Pixel (u, v) of a patient point in a slice of <paramref name="plane"/> (for drawing the crosshair).</summary>
    public static (double U, double V) PixelOf(VolumeGeometry g, Plane plane, Vec3 p)
    {
        var (i, j, k) = g.ToVoxel(p);
        return plane switch
        {
            Plane.Axial => (i, j),
            Plane.Coronal => (i, g.Nz - 1 - k),
            _ => (j, g.Nz - 1 - k),
        };
    }
}
