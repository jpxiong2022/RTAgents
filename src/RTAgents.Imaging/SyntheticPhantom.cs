namespace RTAgents.Imaging;

/// <summary>
/// Synthetic pelvis for developing and testing viewers without patient data: CT (HU), a VMAT-like dose
/// distribution on its own (coarser) grid, and structure masks with the simulator's TG-263 names.
/// Shapes are simple ellipsoids/tubes — anatomically plausible positions, not anatomy.
/// </summary>
public static class SyntheticPhantom
{
    private sealed record Ellipsoid(Vec3 C, double Rx, double Ry, double Rz)
    {
        /// <summary>Normalised radius: &lt; 1 inside.</summary>
        public double R(Vec3 p) => Math.Sqrt(Sq((p.X - C.X) / Rx) + Sq((p.Y - C.Y) / Ry) + Sq((p.Z - C.Z) / Rz));
        public bool Inside(Vec3 p) => R(p) <= 1;
        /// <summary>Approximate signed distance (mm): negative inside.</summary>
        public double Distance(Vec3 p) => (R(p) - 1) * Math.Min(Rx, Math.Min(Ry, Rz));
    }

    private static double Sq(double x) => x * x;

    public static PlanImage Prostate(double prescriptionGy = 70, int seed = 7)
    {
        // CT: 256 × 256 × 80, 2 × 2 × 3 mm, isocentre near the origin.
        var ctGeom = new VolumeGeometry(256, 256, 80, 2.0, 2.0, 3.0, new Vec3(-255, -255, -118.5));
        var ct = new Volume<short>(ctGeom);

        var body = (A: 175.0, B: 115.0, CenterY: 15.0);
        var prostate = new Ellipsoid(new Vec3(0, 12, 0), 22, 17, 20);
        var ptv = new Ellipsoid(prostate.C, prostate.Rx + 7, prostate.Ry + 6, prostate.Rz + 7);
        var bladder = new Ellipsoid(new Vec3(0, -18, 42), 36, 30, 28);
        var bulb = new Ellipsoid(new Vec3(0, 8, -38), 10, 10, 8);
        var femL = new Ellipsoid(new Vec3(92, 8, -4), 25, 25, 25);     // +x = patient left
        var femR = new Ellipsoid(new Vec3(-92, 8, -4), 25, 25, 25);
        var rectumCenterY = 44.0;
        var rectumR = 15.0;
        bool InRectum(Vec3 p) => p.Z is > -45 and < 55 && Math.Sqrt(Sq(p.X) + Sq(p.Y - rectumCenterY)) <= rectumR;
        bool InBody(Vec3 p) => Sq(p.X / body.A) + Sq((p.Y - body.CenterY) / body.B) <= 1;

        var masks = new Dictionary<string, Volume<byte>>
        {
            ["BODY"] = new(ctGeom), ["PTV_7000"] = new(ctGeom), ["RECTUM"] = new(ctGeom), ["bladder"] = new(ctGeom),
            ["FemHead_Lt"] = new(ctGeom), ["FemHead_Rt"] = new(ctGeom), ["Penile_Bulb"] = new(ctGeom),
        };

        var rng = new Random(seed);
        var noise = new short[4096];
        for (int n = 0; n < noise.Length; n++) noise[n] = (short)Math.Round(Gaussian(rng) * 12);

        Parallel.For(0, ctGeom.Nz, k =>
        {
            for (int j = 0; j < ctGeom.Ny; j++)
            for (int i = 0; i < ctGeom.Nx; i++)
            {
                var p = ctGeom.Position(i, j, k);
                int idx = ctGeom.Index(i, j, k);
                double hu;
                if (!InBody(p)) hu = -1000;
                else
                {
                    // Fat ring under the skin, muscle/soft tissue inside.
                    var rBody = Math.Sqrt(Sq(p.X / body.A) + Sq((p.Y - body.CenterY) / body.B));
                    hu = rBody > 0.88 ? -95 : 35;
                    if (femL.Inside(p) || femR.Inside(p))
                    {
                        var r = Math.Min(femL.R(p), femR.R(p));
                        hu = r > 0.8 ? 1100 : 450;           // cortex brighter than marrow
                    }
                    if (bladder.Inside(p)) hu = 8;
                    if (prostate.Inside(p)) hu = 42;
                    if (bulb.Inside(p)) hu = 45;
                    if (InRectum(p))
                    {
                        var r = Math.Sqrt(Sq(p.X) + Sq(p.Y - rectumCenterY));
                        hu = r < 6 && p.Z > 0 ? -850 : 38;   // gas in the upper rectum
                    }
                    // Pubic symphysis (anterior) and sacrum/coccyx (posterior) bone bars.
                    if (Math.Abs(p.X) < 20 && p.Y is > -72 and < -58 && p.Z is > -30 and < 10) hu = 900;
                    if (Math.Abs(p.X) < 28 && p.Y is > 78 and < 100 && p.Z > -20) hu = 800;
                    hu += noise[(idx * 2654435761u >> 20) % (uint)noise.Length];
                }
                ct.Data[idx] = (short)Math.Clamp(hu, -1024, 3000);

                if (InBody(p)) masks["BODY"].Data[idx] = 1;
                if (ptv.Inside(p)) masks["PTV_7000"].Data[idx] = 1;
                if (InRectum(p)) masks["RECTUM"].Data[idx] = 1;
                if (bladder.Inside(p)) masks["bladder"].Data[idx] = 1;
                if (femL.Inside(p)) masks["FemHead_Lt"].Data[idx] = 1;
                if (femR.Inside(p)) masks["FemHead_Rt"].Data[idx] = 1;
                if (bulb.Inside(p)) masks["Penile_Bulb"].Data[idx] = 1;
            }
        });

        // Dose on a coarser grid (2.5 mm), as a TPS would export it: conformal high dose on the PTV, steep fall-off,
        // a low-dose bath inside the body, posterior rectal wall spared.
        var doseGeom = new VolumeGeometry(120, 100, 64, 2.5, 2.5, 2.5, new Vec3(-148.75, -108.75, -78.75));
        var dose = new Volume<float>(doseGeom);
        Parallel.For(0, doseGeom.Nz, k =>
        {
            for (int j = 0; j < doseGeom.Ny; j++)
            for (int i = 0; i < doseGeom.Nx; i++)
            {
                var p = doseGeom.Position(i, j, k);
                if (!InBody(p)) continue;
                var d = ptv.Distance(p);
                double f = d <= 0 ? 1.02 + 0.02 * Math.Cos(p.X / 6) * Math.Cos(p.Z / 7) : 1.02 * Math.Exp(-d / 14.0);
                f = Math.Max(f, 0.22 * Math.Exp(-Math.Max(d, 0) / 70.0));      // low-dose bath
                if (p.Y > ptv.C.Y + ptv.Ry * 0.6 && d > 0) f *= 0.85;          // posterior (rectal) sparing
                dose.Data[doseGeom.Index(i, j, k)] = (float)(prescriptionGy * f);
            }
        });

        var structures = new List<StructureVolume>
        {
            new("PTV_7000", "PTV 70 Gy", 0xFFFF3030, true, masks["PTV_7000"]),
            new("RECTUM", "Rectum", 0xFF8B5A2B, false, masks["RECTUM"]),
            new("bladder", "Bladder", 0xFFFFD700, false, masks["bladder"]),
            new("FemHead_Lt", "Femoral head L", 0xFF40C0FF, false, masks["FemHead_Lt"]),
            new("FemHead_Rt", "Femoral head R", 0xFF40A0FF, false, masks["FemHead_Rt"]),
            new("Penile_Bulb", "Penile bulb", 0xFFE070E0, false, masks["Penile_Bulb"]),
            new("BODY", "Body", 0xFF40D040, false, masks["BODY"]),
        };
        return new PlanImage(ct, dose, prescriptionGy, structures, "Synthetic pelvis phantom (not patient data)");
    }

    private static double Gaussian(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}
