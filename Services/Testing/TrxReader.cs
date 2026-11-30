using PathwayDevTool.Models;
using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;

namespace PathwayDevTool.Services.Testing;

/// <summary>One test result of a TRX file.</summary>
public sealed record TrxResult(string Name, string? ClassName, string? MethodName, TestOutcome Outcome, double? DurationMs, string? Message, string? StackTrace);

/// <summary>The results of one test run, over all of its TRX files (one per target framework).</summary>
public sealed class TrxSummary
{
    public List<TrxResult> Results { get; } = [];

    public int Failed => Results.Count(r => r.Outcome == TestOutcome.Failed);

    /// <summary>The run itself failed (a crashed or aborted test host) beside or instead of failed tests.</summary>
    public string? RunError { get; set; }
}

/// <summary>Reads the Visual Studio TRX files <c>dotnet test --logger trx</c> writes.</summary>
public static class TrxReader
{
    private const int MaxMessageLength = 4000;
    private const int MaxStackTraceLength = 8000;

    private static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>
    /// Every test result of the <c>*.trx</c> files under <paramref name="directory"/> written at or after
    /// <paramref name="notBeforeUtc"/>; null when there is none (the build failed before any test ran). Names are made unique
    /// (<see cref="TestNames"/>). Call it off the UI thread.
    /// </summary>
    public static TrxSummary? ReadAll(string directory, DateTime notBeforeUtc)
    {
        if (!Directory.Exists(directory)) return null;

        var files = Directory.EnumerateFiles(directory, "*.trx", SearchOption.AllDirectories)
            .Where(f => File.GetLastWriteTimeUtc(f) >= notBeforeUtc)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0) return null;

        var summary = new TrxSummary();
        var names = new TestNames();
        var runErrors = new List<string>();
        foreach (var file in files)
        {
            try
            {
                ReadFile(XDocument.Load(file), summary, names, runErrors);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Tests] Cannot read {file}: {ex.Message}");
                runErrors.Add($"Could not read the result file {Path.GetFileName(file)}: {ex.Message}");
            }
        }

        if (runErrors.Count > 0) summary.RunError = string.Join('\n', runErrors.Distinct());
        return summary;
    }

    private static void ReadFile(XDocument document, TrxSummary summary, TestNames names, List<string> runErrors)
    {
        int failedBefore = summary.Failed;

        // The class and method of each test (TestDefinitions/UnitTest/TestMethod), by test id: the result only carries its
        // display name, which for a custom DisplayName says nothing about either (and a run of selected tests filters by them).
        var methodById = new Dictionary<string, (string? Class, string? Method)>(StringComparer.OrdinalIgnoreCase);
        foreach (var test in document.Descendants(Ns + "UnitTest"))
        {
            if (test.Attribute("id")?.Value is not { } id || test.Element(Ns + "TestMethod") is not { } method) continue;
            methodById[id] = (method.Attribute("className")?.Value, method.Attribute("name")?.Value);
        }

        foreach (var result in document.Descendants(Ns + "UnitTestResult"))
        {
            var outcome = result.Attribute("outcome")?.Value switch
            {
                "Passed" => TestOutcome.Passed,
                "Failed" or "Error" or "Timeout" or "Aborted" => TestOutcome.Failed,
                // NotExecuted (a skipped test), Inconclusive, Pending, …: did not run. The ResultSummary counters say
                // notExecuted="0" for an xUnit [Fact(Skip = …)], so the outcomes are what counts, not the counters.
                _ => TestOutcome.Skipped
            };

            var name = names.Unique(result.Attribute("testName")?.Value ?? "(unnamed test)");
            var (cls, methodName) = result.Attribute("testId")?.Value is { } testId ? methodById.GetValueOrDefault(testId) : default;
            double? duration = TimeSpan.TryParse(result.Attribute("duration")?.Value, CultureInfo.InvariantCulture, out var span)
                ? span.TotalMilliseconds
                : null;

            string? message = null, stack = null;
            if (outcome == TestOutcome.Failed)
            {
                var error = result.Element(Ns + "Output")?.Element(Ns + "ErrorInfo");
                message = Cut(Clean(error?.Element(Ns + "Message")?.Value), MaxMessageLength);
                stack = Cut(Clean(error?.Element(Ns + "StackTrace")?.Value), MaxStackTraceLength);
            }
            else if (outcome == TestOutcome.Skipped)
            {
                // xUnit writes the skip reason to the result's StdOut.
                message = Cut(Clean(result.Element(Ns + "Output")?.Element(Ns + "StdOut")?.Value), MaxMessageLength);
            }

            summary.Results.Add(new TrxResult(name, cls, methodName, outcome, duration, NullIfEmpty(message), NullIfEmpty(stack)));
        }

        // A run that failed without a failed test: the test host crashed or the run was aborted. Its reason is in RunInfos.
        var runOutcome = document.Descendants(Ns + "ResultSummary").FirstOrDefault()?.Attribute("outcome")?.Value;
        if (summary.Failed == failedBefore && runOutcome is "Failed" or "Error" or "Aborted" or "Timeout")
        {
            var infos = document.Descendants(Ns + "RunInfo")
                .Where(i => i.Attribute("outcome")?.Value is "Error" or "Failed")
                .Select(i => Clean(i.Element(Ns + "Text")?.Value))
                .Where(t => t.Length > 0)
                .ToList();
            runErrors.Add(infos.Count > 0 ? string.Join('\n', infos) : $"The test run ended with the outcome “{runOutcome}”.");
        }
    }

    // TRX keeps Windows line ends (&#xD;) inside the text.
    private static string Clean(string? text) => (text ?? "").Replace("\r", "").Trim('\n').TrimEnd();

    private static string Cut(string text, int max) => text.Length > max ? text[..max] + "…" : text;

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
