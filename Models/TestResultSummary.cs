namespace PathwayDevTool.Models
{
    /// <summary>
    /// The last finished run of one test project, saved in <c>test-results.json</c> by the project's full path (its
    /// <see cref="TestProject.Key"/>), so the Tests page shows it again after a restart. The test cases themselves (names,
    /// outcomes, failure messages) are saved apart, one file per project (<c>TestCaseStore</c>).
    /// </summary>
    public class TestResultSummary
    {
        /// <summary>A <see cref="TestRunState"/> name: Passed, Failed, BuildFailed or Stopped (anything else reads as not run).</summary>
        public string State { get; set; } = nameof(TestRunState.NotRun);

        public int Total { get; set; }

        public int Passed { get; set; }

        public int Failed { get; set; }

        public int Skipped { get; set; }

        public int NotRun { get; set; }

        public DateTime? LastRun { get; set; }

        public double? DurationSeconds { get; set; }

        /// <summary>Why the run did not produce results (build errors), or what went wrong beside the failed tests.</summary>
        public string? ErrorText { get; set; }
    }
}
