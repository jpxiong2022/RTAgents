using System.Text.Json.Serialization;

namespace RTAgents.Core.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<ExternalReportStatus>))]
public enum ExternalReportStatus { Completed, Failed, TimedOut }

/// <summary>
/// A report produced by an institutional tool on the final draft plan (e.g. the PCT plan check or a DVH summary).
/// The report content itself is saved under the run folder and is <b>never</b> sent to a model — it can contain patient
/// identifiers. Only the name and status are visible to agents. Reviewers read the file.
/// </summary>
public sealed record ExternalReport(
    string Name,
    string Action,
    ExternalReportStatus Status,
    string? File,          // path relative to the run folder, when the tool returned output
    string? Error,         // scrubbed of the patient ID; local display only
    DateTimeOffset Timestamp);

/// <summary>Runs institutional reports for the plan currently in the TPS. Implemented over the AIService job queue.</summary>
public interface IPlanReportProvider
{
    /// <param name="reportDirectory">Absolute folder where report files are written (inside the run folder).</param>
    /// <param name="filePrefix">Prefix for file names, e.g. "round1_", so reruns after a change request don't overwrite.</param>
    Task<IReadOnlyList<ExternalReport>> RunAsync(string reportDirectory, string filePrefix, CancellationToken ct);
}
