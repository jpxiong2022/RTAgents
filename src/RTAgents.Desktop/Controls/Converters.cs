using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace RTAgents.Desktop.Controls;

public static class Converters
{
    /// <summary>uint ARGB → brush (structure colours from the imaging model).</summary>
    public static readonly IValueConverter ArgbToBrush = new FuncValueConverter<uint, IBrush>(argb => new SolidColorBrush(Color.FromUInt32(argb)));

    /// <summary>Approval step state → dot colour (design tokens).</summary>
    public static readonly IValueConverter StepBrush = new FuncValueConverter<Client.ApprovalStepState, IBrush>(s => s switch
    {
        Client.ApprovalStepState.Approved => new SolidColorBrush(Color.Parse("#1e8e4f")),
        Client.ApprovalStepState.AwaitingReview => new SolidColorBrush(Color.Parse("#b7791f")),
        Client.ApprovalStepState.ChangesRequested => new SolidColorBrush(Color.Parse("#c0392b")),
        _ => new SolidColorBrush(Color.Parse("#9aa5b1")),
    });

    public static readonly IValueConverter GoalMark = new FuncValueConverter<bool, string>(met => met ? "✓" : "✗");

    public static readonly IValueConverter Comparator = new FuncValueConverter<Core.Domain.Comparator, string>(c =>
        c == Core.Domain.Comparator.LessOrEqual ? "≤" : "≥");

    public static readonly IValueConverter Number2 = new FuncValueConverter<double, string>(d => d.ToString("F2", CultureInfo.CurrentCulture));

    private static IBrush Hex(string c) => new SolidColorBrush(Color.Parse(c));

    /// <summary>Met → green, not met → red (goal marks and margins).</summary>
    public static readonly IValueConverter MetBrush = new FuncValueConverter<bool, IBrush>(met => Hex(met ? "#1e8e4f" : "#c0392b"));

    public static readonly IValueConverter HardConstraints = new FuncValueConverter<bool, string>(ok => ok ? "✓ met" : "✗ FAILED");

    public static readonly IValueConverter Positive = new FuncValueConverter<int, bool>(n => n > 0);
    public static readonly IValueConverter Zero = new FuncValueConverter<int, bool>(n => n == 0);

    public static readonly IValueConverter QaMark = new FuncValueConverter<Core.Contracts.QaFinding?, string>(f =>
        f is null ? "" : f.Passed ? "✓" : f.Severity == "error" ? "✗" : "!");

    public static readonly IValueConverter QaBrush = new FuncValueConverter<Core.Contracts.QaFinding?, IBrush>(f =>
        Hex(f is null || f.Passed ? "#1e8e4f" : f.Severity == "error" ? "#c0392b" : "#b7791f"));

    /// <summary>Job status → pill colour.</summary>
    public static readonly IValueConverter StatusBrush = new FuncValueConverter<Core.Api.JobStatus, IBrush>(s => Hex(s switch
    {
        Core.Api.JobStatus.Running or Core.Api.JobStatus.Queued => "#1f6fb2",
        Core.Api.JobStatus.AwaitingReview => "#b7791f",
        Core.Api.JobStatus.Completed => "#1e8e4f",
        Core.Api.JobStatus.Failed => "#c0392b",
        _ => "#6b7785",
    }));

    /// <summary>Time since an update, e.g. "just now", "5 min ago", "3 h ago", "2 d ago", then the date.</summary>
    public static readonly IValueConverter Ago = new FuncValueConverter<DateTimeOffset, string>(t => AgoText(t, DateTimeOffset.UtcNow));

    public static string AgoText(DateTimeOffset t, DateTimeOffset now)
    {
        var d = now - t;
        if (d < TimeSpan.FromMinutes(1)) return "just now";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes} min ago";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours} h ago";
        if (d < TimeSpan.FromDays(7)) return $"{(int)d.TotalDays} d ago";
        return t.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }
}
