namespace RTAgents.Core.Contracts;

/// <summary>Output of the Structure Prep and Beam Geometry agents.</summary>
public sealed record SetupResult(string Summary, IReadOnlyList<string> Actions);
