using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Aiursoft.DocsViewer.ExamRunner.Reporting;

public static class ExamReportWriter
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task WriteAsync(RepetitionReport report, string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "report.json"), JsonSerializer.Serialize(report, Options), token);
        var html = new StringBuilder(HtmlStart("Exam Run"));
        html.Append("<h1>Exam Run</h1><p>Incomplete: ").Append(report.Incomplete)
            .Append(" · Candidate: ").Append(Encode(report.CandidateId))
            .Append(" · Model: ").Append(Encode(report.Model)).Append(" · Repetition: ")
            .Append(report.Repetition).Append(" · Score: ").Append(Number(report.Total));
        if (!string.IsNullOrWhiteSpace(report.EmbeddingModel))
        {
            html.Append(" · Embedding: <code>").Append(Encode(report.EmbeddingModel)).Append("</code>");
        }
        if (!string.IsNullOrWhiteSpace(report.ScenarioHash))
        {
            html.Append(" · Scenario hash: <code>").Append(Encode(ShortHash(report.ScenarioHash))).Append("</code>");
        }
        AppendGitHtml(html, report.Git);
        html.Append("</p><h2>Scenarios</h2><table><tr><th>ID</th><th>Valid</th><th>Passed</th><th>Score</th><th>Elapsed (s)</th><th>Failure</th><th>Error</th></tr>");
        foreach (var scenario in report.Scenarios)
        {
            var cssClass = scenario.Passed ? "pass" : "fail";
            html.Append("<tr class=\"").Append(cssClass).Append("\"><td>").Append(Encode(scenario.Id))
                .Append("</td><td>").Append(scenario.Valid)
                .Append("</td><td>").Append(scenario.Passed)
                .Append("</td><td>").Append(Number(scenario.Score))
                .Append("</td><td>").Append(Number(scenario.ElapsedSeconds))
                .Append("</td><td>").Append(Encode(scenario.FailureKind))
                .Append("</td><td>").Append(Encode(scenario.Error)).Append("</td></tr>");
        }
        html.Append("</table><h2>Dimensions</h2><table><tr><th>Dimension</th><th>Score</th><th>Weight</th><th>Contribution</th></tr>");
        foreach (var dimension in report.Dimensions)
            html.Append("<tr><td>").Append(Encode(dimension.Dimension)).Append("</td><td>")
                .Append(Number(dimension.Score)).Append("</td><td>").Append(Number(dimension.Weight))
                .Append("</td><td>").Append(Number(dimension.Contribution)).Append("</td></tr>");
        html.Append("</table><h2>Assertions</h2><table><tr><th>Scenario</th><th>ID</th><th>Dimension</th><th>Matched</th><th>Earned / Max</th><th>Required</th><th>HardFail</th><th>Detail</th></tr>");
        foreach (var scenario in report.Scenarios)
        foreach (var assertion in scenario.Assertions)
            html.Append("<tr class=\"").Append(assertion.Matched ? "pass" : "fail").Append("\"><td>")
                .Append(Encode(scenario.Id)).Append("</td><td>").Append(Encode(assertion.Id))
                .Append("</td><td>").Append(Encode(assertion.Dimension)).Append("</td><td>")
                .Append(assertion.Matched).Append("</td><td>")
                .Append(Number(assertion.Earned)).Append(" / ").Append(Number(assertion.Maximum)).Append("</td><td>")
                .Append(assertion.Required).Append("</td><td>")
                .Append(assertion.HardFail).Append("</td><td>")
                .Append(Encode(assertion.Detail)).Append("</td></tr>");
        html.Append("</table>");

        if (report.Scenarios.Any(scenario => scenario.Steps is { Count: > 0 }))
        {
            html.Append("<h2>Execution Traces</h2>");
            foreach (var scenario in report.Scenarios)
            {
                if (scenario.Steps is not { Count: > 0 }) continue;
                var openAttr = scenario.Passed ? string.Empty : " open";
                html.Append("<details").Append(openAttr).Append("><summary class=\"")
                    .Append(scenario.Passed ? "pass" : "fail").Append("\"><strong>")
                    .Append(Encode(scenario.Id)).Append("</strong> — ")
                    .Append(scenario.Passed ? "PASS" : scenario.Valid ? "FAIL" : "INVALID")
                    .Append(" (").Append(Number(scenario.Score)).Append("/100, ")
                    .Append(Number(scenario.ElapsedSeconds)).Append("s)</summary>");
                foreach (var step in scenario.Steps)
                {
                    html.Append("<div class=\"step\"><h3>Step ").Append(step.StepIndex)
                        .Append(" — ").Append(step.Valid ? "Valid" : "Invalid")
                        .Append(" (iterations: ").Append(step.IterationCount)
                        .Append(", tools: ").Append(step.Tools.Count)
                        .Append(", elapsed: ").Append(Number(step.ElapsedSeconds)).Append("s)</h3>");
                    html.Append("<p><strong>Question:</strong> ").Append(Encode(step.Question)).Append("</p>");
                    if (!string.IsNullOrWhiteSpace(step.CurrentDocumentPath))
                    {
                        html.Append("<p><strong>Current document:</strong> <code>")
                            .Append(Encode(step.CurrentDocumentPath)).Append("</code></p>");
                    }
                    if (!string.IsNullOrWhiteSpace(step.Error))
                    {
                        html.Append("<p class=\"fail\"><strong>Error:</strong> ").Append(Encode(step.Error)).Append("</p>");
                    }
                    if (step.Tools.Count > 0)
                    {
                        html.Append("<h4>Tool Calls</h4><ol>");
                        foreach (var tool in step.Tools)
                        {
                            html.Append("<li><strong>").Append(Encode(tool.Name)).Append("</strong>")
                                .Append(" (iter ").Append(tool.Iteration)
                                .Append(", ").Append(Number(tool.ElapsedSeconds)).Append("s");
                            if (!string.IsNullOrWhiteSpace(tool.Outcome))
                                html.Append(", ").Append(Encode(tool.Outcome));
                            if (!string.IsNullOrWhiteSpace(tool.CallId))
                                html.Append(", callId: <code>").Append(Encode(tool.CallId)).Append("</code>");
                            html.Append(")<details><summary>Parameters</summary><pre>")
                                .Append(Encode(FormatJson(tool.Parameters))).Append("</pre></details>")
                                .Append("<details><summary>Result</summary><pre>")
                                .Append(Encode(FormatJson(tool.Result))).Append("</pre></details></li>");
                        }
                        html.Append("</ol>");
                    }
                    if (step.Thinking is { Count: > 0 })
                    {
                        html.Append("<details><summary>Thinking (").Append(step.Thinking.Count).Append(" block(s))</summary>");
                        foreach (var block in step.Thinking)
                        {
                            html.Append("<pre>").Append(Encode(block)).Append("</pre>");
                        }
                        html.Append("</details>");
                    }
                    html.Append("<h4>Response</h4><pre>").Append(Encode(step.Response)).Append("</pre>");
                    if (step.RawResponse is not null)
                    {
                        html.Append("<details open><summary>Raw Model Output (overridden by server)</summary><pre>")
                            .Append(Encode(step.RawResponse)).Append("</pre></details>");
                    }
                    html.Append("<details><summary>State Snapshot</summary><pre>")
                        .Append(Encode(FormatJson(step.State))).Append("</pre></details></div>");
                }
                html.Append("</details>");
            }
        }

        html.Append("</body></html>");
        await File.WriteAllTextAsync(Path.Combine(directory, "report.html"), html.ToString(), token);
    }

    public static async Task WriteSummaryAsync(SummaryReport report, string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "summary.json"), JsonSerializer.Serialize(report, Options), token);
        var html = new StringBuilder(HtmlStart("Exam Summary"));
        html.Append("<h1>Exam Summary</h1><p>Started (UTC): ").Append(Encode(report.StartedAt.ToString("O")))
            .Append(" · Pass threshold: ").Append(report.FailBelow.ToString(CultureInfo.InvariantCulture))
            .Append(" · Passed: ").Append(report.Passed);
        if (!string.IsNullOrWhiteSpace(report.EmbeddingModel))
        {
            html.Append(" · Embedding: <code>").Append(Encode(report.EmbeddingModel)).Append("</code>");
        }
        if (!string.IsNullOrWhiteSpace(report.ScenarioHash))
        {
            html.Append(" · Scenario hash: <code>").Append(Encode(ShortHash(report.ScenarioHash))).Append("</code>");
        }
        AppendGitHtml(html, report.Git);
        html.Append("</p><table><tr><th>Candidate</th><th>Model</th><th>Mean</th><th>Min</th><th>Max</th><th>Stddev</th><th>Completion</th><th>Incomplete</th><th>Invalid scenarios</th></tr>");
        foreach (var candidate in report.Candidates)
            html.Append("<tr><td>").Append(Encode(candidate.Id)).Append("</td><td>").Append(Encode(candidate.Model))
                .Append("</td><td>").Append(Number(candidate.Mean)).Append("</td><td>").Append(Number(candidate.Minimum))
                .Append("</td><td>").Append(Number(candidate.Maximum)).Append("</td><td>").Append(Number(candidate.StandardDeviation))
                .Append("</td><td>").Append(Number(candidate.CompletionRate)).Append("</td><td>")
                .Append(candidate.IncompleteRuns).Append("</td><td>").Append(candidate.InvalidScenarios).Append("</td></tr>");
        html.Append("</table><h2>Dimension averages</h2><table><tr><th>Candidate</th><th>Dimension</th><th>Mean score</th><th>Mean contribution</th></tr>");
        foreach (var candidate in report.Candidates)
        foreach (var dimension in candidate.Dimensions)
            html.Append("<tr><td>").Append(Encode(candidate.Id)).Append("</td><td>")
                .Append(Encode(dimension.Dimension)).Append("</td><td>").Append(Number(dimension.MeanScore))
                .Append("</td><td>").Append(Number(dimension.MeanContribution)).Append("</td></tr>");
        html.Append("</table></body></html>");
        await File.WriteAllTextAsync(Path.Combine(directory, "summary.html"), html.ToString(), token);
    }

    private static void AppendGitHtml(StringBuilder html, GitMetadata? git)
    {
        if (git is null || string.IsNullOrWhiteSpace(git.Commit)) return;
        var shortSha = git.Commit.Length > 7 ? git.Commit[..7] : git.Commit;
        var dirtySuffix = git.Dirty == true ? "-dirty" : string.Empty;
        var branchSuffix = string.IsNullOrWhiteSpace(git.Branch) ? string.Empty : $" ({git.Branch})";
        html.Append(" · Commit: <span title=\"").Append(Encode(git.Commit)).Append("\"><code>")
            .Append(Encode(shortSha + dirtySuffix)).Append("</code></span>")
            .Append(Encode(branchSuffix));
    }

    private static string ShortHash(string hash) => hash.Length > 12 ? hash[..12] : hash;

    private static string FormatJson(JsonElement element) =>
        element.ValueKind == JsonValueKind.Undefined
            ? "null"
            : JsonSerializer.Serialize(element, Options);

    private static string HtmlStart(string title) => "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + title +
        "</title><style>body{font-family:sans-serif;max-width:1100px;margin:2rem auto;line-height:1.5}table{border-collapse:collapse;width:100%;margin-bottom:1.5rem}td,th{border:1px solid #ccc;padding:.5rem;text-align:left}details{border:1px solid #ddd;border-radius:4px;padding:.5rem .75rem;margin:.75rem 0}summary{cursor:pointer}pre{background:#f6f8fa;padding:.75rem;overflow-x:auto;white-space:pre-wrap;word-break:break-word;border-radius:4px}.step{border-top:1px solid #eee;margin-top:.75rem;padding-top:.5rem}.pass{color:#157347}.fail{color:#b02a37}</style></head><body>";
    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? "");
    private static string Number(double value) => value.ToString("F2", CultureInfo.InvariantCulture);
}
