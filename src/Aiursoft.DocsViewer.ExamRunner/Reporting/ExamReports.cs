using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aiursoft.DocsViewer.ExamRunner.Reporting;

public sealed record GitMetadata(
    string Commit,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Branch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Dirty = null);

public sealed record AssertionReport(
    string Id,
    string Dimension,
    bool Matched,
    double Earned = 0,
    double Maximum = 0,
    bool Required = true,
    bool HardFail = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null);

public sealed record ToolTraceReport(
    string Name,
    JsonElement Parameters,
    JsonElement Result,
    int Iteration,
    double ElapsedSeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CallId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome = null);

public sealed record StepReport(
    int StepIndex,
    string Question,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CurrentDocumentPath,
    IReadOnlyList<ToolTraceReport> Tools,
    JsonElement State,
    string Response,
    int IterationCount,
    double ElapsedSeconds,
    bool Valid,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Thinking = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RawResponse = null);

public sealed record ScenarioReport(
    string Id,
    bool Valid,
    bool Passed,
    double Score,
    double ElapsedSeconds,
    string? FailureKind,
    IReadOnlyList<AssertionReport> Assertions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StepReport>? Steps = null);

public sealed record DimensionReport(string Dimension, double Score, double Weight, double Contribution);

public sealed record RepetitionReport(
    string SchemaVersion,
    string CandidateId,
    string Model,
    int Repetition,
    double Total,
    bool Incomplete,
    IReadOnlyList<DimensionReport> Dimensions,
    IReadOnlyList<ScenarioReport> Scenarios,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScenarioHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GitMetadata? Git = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EmbeddingModel = null);

public sealed record DimensionSummary(string Dimension, double MeanScore, double MeanContribution);

public sealed record CandidateSummary(
    string Id,
    string Model,
    int Repetitions,
    double Mean,
    double Minimum,
    double Maximum,
    double StandardDeviation,
    double CompletionRate,
    int IncompleteRuns,
    int InvalidScenarios,
    IReadOnlyList<DimensionSummary> Dimensions);

public sealed record SummaryReport(
    string SchemaVersion,
    DateTimeOffset StartedAt,
    double FailBelow,
    bool Passed,
    IReadOnlyList<CandidateSummary> Candidates,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScenarioHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GitMetadata? Git = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EmbeddingModel = null);
