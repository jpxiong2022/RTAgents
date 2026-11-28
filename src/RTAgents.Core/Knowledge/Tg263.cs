using System.Text.RegularExpressions;

namespace RTAgents.Core.Knowledge;

/// <summary>
/// Tiny TG-263 nomenclature helper: a seed table of standard names with common local synonyms.
/// Replace/extend with the full TG-263 table and your institution's historical names.
/// </summary>
public static partial class Tg263
{
    private static readonly Dictionary<string, string[]> Synonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Rectum"] = ["rectum", "rect", "rectal"],
        ["Bladder"] = ["bladder", "blad", "urinary bladder"],
        ["Femur_Head_L"] = ["femur_head_l", "femhead_lt", "fem head l", "left femoral head", "lt femoral head", "femoralhead_l", "femur_l"],
        ["Femur_Head_R"] = ["femur_head_r", "femhead_rt", "fem head r", "right femoral head", "rt femoral head", "femoralhead_r", "femur_r"],
        ["PenileBulb"] = ["penilebulb", "penile_bulb", "penile bulb", "bulb"],
        ["Bowel_Small"] = ["bowel_small", "small bowel", "smallbowel", "sb"],
        ["Bowel_Large"] = ["bowel_large", "large bowel", "colon", "sigmoid"],
        ["External"] = ["external", "body", "skin", "outer contour"],
        ["SpinalCord"] = ["spinalcord", "spinal cord", "cord"],
        ["Parotid_L"] = ["parotid_l", "lt parotid", "left parotid", "parotid lt"],
        ["Parotid_R"] = ["parotid_r", "rt parotid", "right parotid", "parotid rt"],
        ["Brainstem"] = ["brainstem", "brain stem", "bs"],
    };

    public static IReadOnlyCollection<string> StandardNames => Synonyms.Keys;

    [GeneratedRegex(@"[\s\-\.]+")]
    private static partial Regex Separators();

    private static string Normalize(string s) => Separators().Replace(s.Trim().ToLowerInvariant(), "_");

    /// <summary>Candidate standard names with a crude confidence (1.0 exact synonym, 0.6 partial).</summary>
    public static IReadOnlyList<(string StandardName, double Confidence)> Lookup(string localName)
    {
        var n = Normalize(localName);
        var hits = new List<(string, double)>();
        foreach (var (std, syns) in Synonyms)
        {
            if (Normalize(std) == n || syns.Any(s => Normalize(s) == n)) hits.Add((std, 1.0));
            else if (syns.Any(s => n.Contains(Normalize(s)) || Normalize(s).Contains(n))) hits.Add((std, 0.6));
        }
        return hits.OrderByDescending(h => h.Item2).ToList();
    }
}
