using System.Globalization;
using System.Text.RegularExpressions;

namespace RTAgents.Core.Privacy;

/// <summary>What the guard found. Never carries the matched value, so it is safe to log and show.</summary>
public sealed record PhiFinding(string Kind);

/// <summary>
/// Last line of defence: scans text that is about to leave the machine for patient identifiers.
/// Two layers:
///  - patient-specific: the current patient's MRN, name and date of birth, taken from the vault;
///  - generic: any MRN-like run of digits (default 7–10 digits), which catches identifiers of
///    patients the guard was not told about, e.g. an MRN typed into a structure ID like <c>PTV_12345678</c>.
/// The guard is a safety net, not the de-identification step: the TPS boundary must already have
/// replaced identifiers with the pseudonym before anything reaches the agents.
/// </summary>
public sealed class PhiGuard
{
    // Digits not preceded by a letter, digit or '.' and not followed by a digit or '.', so decimals
    // (0.12345678, 1.2345678e-5) don't match but "_12345678" and "MRN:12345678" do.
    private const string GenericMrnTemplate = @"(?<![A-Za-z0-9.])\d{{{0},{1}}}(?![0-9.])";

    private readonly List<(Regex Pattern, string Kind)> _rules;

    private PhiGuard(List<(Regex, string)> rules) => _rules = rules;

    /// <summary>Generic rules only. <paramref name="minDigits"/>–<paramref name="maxDigits"/> sets the MRN-like length.</summary>
    public static PhiGuard Generic(int minDigits = 7, int maxDigits = 10)
    {
        if (minDigits < 5 || maxDigits < minDigits) throw new ArgumentOutOfRangeException(nameof(minDigits));
        var pattern = string.Format(CultureInfo.InvariantCulture, GenericMrnTemplate, minDigits, maxDigits);
        return new PhiGuard([(new Regex(pattern, RegexOptions.CultureInvariant), "MRN-like number")]);
    }

    /// <summary>A guard with no rules, for code paths that never send data out (tests of other components).</summary>
    public static PhiGuard None { get; } = new([]);

    /// <summary>Adds rules for one patient. Returns a new guard; this one is unchanged.</summary>
    public PhiGuard ForPatient(PatientIdentity id)
    {
        // Patient-specific rules go first so a finding names the most specific match.
        var rules = new List<(Regex, string)>();
        const RegexOptions opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        var mrn = id.Mrn.Trim();
        if (mrn.Length > 0)
        {
            rules.Add((new Regex($@"(?<![A-Za-z0-9]){Regex.Escape(mrn)}(?![A-Za-z0-9])", opts), "patient MRN"));
            var noZeros = mrn.TrimStart('0');
            if (noZeros.Length >= 4 && noZeros != mrn)
                rules.Add((new Regex($@"(?<![A-Za-z0-9]){Regex.Escape(noZeros)}(?![A-Za-z0-9])", opts), "patient MRN"));
        }

        var first = Clean(id.FirstName);
        var last = Clean(id.LastName);
        if (last is not null)
        {
            // Last name alone when long enough to be distinctive; short ones only as part of the full name.
            if (last.Length >= 4) rules.Add((Word(last, opts), "patient name"));
            if (first is not null)
            {
                const string sep = @"[\s,^_.]+"; // "Jane Doe", "Doe, Jane", DICOM "Doe^Jane", "Doe_Jane"
                rules.Add((new Regex($@"\b{Regex.Escape(first)}{sep}{Regex.Escape(last)}\b", opts), "patient name"));
                rules.Add((new Regex($@"\b{Regex.Escape(last)}{sep}{Regex.Escape(first)}\b", opts), "patient name"));
            }
        }

        if (id.DateOfBirth is { } dob)
        {
            string[] formats = ["yyyy-MM-dd", "yyyyMMdd", "MM/dd/yyyy", "M/d/yyyy", "MM-dd-yyyy", "dd.MM.yyyy", "d MMM yyyy", "MMM d, yyyy", "MMMM d, yyyy"];
            foreach (var f in formats.Select(f => dob.ToString(f, CultureInfo.InvariantCulture)).Distinct())
                rules.Add((new Regex($@"(?<![A-Za-z0-9]){Regex.Escape(f)}(?![A-Za-z0-9])", opts), "date of birth"));
        }
        rules.AddRange(_rules);
        return new PhiGuard(rules);
    }

    public PhiFinding? Scan(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var (pattern, kind) in _rules)
            if (pattern.IsMatch(text)) return new PhiFinding(kind);
        return null;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static Regex Word(string s, RegexOptions opts) => new($@"(?<![\p{{L}}]){Regex.Escape(s)}(?![\p{{L}}])", opts);
}

/// <summary>Thrown when outbound data contains a patient identifier. The message never contains the identifier.</summary>
public sealed class PhiLeakException(string kind, string destination)
    : Exception($"Blocked an outbound request to {destination}: it contained a {kind}. Nothing was sent.")
{
    public string Kind { get; } = kind;
}
