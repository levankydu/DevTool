using CommunityToolkit.Mvvm.ComponentModel;

namespace PathwayDevTool.Models
{
    /// <summary>Where a test project is: idle with its last result, waiting, listing its tests, building, running.</summary>
    public enum TestRunState
    {
        NotRun,
        Queued,
        /// <summary><c>dotnet test --list-tests</c> (Find tests): builds the project and lists its test cases, runs nothing.</summary>
        Discovering,
        Building,
        Running,
        Passed,
        Failed,
        BuildFailed,
        /// <summary>A run stopped by the user after some tests ran: those keep their result, the others stay "not run".</summary>
        Stopped
    }

    /// <summary>
    /// A test project of the loaded solution (a project that references the test SDK), its test cases and the result of its
    /// last run. Its service is the one it references (or, without a reference, the one whose folder it sits in); see
    /// <c>TestProjectDetector</c>. Identity is <see cref="Key"/>, the full path: two test projects may share a name
    /// (the solution has two <c>Jobs.UnitTests</c>).
    /// </summary>
    public partial class TestProject : ObservableObject
    {
        public string Name { get; init; } = "";

        public string ProjectPath { get; init; } = "";

        /// <summary>The full path of the project file (the key of the saved results and test cases).</summary>
        public string Key { get; init; } = "";

        /// <summary>Unique among the solution's test projects: the name of its log file and results folder.</summary>
        public string FileStem { get; set; } = "";

        public string? RelativeProjectPath { get; set; }

        public string? RelativeFolderPath { get; set; }

        /// <summary>From the project file (<c>TargetFramework</c> or <c>TargetFrameworks</c>); null when it is set elsewhere.</summary>
        public string? TargetFramework { get; init; }

        public string TargetFrameworkText => string.IsNullOrEmpty(TargetFramework) ? "–" : TargetFramework;

        /// <summary>The full paths of the projects it references (from its project file): their build errors are its errors too.</summary>
        public IReadOnlyList<string> References { get; init; } = [];

        /// <summary>The service under test; null when no service matches (the test project is still listed).</summary>
        public Microservice? Service { get; set; }

        public bool HasService => Service != null;

        public string ServiceName => Service?.Name ?? "No service";

        [ObservableProperty]
        private TestRunState state;

        /// <summary>Queued for Find tests (not for a run): the card says so.</summary>
        [ObservableProperty]
        private bool isQueuedForDiscovery;

        // ----- Counts: from the test cases when they are known, otherwise from the saved summary -----

        [ObservableProperty]
        private int total;

        [ObservableProperty]
        private int passed;

        [ObservableProperty]
        private int failed;

        [ObservableProperty]
        private int skipped;

        [ObservableProperty]
        private int notRunCount;

        /// <summary>When the last finished run ended.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(LastRunText))]
        private DateTime? lastRunTime;

        /// <summary>Wall time of the last finished run: restore, build and the tests themselves.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(LastRunText))]
        private TimeSpan? duration;

        /// <summary>Build errors, or what else went wrong (an aborted run, a failed Find tests), of the last run.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasErrorText))]
        private string? errorText;

        /// <summary>The latest line <c>dotnet test</c> printed, while it is active (restore and build can take minutes).</summary>
        [ObservableProperty]
        private string? activity;

        // ----- The run in progress: how many tests it reported, how many failed, how many it is for -----

        [ObservableProperty]
        private int runDone;

        [ObservableProperty]
        private int runFailed;

        /// <summary>The number of tests the run is for (all known cases, or the selection); null while unknown.</summary>
        [ObservableProperty]
        private int? runTarget;

        /// <summary>The run in progress is for selected tests only (Run selected, Run failed, a row's ▶).</summary>
        [ObservableProperty]
        private bool isPartialRun;

        /// <summary>Shown in the Tests page's inspector (its card / row gets the "selected" look). UI state only.</summary>
        [ObservableProperty]
        private bool isSelected;

        /// <summary>Ends the run or Find tests in progress (set while it is queued or active).</summary>
        public CancellationTokenSource? Cancellation { get; set; }

        /// <summary>The result before the job in progress, put back when it is cancelled or only listed the tests.</summary>
        public TestResultSummary? ResultBeforeRun { get; set; }

        #region Test cases

        private List<TestCase> _cases = [];
        private Dictionary<string, TestCase> _caseByName = new(StringComparer.Ordinal);

        /// <summary>Every test case, as last listed or run. Empty while <see cref="CasesKnown"/> is false.</summary>
        public IReadOnlyList<TestCase> Cases => _cases;

        /// <summary>The test cases have been listed (Find tests) or run at least once.</summary>
        [ObservableProperty]
        private bool casesKnown;

        /// <summary>Raised when cases are added or replaced (not when only their outcomes change): the inspector rebuilds its tree.</summary>
        public event Action<TestProject>? CasesReplaced;

        public TestCase? FindCase(string name) => _caseByName.GetValueOrDefault(name);

        public void SetCases(IEnumerable<TestCase> cases)
        {
            _cases = [.. cases];
            _caseByName = new Dictionary<string, TestCase>(StringComparer.Ordinal);
            foreach (var c in _cases) _caseByName.TryAdd(c.Name, c);
            CasesKnown = true;
            RecountCases();
            CasesReplaced?.Invoke(this);
        }

        /// <summary>
        /// Puts a run's results (from its TRX files) on the cases with the same names, adds the ones the list did not have, and
        /// with <paramref name="removeMissing"/> (a run of the whole project) drops the cases the run did not report (tests that
        /// are gone, or a listed theory now reported row by row). A run of some tests leaves the others as they were. The tree is
        /// rebuilt only when cases were added, dropped or moved to another class.
        /// </summary>
        public void MergeResults(IEnumerable<TestCase> results, bool removeMissing)
        {
            bool structure = false;
            var reported = new HashSet<string>(StringComparer.Ordinal);
            foreach (var result in results)
            {
                reported.Add(result.Name);
                if (_caseByName.TryGetValue(result.Name, out var known))
                {
                    known.Outcome = result.Outcome;
                    known.DurationMs = result.DurationMs;
                    known.Message = result.Message;
                    known.StackTrace = result.StackTrace;
                    structure |= known.UpdateIdentity(result.ClassName, result.MethodName);
                }
                else
                {
                    _cases.Add(result);
                    _caseByName[result.Name] = result;
                    structure = true;
                }
            }

            if (removeMissing)
            {
                int removed = _cases.RemoveAll(c => !reported.Contains(c.Name));
                if (removed > 0)
                {
                    foreach (var name in _caseByName.Keys.Where(n => !reported.Contains(n)).ToList()) _caseByName.Remove(name);
                    structure = true;
                }
            }

            CasesKnown = true;
            RecountCases();
            if (structure) CasesReplaced?.Invoke(this);
        }

        /// <summary>A test the list did not have (a theory row reported by the console during a run).</summary>
        public TestCase AddCase(string name)
        {
            var added = new TestCase(name);
            _cases.Add(added);
            _caseByName[name] = added;
            CasesKnown = true;
            return added;
        }

        /// <summary>Raises <see cref="CasesReplaced"/> after <see cref="AddCase"/> calls (once per batch).</summary>
        public void NotifyCasesAdded() => CasesReplaced?.Invoke(this);

        /// <summary>The counts from the cases' outcomes (call after changing outcomes).</summary>
        public void RecountCases()
        {
            if (!CasesKnown) return;
            int passed = 0, failed = 0, skipped = 0, notRun = 0;
            foreach (var c in _cases)
            {
                switch (c.Outcome)
                {
                    case TestOutcome.Passed: passed++; break;
                    case TestOutcome.Failed: failed++; break;
                    case TestOutcome.Skipped: skipped++; break;
                    default: notRun++; break;
                }
            }
            Total = _cases.Count;
            Passed = passed;
            Failed = failed;
            Skipped = skipped;
            NotRunCount = notRun;
        }

        /// <summary>The outcomes before a run, to put back when it ends without running a test (stopped while building, build failed).</summary>
        public List<(TestCase Case, TestOutcome Outcome, double? Duration, string? Message, string? Stack)> CaptureOutcomes() =>
            [.. _cases.Select(c => (c, c.Outcome, c.DurationMs, c.Message, c.StackTrace))];

        public void RestoreOutcomes(List<(TestCase Case, TestOutcome Outcome, double? Duration, string? Message, string? Stack)> snapshot)
        {
            foreach (var (c, outcome, duration, message, stack) in snapshot)
            {
                c.Outcome = outcome;
                c.DurationMs = duration;
                c.Message = message;
                c.StackTrace = stack;
            }
            RecountCases();
        }

        public void ResetOutcomes()
        {
            foreach (var c in _cases) c.Reset();
            RecountCases();
        }

        #endregion

        public bool IsQueued => State == TestRunState.Queued;

        /// <summary>A <c>dotnet test</c> process is running (listing, building or running the tests).</summary>
        public bool IsActive => State is TestRunState.Discovering or TestRunState.Building or TestRunState.Running;

        /// <summary>Queued or active: Run all and Stop see it as taken.</summary>
        public bool IsBusy => IsQueued || IsActive;

        public bool HasPassed => State == TestRunState.Passed;

        public bool HasFailures => State is TestRunState.Failed or TestRunState.BuildFailed || (State == TestRunState.Stopped && Failed > 0);

        public bool IsBuildFailed => State == TestRunState.BuildFailed;

        /// <summary>Some test case is failed: the inspector offers "Run failed".</summary>
        public bool HasFailedCases => CasesKnown && Failed > 0;

        public bool HasErrorText => !string.IsNullOrWhiteSpace(ErrorText);

        // The quick button: Run (green), Cancel (amber, queued), Stop (red, active).
        public bool IsRunAction => !IsBusy;
        public bool IsCancelAction => IsQueued;
        public bool IsStopAction => IsActive;

        public string RunButtonText => IsQueued ? "Cancel" : (IsActive ? "Stop" : "Run tests");

        public string RunButtonTooltip => IsQueued
            ? "Waiting for the job before it. Cancel removes it from the queue"
            : State == TestRunState.Discovering
                ? "Stop listing the tests"
                : (IsActive ? "Stop this test run (the tests that already ran keep their result)" : "Build and run these tests (dotnet test)");

        public string StatusText => State switch
        {
            TestRunState.Queued => IsQueuedForDiscovery ? "Queued to find tests" : "Queued",
            TestRunState.Discovering => "Finding tests",
            TestRunState.Building => "Building",
            TestRunState.Running => "Running",
            TestRunState.Passed => "Passed",
            TestRunState.Failed => "Failed",
            TestRunState.BuildFailed => "Build failed",
            TestRunState.Stopped => "Stopped",
            _ => "Not run"
        };

        /// <summary>
        /// There are counts to show: the test cases are known, or a saved result has them (a run saved before the test cases were
        /// kept: its summary has the numbers, the list comes with the next run or Find tests).
        /// </summary>
        public bool HasCounts => CasesKnown || Total > 0;

        /// <summary>The test count of the card's badge: "689", or a dash while the tests have never been counted.</summary>
        public string TotalText => HasCounts ? Total.ToString() : "–";

        public string TotalTooltip => HasCounts
            ? $"{Total} test case{(Total == 1 ? "" : "s")}"
            : "Not counted yet: Find tests or a run lists the test cases";

        /// <summary>The state line of a card: what is going on, or the result of the last run in counts.</summary>
        public string SummaryText => State switch
        {
            TestRunState.Queued => StatusText,
            TestRunState.Discovering => "Finding tests…",
            TestRunState.Building => "Building…",
            TestRunState.Running => RunningText,
            TestRunState.Passed => Total == 0 ? "No tests found" : CountsText,
            TestRunState.Failed => CountsText,
            TestRunState.BuildFailed => "Build failed",
            TestRunState.Stopped => "Stopped · " + CountsText,
            _ => CasesKnown ? $"{Total} not run yet" : "Not run yet"
        };

        private string RunningText
        {
            get
            {
                var text = RunTarget is int target && target > 0 && RunDone <= target
                    ? $"Running · {RunDone} of {target}{(IsPartialRun ? " selected" : "")}"
                    : $"Running · {RunDone} done";
                return RunFailed > 0 ? $"{text} · {RunFailed} failed" : text;
            }
        }

        partial void OnRunDoneChanged(int value) => OnPropertyChanged(nameof(SummaryText));
        partial void OnRunFailedChanged(int value) => OnPropertyChanged(nameof(SummaryText));
        partial void OnRunTargetChanged(int? value) => OnPropertyChanged(nameof(SummaryText));

        /// <summary>"2 failed · 603 passed · 1 skipped · 5 not run": failures first, zero parts left out (passed is always there).</summary>
        public string CountsText
        {
            get
            {
                var parts = new List<string>(4);
                if (Failed > 0) parts.Add($"{Failed} failed");
                parts.Add($"{Passed} passed");
                if (Skipped > 0) parts.Add($"{Skipped} skipped");
                if (NotRunCount > 0 && CasesKnown) parts.Add($"{NotRunCount} not run");
                return string.Join(" · ", parts);
            }
        }

        // The count tiles of the inspector: a dash while there is no count.
        public string PassedText => HasCounts ? Passed.ToString() : "–";
        public string FailedText => HasCounts ? Failed.ToString() : "–";
        public string SkippedText => HasCounts ? Skipped.ToString() : "–";
        public string NotRunText => HasCounts ? NotRunCount.ToString() : "–";

        /// <summary>The line under the count tiles: "689 tests · last run 5m ago · took 12s".</summary>
        public string LastRunText
        {
            get
            {
                var parts = new List<string>(3) { HasCounts ? $"{Total} test case{(Total == 1 ? "" : "s")}" : "Test cases not listed yet" };
                if (LastRunTime is { } time) parts.Add("last run " + Ago(DateTime.Now - time));
                if (Duration is { } took) parts.Add("took " + Took(took));
                return string.Join(" · ", parts);
            }
        }

        private static string Ago(TimeSpan span) =>
            span.TotalMinutes < 1 ? "just now"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m ago"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours}h ago"
            : $"{(int)span.TotalDays}d ago";

        private static string Took(TimeSpan span) =>
            span.TotalSeconds < 60 ? $"{span.TotalSeconds:F0}s" : $"{(int)span.TotalMinutes}m {span.Seconds}s";

        /// <summary>What the test-case panel says when there is nothing to list.</summary>
        public string CasesEmptyText => State switch
        {
            TestRunState.Discovering => "Listing the test cases…",
            TestRunState.Building => "Building. The test cases appear as they run.",
            TestRunState.Running => "Waiting for the first results…",
            _ when CasesKnown => "This project has no test cases.",
            _ => "The test cases are listed by Find tests (it builds the project) or by the first run."
        };

        /// <summary>The result to save (and to put back when a later job is cancelled).</summary>
        public TestResultSummary ToSummary() => new()
        {
            State = State.ToString(),
            Total = Total,
            Passed = Passed,
            Failed = Failed,
            Skipped = Skipped,
            NotRun = NotRunCount,
            LastRun = LastRunTime,
            DurationSeconds = Duration?.TotalSeconds,
            ErrorText = ErrorText
        };

        /// <summary>
        /// Shows a saved result (null or an unfinished state = never run). The counts come from the test cases when they are
        /// known (they are saved with their outcomes), from the summary otherwise.
        /// </summary>
        public void ApplySummary(TestResultSummary? summary)
        {
            bool finished = summary != null
                && Enum.TryParse<TestRunState>(summary.State, out var saved)
                && saved is TestRunState.Passed or TestRunState.Failed or TestRunState.BuildFailed or TestRunState.Stopped;

            LastRunTime = finished ? summary!.LastRun : null;
            Duration = finished && summary!.DurationSeconds is double seconds ? TimeSpan.FromSeconds(seconds) : null;
            ErrorText = summary?.ErrorText;

            if (CasesKnown)
            {
                RecountCases();
            }
            else
            {
                Total = finished ? summary!.Total : 0;
                Passed = finished ? summary!.Passed : 0;
                Failed = finished ? summary!.Failed : 0;
                Skipped = finished ? summary!.Skipped : 0;
                NotRunCount = finished ? summary!.NotRun : 0;
            }
            State = finished ? Enum.Parse<TestRunState>(summary!.State) : TestRunState.NotRun;
        }

        partial void OnStateChanged(TestRunState value)
        {
            OnPropertyChanged(nameof(IsQueued));
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(HasPassed));
            OnPropertyChanged(nameof(HasFailures));
            OnPropertyChanged(nameof(IsBuildFailed));
            OnPropertyChanged(nameof(IsRunAction));
            OnPropertyChanged(nameof(IsCancelAction));
            OnPropertyChanged(nameof(IsStopAction));
            OnPropertyChanged(nameof(RunButtonText));
            OnPropertyChanged(nameof(RunButtonTooltip));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(CasesEmptyText));
            NotifyCounts();
        }

        partial void OnIsQueuedForDiscoveryChanged(bool value)
        {
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(SummaryText));
        }

        partial void OnCasesKnownChanged(bool value)
        {
            OnPropertyChanged(nameof(CasesEmptyText));
            NotifyCounts();
        }

        partial void OnTotalChanged(int value) => NotifyCounts();
        partial void OnPassedChanged(int value) => NotifyCounts();
        partial void OnFailedChanged(int value) => NotifyCounts();
        partial void OnSkippedChanged(int value) => NotifyCounts();
        partial void OnNotRunCountChanged(int value) => NotifyCounts();

        private void NotifyCounts()
        {
            OnPropertyChanged(nameof(HasCounts));
            OnPropertyChanged(nameof(HasFailedCases));
            OnPropertyChanged(nameof(HasFailures));
            OnPropertyChanged(nameof(SummaryText));
            OnPropertyChanged(nameof(CountsText));
            OnPropertyChanged(nameof(TotalText));
            OnPropertyChanged(nameof(TotalTooltip));
            OnPropertyChanged(nameof(PassedText));
            OnPropertyChanged(nameof(FailedText));
            OnPropertyChanged(nameof(SkippedText));
            OnPropertyChanged(nameof(NotRunText));
            OnPropertyChanged(nameof(LastRunText));
        }
    }
}
