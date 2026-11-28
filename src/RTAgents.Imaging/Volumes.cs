namespace RTAgents.Imaging;

/// <summary>Point in patient coordinates (mm), DICOM convention: +x patient left, +y posterior, +z superior.</summary>
public readonly record struct Vec3(double X, double Y, double Z)
{
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
}

/// <summary>
/// Axis-aligned voxel grid (axial images, no gantry tilt — the usual case for planning CT and RT dose).
/// Voxel (i, j, k) has its centre at Origin + (i·Sx, j·Sy, k·Sz).
/// </summary>
public sealed record VolumeGeometry(int Nx, int Ny, int Nz, double Sx, double Sy, double Sz, Vec3 Origin)
{
    public int Count => Nx * Ny * Nz;
    public int Index(int i, int j, int k) => (k * Ny + j) * Nx + i;
    public Vec3 Position(double i, double j, double k) => new(Origin.X + i * Sx, Origin.Y + j * Sy, Origin.Z + k * Sz);

    /// <summary>Continuous voxel coordinates of a patient point.</summary>
    public (double I, double J, double K) ToVoxel(Vec3 p) => ((p.X - Origin.X) / Sx, (p.Y - Origin.Y) / Sy, (p.Z - Origin.Z) / Sz);

    public int SliceCount(Plane plane) => plane switch { Plane.Axial => Nz, Plane.Coronal => Ny, _ => Nx };
}

public sealed class Volume<T> where T : unmanaged
{
    public Volume(VolumeGeometry geometry, T[]? data = null)
    {
        Geometry = geometry;
        Data = data ?? new T[geometry.Count];
        if (Data.Length != geometry.Count) throw new ArgumentException("Data length does not match geometry.");
    }

    public VolumeGeometry Geometry { get; }
    public T[] Data { get; }

    public T this[int i, int j, int k]
    {
        get => Data[Geometry.Index(i, j, k)];
        set => Data[Geometry.Index(i, j, k)] = value;
    }
}

public enum Plane { Axial, Coronal, Sagittal }

/// <summary>
/// A 2D image cut from a volume. U runs left→right on screen, V top→bottom. Spacing is in mm, so viewers can keep the
/// physical aspect ratio (CT slices are often thicker than the in-plane pixel size).
/// </summary>
public sealed class Slice(int width, int height, double spacingU, double spacingV, float[] values)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public double SpacingU { get; } = spacingU;
    public double SpacingV { get; } = spacingV;
    public float[] Values { get; } = values;
    public float this[int u, int v] => Values[v * Width + u];
    public double WidthMm => Width * SpacingU;
    public double HeightMm => Height * SpacingV;
}

public sealed record StructureVolume(string Id, string Name, uint ColorArgb, bool IsTarget, Volume<byte> Mask);

/// <summary>Everything a plan viewer shows: CT, dose (any grid) and structures (masks on the CT grid).</summary>
public sealed record PlanImage(
    Volume<short> Ct,
    Volume<float>? Dose,
    double PrescriptionGy,
    IReadOnlyList<StructureVolume> Structures,
    string Description);
