using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RTAgents.Imaging;

namespace RTAgents.Desktop.ViewModels;

public sealed partial class StructureToggle(StructureVolume structure) : ObservableObject
{
    public StructureVolume Structure { get; } = structure;
    public string Id => Structure.Id;
    public uint Color => Structure.ColorArgb;
    [ObservableProperty] private bool _visible = structure.Id != "BODY";
}

/// <summary>State shared by the three linked views: image, crosshair (patient point), window/level, overlays.</summary>
public sealed partial class ImagingViewModel : ObservableObject
{
    [ObservableProperty] private PlanImage? _image;
    [ObservableProperty] private Vec3 _crosshair;
    [ObservableProperty] private WindowLevel _window = WindowLevel.SoftTissue;
    [ObservableProperty] private bool _showDose = true;
    [ObservableProperty] private bool _showIsodoses = true;
    [ObservableProperty] private bool _showStructures = true;
    [ObservableProperty] private string _status = "No image loaded.";
    [ObservableProperty] private string _probe = "";
    public ObservableCollection<StructureToggle> Structures { get; } = [];

    /// <summary>Bumped when a structure's visibility changes, so views redraw.</summary>
    [ObservableProperty] private int _overlayVersion;

    [RelayCommand]
    public void LoadPhantom()
    {
        var img = SyntheticPhantom.Prostate();
        Structures.Clear();
        foreach (var s in img.Structures)
        {
            var t = new StructureToggle(s);
            t.PropertyChanged += (_, _) => OverlayVersion++;
            Structures.Add(t);
        }
        Image = img;
        var ptv = img.Structures.First(s => s.IsTarget).Mask;
        Crosshair = Centroid(ptv);
        Status = $"{img.Description} — CT {img.Ct.Geometry.Nx}×{img.Ct.Geometry.Ny}×{img.Ct.Geometry.Nz}, dose grid " +
                 $"{img.Dose!.Geometry.Nx}×{img.Dose.Geometry.Ny}×{img.Dose.Geometry.Nz}, Rx {img.PrescriptionGy} Gy";
    }

    [RelayCommand] private void SoftTissue() => Window = WindowLevel.SoftTissue;
    [RelayCommand] private void Bone() => Window = WindowLevel.Bone;

    public IEnumerable<StructureVolume> VisibleStructures => Structures.Where(s => s.Visible).Select(s => s.Structure);

    /// <summary>HU and dose at the crosshair.</summary>
    partial void OnCrosshairChanged(Vec3 value)
    {
        if (Image is null) return;
        var g = Image.Ct.Geometry;
        var (i, j, k) = g.ToVoxel(value);
        int ii = (int)Math.Round(i), jj = (int)Math.Round(j), kk = (int)Math.Round(k);
        if (ii < 0 || jj < 0 || kk < 0 || ii >= g.Nx || jj >= g.Ny || kk >= g.Nz) { Probe = ""; return; }
        var hu = Image.Ct[ii, jj, kk];
        var dose = Image.Dose is null ? (float?)null : SliceExtractor.Trilinear(Image.Dose, Image.Dose.Geometry.ToVoxel(value));
        var inside = string.Join(", ", Image.Structures.Where(s => s.Id != "BODY" && s.Mask[ii, jj, kk] != 0).Select(s => s.Id));
        Probe = $"({value.X:F1}, {value.Y:F1}, {value.Z:F1}) mm · {hu} HU" +
                (dose is { } d ? $" · {d:F2} Gy ({d / Image.PrescriptionGy:P0})" : "") + (inside.Length > 0 ? $" · {inside}" : "");
    }

    private static Vec3 Centroid(Volume<byte> mask)
    {
        var g = mask.Geometry;
        double sx = 0, sy = 0, sz = 0; long n = 0;
        for (int k = 0; k < g.Nz; k++) for (int j = 0; j < g.Ny; j++) for (int i = 0; i < g.Nx; i++)
            if (mask.Data[g.Index(i, j, k)] != 0) { sx += i; sy += j; sz += k; n++; }
        // Snap to the nearest voxel centre so every view shows exactly the slice through the crosshair.
        return n == 0 ? g.Position(g.Nx / 2, g.Ny / 2, g.Nz / 2) : g.Position(Math.Round(sx / n), Math.Round(sy / n), Math.Round(sz / n));
    }
}
