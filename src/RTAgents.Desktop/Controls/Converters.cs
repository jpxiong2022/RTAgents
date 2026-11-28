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
}
