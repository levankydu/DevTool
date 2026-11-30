using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Logging;
using PathwayDevTool.Services.Processes;
using PathwayDevTool.Services.Testing;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    // ----- Tests page: the test projects of the solution, their test cases, their runs (dotnet test) and last results -----

    /// <summary>Build error lines kept for the inspector (the log has all of them).</summary>
    private const int MaxBuildErrorLines = 30;

    /// <summary>How long live results and the activity line are batched before they reach the UI.</summary>
    private static readonly TimeSpan TestProgressInterval = TimeSpan.FromMilliseconds(400);

    /// <summary>Every test project of the loaded solution, A→Z (see <c>TestProjectDetector</c>).</summary>
    public ObservableCollection<TestProject> TestProjects { get; } = [];

    // The last finished run of every test project, by its full path; read once in LoadSettingsAsync, saved after every run.
    private Dictionary<string, TestResultSummary> _testResults = [];

    // Jobs (a run, or Find tests) wait here and go one at a time: two dotnet test at once would build shared projects
    // (Shared.csproj, the Infrastructure projects) at the same time and collide on their output files.
    private readonly List<TestJob> _testQueue = [];
    private bool _testWorkerRunning;

    /// <summary>
    /// A queued job: Find tests of one project, a run of the whole project, a run of selected tests (<paramref name="Selection"/>),
    /// or Find tests of several projects together (<paramref name="Batch"/>, <paramref name="Project"/> null: one build of all of
    /// them, then their tests listed in parallel).
    /// </summary>
    private sealed record TestJob(TestProject? Project, bool Discover, IReadOnlyList<TestCase>? Selection, List<TestProject>? Batch = null);

    /// <summary>The test project shown in the Tests page's inspector; null closes it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedTestProject))]
    private TestProject? selectedTestProject;

    public bool HasSelectedTestProject => SelectedTestProject != null;

    public bool HasTestProjects => TestProjects.Count > 0;

    public int TestProjectsCount => TestProjects.Count;

    public int FailingTestProjectsCount => TestProjects.Count(p => p.HasFailures);

    public bool HasBusyTestProjects => TestProjects.Any(p => p.IsBusy);

    /// <summary>The test projects of the service in the Services page's inspector (its TESTS tile).</summary>
    public IReadOnlyList<TestProject> SelectedServiceTestProjects => SelectedService is { } svc
        ? [.. TestProjects.Where(p => ReferenceEquals(p.Service, svc))]
        : [];

    public bool HasSelectedServiceTests => SelectedServiceTestProjects.Count > 0;

    public string TestsEmptyText => IsLoaded
        ? "No project under src/ references the test SDK (Microsoft.NET.Test.Sdk)."
        : "Load a solution folder to find its test projects.";

    /// <summary>The Tests page's line in the top bar.</summary>
    private string TestsSummaryText
    {
        get
        {
            if (!IsLoaded) return "No solution loaded.";
            var parts = new List<string> { Plural(TestProjects.Count, "test project") };
            int cases = TestProjects.Where(p => p.CasesKnown).Sum(p => p.Total);
            int unknown = TestProjects.Count(p => !p.CasesKnown);
            if (cases > 0) parts.Add($"{cases:N0} test cases" + (unknown > 0 ? $" ({Plural(unknown, "project")} not counted yet)" : ""));
            int busy = TestProjects.Count(p => p.IsBusy);
            int failing = FailingTestProjectsCount;
            if (busy > 0) parts.Add($"{busy} running or queued");
            if (failing > 0) parts.Add($"{failing} failing");
            if (cases == 0 && TestProjects.Count > 0) parts.Add("Find tests counts the test cases");
            return string.Join(" · ", parts);
        }
    }

    #region Detection and saved results

    /// <summary>
    /// Shows freshly detected test projects (their saved test cases already loaded by LoadServicesAsync) with their saved
    /// results.
    /// </summary>
    private void ShowTestProjects(IEnumerable<TestProject> projects)
    {
        ClearTestProjects();
        foreach (var project in projects)
        {
            if (_testResults.TryGetValue(project.Key, out var saved)) project.ApplySummary(saved);
            project.PropertyChanged += TestProject_PropertyChanged;
            TestProjects.Add(project);
        }
        NotifyTestStateChanged();
        OnPropertyChanged(nameof(SelectedServiceTestProjects));
        OnPropertyChanged(nameof(HasSelectedServiceTests));
    }

    /// <summary>Stops every test job and empties the page (unload, before a new detection).</summary>
    private void ClearTestProjects()
    {
        StopAllTestRuns();
        SelectedTestProject = null;
        foreach (var project in TestProjects) project.PropertyChanged -= TestProject_PropertyChanged;
        TestProjects.Clear();
        _expandedTestNodes.Clear();
        NotifyTestStateChanged();
        OnPropertyChanged(nameof(SelectedServiceTestProjects));
        OnPropertyChanged(nameof(HasSelectedServiceTests));
    }

    private void TestProject_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TestProject.State) or nameof(TestProject.CasesKnown)) NotifyTestStateChanged();
        else if (e.PropertyName == nameof(TestProject.Total)) OnPropertyChanged(nameof(PageSummaryText));
    }

    private void NotifyTestStateChanged()
    {
        OnPropertyChanged(nameof(HasTestProjects));
        OnPropertyChanged(nameof(TestProjectsCount));
        OnPropertyChanged(nameof(FailingTestProjectsCount));
        OnPropertyChanged(nameof(HasBusyTestProjects));
        OnPropertyChanged(nameof(TestsEmptyText));
        OnPropertyChanged(nameof(PageSummaryText));
        UpdateStatusBar();
        RunAllTestsCommand.NotifyCanExecuteChanged();
        DiscoverAllTestsCommand.NotifyCanExecuteChanged();
        StopAllTestsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Saves the project's result and its test cases.</summary>
    private void SaveTestResult(TestProject project)
    {
        _testResults[project.Key] = project.ToSummary();
        _ = _settings.SaveTestResultsAsync(_testResults);
        if (project.CasesKnown) _ = TestCaseStore.SaveAsync(project.Key, project.Name, project.Cases);
    }

    #endregion

    #region Inspector: selection, the test-case tree and its filter

    /// <summary>The rows of the inspector's test-case list (namespaces, classes, tests), see <see cref="TestCaseTree"/>.</summary>
    [ObservableProperty]
    private ObservableCollection<object> testTreeRows = [];

    /// <summary>Which test cases the inspector lists.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTestFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsTestFilterFailed))]
    [NotifyPropertyChangedFor(nameof(IsTestFilterNotRun))]
    [NotifyPropertyChangedFor(nameof(IsTestFilterPassed))]
    [NotifyPropertyChangedFor(nameof(IsTestFilterSkipped))]
    private TestCaseFilter testCaseFilter;

    public bool IsTestFilterAll => TestCaseFilter == TestCaseFilter.All;
    public bool IsTestFilterFailed => TestCaseFilter == TestCaseFilter.Failed;
    public bool IsTestFilterNotRun => TestCaseFilter == TestCaseFilter.NotRun;
    public bool IsTestFilterPassed => TestCaseFilter == TestCaseFilter.Passed;
    public bool IsTestFilterSkipped => TestCaseFilter == TestCaseFilter.Skipped;

    /// <summary>The inspector lists test cases (the project has some, matching the filter or not).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoTestTreeRows))]
    private bool hasTestTreeRows;

    public bool HasNoTestTreeRows => !HasTestTreeRows;

    private TestCaseTree? _testTree;

    // The open namespace / class nodes of each project, by project key, so a rebuild (a run replaces every test case) and a
    // return to the project keep them.
    private readonly Dictionary<string, HashSet<string>> _expandedTestNodes = [];

    /// <summary>Shows a test project in the inspector (a click on its card or row).</summary>
    [RelayCommand]
    private void SelectTestProject(TestProject? project)
    {
        if (project != null && TestProjects.Contains(project))
            SelectedTestProject = project;
    }

    /// <summary>Closes the Tests page's inspector (its ✕ button, Esc).</summary>
    [RelayCommand]
    private void ClearSelectedTestProject() => SelectedTestProject = null;

    partial void OnSelectedTestProjectChanged(TestProject? oldValue, TestProject? newValue)
    {
        if (oldValue != null)
        {
            oldValue.IsSelected = false;
            oldValue.CasesReplaced -= SelectedTestProject_CasesReplaced;
        }
        if (newValue != null)
        {
            newValue.IsSelected = true;
            newValue.CasesReplaced += SelectedTestProject_CasesReplaced;
        }

        // Each project opens on All, with nothing selected; with failures, the nodes holding them open the first time it is shown.
        ClearTestSelectionState();
        TestCaseFilter = TestCaseFilter.All;
        RebuildTestTree(expandFailuresIfNew: true);
        NotifyTestSelection();
    }

    private void SelectedTestProject_CasesReplaced(TestProject project)
    {
        if (ReferenceEquals(project, SelectedTestProject)) RebuildTestTree(expandFailuresIfNew: false);
    }

    private void RebuildTestTree(bool expandFailuresIfNew)
    {
        var project = SelectedTestProject;
        if (project == null)
        {
            _testTree = null;
            TestTreeRows = [];
            HasTestTreeRows = false;
            return;
        }

        bool isNew = !_expandedTestNodes.TryGetValue(project.Key, out var expanded);
        if (isNew) _expandedTestNodes[project.Key] = expanded = [];

        _testTree = new TestCaseTree(project.Cases, expanded!);
        // The first look at a project, or a rebuild while nothing is open (its first run just ended): the failures are shown.
        if ((isNew && expandFailuresIfNew) || expanded!.Count == 0) _testTree.ExpandFailures();
        TestTreeRows = _testTree.Flatten(TestCaseFilter);
        HasTestTreeRows = project.Cases.Count > 0;
        RestoreTestSelection(project);
    }

    [RelayCommand]
    private void SetTestCaseFilter(string? filter)
    {
        if (!Enum.TryParse<TestCaseFilter>(filter, out var value) || value == TestCaseFilter) return;
        TestCaseFilter = value;
        if (_testTree != null) TestTreeRows = _testTree.Flatten(value);
        // A selected node covers the tests that match the filter: the count changes with it.
        NotifyTestSelection();
    }

    /// <summary>Opens or closes a namespace or class row of the inspector's list.</summary>
    [RelayCommand]
    private void ToggleTestNode(TestTreeNode? node)
    {
        if (node != null) _testTree?.Toggle(node, TestTreeRows, TestCaseFilter);
    }

    #region Selection: which tests Run selected runs

    // The selected tests, and the keys of the selected namespace / class nodes (nodes are rebuilt with the tree, their keys stay).
    private readonly HashSet<TestCase> _selectedTestCases = [];
    private readonly HashSet<string> _selectedTestNodeKeys = [];
    private object? _testSelectionAnchor;

    public bool HasTestSelection => _selectedTestCases.Count > 0 || _selectedTestNodeKeys.Count > 0;

    /// <summary>"Run selected (12)": the tests the selection covers (a node covers its tests that match the filter).</summary>
    public string RunSelectedText => $"Run selected ({SelectedTestCases().Count})";

    /// <summary>
    /// A click on a row of the test-case list (from the page's code-behind, which reads the modifier keys): selects only that row;
    /// with <paramref name="toggle"/> (Ctrl) adds or removes it; with <paramref name="range"/> (Shift) selects the rows from the
    /// last clicked one to it. A plain click on a failed or skipped test also opens or closes its message; a double click on a
    /// namespace or class opens or closes it.
    /// </summary>
    public void SelectTestRow(object? row, bool toggle, bool range, int clickCount)
    {
        if (row == null) return;
        if (row is TestTreeNode node && clickCount >= 2)
        {
            ToggleTestNode(node);
            return;
        }

        if (range && _testSelectionAnchor != null)
        {
            int from = TestTreeRows.IndexOf(_testSelectionAnchor), to = TestTreeRows.IndexOf(row);
            if (from < 0) from = to;
            if (!toggle) ClearTestSelectionState();
            for (int i = Math.Min(from, to); i <= Math.Max(from, to); i++) SetTestRowSelected(TestTreeRows[i], true);
        }
        else if (toggle)
        {
            SetTestRowSelected(row, !IsTestRowSelected(row));
            _testSelectionAnchor = row;
        }
        else
        {
            ClearTestSelectionState();
            SetTestRowSelected(row, true);
            _testSelectionAnchor = row;
            if (row is TestCase { HasDetails: true } test && clickCount == 1) test.IsDetailsOpen = !test.IsDetailsOpen;
        }
        NotifyTestSelection();
    }

    [RelayCommand]
    private void ClearTestSelection()
    {
        ClearTestSelectionState();
        NotifyTestSelection();
    }

    /// <summary>Runs the selected tests of the inspector's project (one job in the queue, with a --filter).</summary>
    [RelayCommand]
    private void RunSelectedTests()
    {
        if (SelectedTestProject is not { } project) return;
        var tests = SelectedTestCases();
        if (tests.Count > 0) EnqueueTests([project], discover: false, tests);
    }

    /// <summary>Runs the failed tests of the inspector's project.</summary>
    [RelayCommand]
    private void RunFailedTests()
    {
        if (SelectedTestProject is not { } project) return;
        var tests = project.Cases.Where(c => c.IsFailed).ToList();
        if (tests.Count > 0) EnqueueTests([project], discover: false, tests);
    }

    /// <summary>The ▶ of a row: runs that test, or the tests of that namespace / class (that match the filter).</summary>
    [RelayCommand]
    private void RunTestRow(object? row)
    {
        if (SelectedTestProject is not { } project || row == null) return;
        var tests = CasesOfRow(row);
        if (tests.Count > 0) EnqueueTests([project], discover: false, tests);
    }

    private List<TestCase> CasesOfRow(object row) => row switch
    {
        TestCase test => [test],
        TestTreeNode node => [.. node.AllCases.Where(c => TestCaseTree.Matches(c, TestCaseFilter))],
        _ => []
    };

    /// <summary>The tests the selection covers, in the project's order.</summary>
    private List<TestCase> SelectedTestCases()
    {
        if (SelectedTestProject is not { } project) return [];
        var covered = new HashSet<TestCase>(_selectedTestCases);
        if (_testTree != null)
        {
            foreach (var node in _testTree.Nodes.Where(n => _selectedTestNodeKeys.Contains(n.Key)))
                covered.UnionWith(CasesOfRow(node));
        }
        return [.. project.Cases.Where(covered.Contains)];
    }

    private bool IsTestRowSelected(object row) => row switch
    {
        TestCase test => _selectedTestCases.Contains(test),
        TestTreeNode node => _selectedTestNodeKeys.Contains(node.Key),
        _ => false
    };

    private void SetTestRowSelected(object row, bool selected)
    {
        switch (row)
        {
            case TestCase test:
                if (selected) _selectedTestCases.Add(test); else _selectedTestCases.Remove(test);
                test.IsSelected = selected;
                break;
            case TestTreeNode node:
                if (selected) _selectedTestNodeKeys.Add(node.Key); else _selectedTestNodeKeys.Remove(node.Key);
                node.IsSelected = selected;
                break;
        }
    }

    private void ClearTestSelectionState()
    {
        foreach (var test in _selectedTestCases) test.IsSelected = false;
        _selectedTestCases.Clear();
        if (_testTree != null)
        {
            foreach (var node in _testTree.Nodes) node.IsSelected = false;
        }
        _selectedTestNodeKeys.Clear();
        _testSelectionAnchor = null;
    }

    /// <summary>After a rebuild: the selected nodes get their look back, and tests that left the list leave the selection.</summary>
    private void RestoreTestSelection(TestProject project)
    {
        foreach (var test in _selectedTestCases.Where(t => !ReferenceEquals(project.FindCase(t.Name), t)).ToList())
        {
            test.IsSelected = false;
            _selectedTestCases.Remove(test);
        }
        if (_testTree != null)
        {
            foreach (var node in _testTree.Nodes) node.IsSelected = _selectedTestNodeKeys.Contains(node.Key);
        }
        NotifyTestSelection();
    }

    private void NotifyTestSelection()
    {
        OnPropertyChanged(nameof(HasTestSelection));
        OnPropertyChanged(nameof(RunSelectedText));
    }

    #endregion

    /// <summary>From the TESTS tile of the Services inspector: the Tests page with that project open.</summary>
    [RelayCommand]
    private void ShowTestProject(TestProject? project)
    {
        if (project == null || !TestProjects.Contains(project)) return;
        SelectedTabIndex = 1;
        SelectedTestProject = project;
    }

    /// <summary>From the Tests inspector: the Services page with the service under test open.</summary>
    [RelayCommand]
    private void ShowServiceOfTests(TestProject? project)
    {
        if (project?.Service is not { } service || !Services.Contains(service)) return;
        SelectedTabIndex = 0;
        SelectedService = service;
    }

    [RelayCommand]
    private Task OpenTestLog(TestProject? project)
        => project == null
            ? Task.CompletedTask
            : OpenLogAsync(
                $"{project.Name} tests ({(project.IsActive ? "current run" : "last run")})",
                LogFiles.PathForTests(project.FileStem));

    #endregion

    #region Queue: Run / Find tests / Cancel / Stop

    /// <summary>The quick button of a test project: Run (queues it), Cancel (leaves the queue) or Stop (ends the job).</summary>
    [RelayCommand]
    private void ToggleTests(TestProject? project)
    {
        if (project == null) return;
        if (project.IsQueued) CancelQueuedTests(project);
        else if (project.IsActive) project.Cancellation?.Cancel();
        else EnqueueTests([project], discover: false);
    }

    /// <summary>Lists the test cases of one project (builds it, runs nothing).</summary>
    [RelayCommand]
    private void DiscoverTests(TestProject? project)
    {
        if (project != null) EnqueueTests([project], discover: true);
    }

    /// <summary>Runs every test project that is not already queued or running, one after the other, in the page's order.</summary>
    [RelayCommand(CanExecute = nameof(CanQueueTests))]
    private void RunAllTests() => EnqueueTests(TestProjects, discover: false);

    /// <summary>
    /// Lists the test cases of every idle test project: one build of all of them (MSBuild builds the shared projects once, in
    /// parallel), then <c>dotnet test --no-build --list-tests</c> of several at a time. See <see cref="DiscoverTestProjectsTogetherAsync"/>.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanQueueTests))]
    private void DiscoverAllTests()
    {
        var batch = new List<TestProject>();
        foreach (var project in TestProjects.ToList())
        {
            if (project.IsBusy) continue;
            project.ResultBeforeRun = project.ToSummary();
            project.IsQueuedForDiscovery = true;
            project.State = TestRunState.Queued;
            batch.Add(project);
        }
        if (batch.Count == 0) return;
        _testQueue.Add(new TestJob(null, true, null, batch));
        _ = RunTestQueueAsync();
    }

    private bool CanQueueTests() => TestProjects.Any(p => !p.IsBusy);

    /// <summary>Clears the results of one test project (the inspector's broom): see <see cref="ClearTestResult"/>.</summary>
    [RelayCommand]
    private void ClearTestResults(TestProject? project)
    {
        if (project != null) ClearTestResult(project);
    }

    /// <summary>Clears the results of every test project that is not queued or running, after a confirmation.</summary>
    [RelayCommand]
    private async Task ClearAllTestResults()
    {
        var projects = TestProjects.Where(p => !p.IsBusy && (p.State != TestRunState.NotRun || p.Cases.Any(c => !c.IsNotRun))).ToList();
        if (projects.Count == 0)
        {
            await _dialog.ShowMessageAsync("There are no test results to clear.", "Clear test results");
            return;
        }

        var confirmed = await _dialog.ConfirmAsync(
            $"Clear the results of {Plural(projects.Count, "test project")}?\n\n"
            + "Every test case goes back to “not run” and the last run, its duration and its errors are forgotten. "
            + "The list of test cases and the logs are kept.",
            "Clear test results");
        if (!confirmed) return;

        foreach (var project in projects) ClearTestResult(project);
    }

    /// <summary>
    /// Forgets a project's results: every test case goes back to NotRun (the list itself stays, so the count stays on the card),
    /// the state, last run, duration and error text are reset, its entry leaves <c>test-results.json</c> and its TRX folder is
    /// deleted. The log is kept: it is append-only (a terminal may be following it). Not while the project is queued or running.
    /// </summary>
    private void ClearTestResult(TestProject project)
    {
        if (project.IsBusy) return;

        foreach (var test in project.Cases) test.Reset();
        project.ApplySummary(null);
        _testResults.Remove(project.Key);
        _ = _settings.SaveTestResultsAsync(_testResults);
        if (project.CasesKnown) _ = TestCaseStore.SaveAsync(project.Key, project.Name, project.Cases);

        var results = DotnetTest.ResultsDirectoryFor(project.FileStem);
        _ = Task.Run(() =>
        {
            try { if (Directory.Exists(results)) Directory.Delete(results, recursive: true); }
            catch (Exception ex) { Debug.WriteLine($"[Tests] Cannot delete {results}: {ex.Message}"); }
        });

        if (ReferenceEquals(project, SelectedTestProject) && _testTree != null)
        {
            // Outcomes changed: a filter (Failed, Passed, …) shows other rows now.
            TestTreeRows = _testTree.Flatten(TestCaseFilter);
            NotifyTestSelection();
        }
    }

    /// <summary>Empties the queue and stops the job in progress.</summary>
    [RelayCommand(CanExecute = nameof(HasBusyTestProjects))]
    private void StopAllTests() => StopAllTestRuns();

    private void StopAllTestRuns()
    {
        foreach (var project in _testQueue.SelectMany(job => job.Batch ?? (job.Project is { } p ? [p] : [])).ToList())
            CancelQueuedTests(project);
        foreach (var project in TestProjects.Where(p => p.IsActive).ToList()) project.Cancellation?.Cancel();
    }

    private void EnqueueTests(IEnumerable<TestProject> projects, bool discover, IReadOnlyList<TestCase>? selection = null)
    {
        foreach (var project in projects.ToList())
        {
            if (project.IsBusy) continue;
            // Put back when the job is cancelled, and after Find tests (which changes no result).
            project.ResultBeforeRun = project.ToSummary();
            project.IsQueuedForDiscovery = discover;
            project.State = TestRunState.Queued;
            _testQueue.Add(new TestJob(project, discover, selection));
        }
        _ = RunTestQueueAsync();
    }

    private void CancelQueuedTests(TestProject project)
    {
        _testQueue.RemoveAll(job => ReferenceEquals(job.Project, project));
        foreach (var job in _testQueue) job.Batch?.Remove(project);
        _testQueue.RemoveAll(job => job.Batch is { Count: 0 });
        if (!project.IsQueued) return;
        project.IsQueuedForDiscovery = false;
        project.ApplySummary(project.ResultBeforeRun);
        project.ResultBeforeRun = null;
    }

    /// <summary>The one worker: takes the queue in order and runs one job at a time. Runs on the UI thread.</summary>
    private async Task RunTestQueueAsync()
    {
        if (_testWorkerRunning) return;
        _testWorkerRunning = true;
        try
        {
            while (_testQueue.Count > 0)
            {
                var job = _testQueue[0];
                _testQueue.RemoveAt(0);
                if (job.Batch != null)
                {
                    var batch = job.Batch.Where(p => p.IsQueued && TestProjects.Contains(p)).ToList();
                    if (batch.Count > 0) await DiscoverTestProjectsTogetherAsync(batch);
                    continue;
                }
                if (job.Project is not { } project || !project.IsQueued || !TestProjects.Contains(project)) continue;
                project.IsQueuedForDiscovery = false;
                if (job.Discover) await DiscoverTestProjectAsync(project);
                else await RunTestProjectAsync(project, job.Selection);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Tests] Queue stopped: {ex.Message}");
        }
        finally
        {
            _testWorkerRunning = false;
        }
    }

    #endregion

    #region A job: one dotnet test process

    /// <summary>What a job's output callbacks (thread pool) collect for the UI thread.</summary>
    private sealed class TestRunProgress
    {
        public readonly ConcurrentQueue<(TestOutcome Outcome, string Name)> Results = new();
        public readonly List<string> BuildErrors = [];
        public readonly List<string> ListedTests = [];
        public volatile bool TestsStarted;
        public volatile bool FileLocked;
        public volatile bool InTestList;
        public volatile bool NoTestMatched;
        public volatile bool BuildDone;
        public volatile string? LastLine;
        public int ResultCount;
        public int UpdateScheduled;

        /// <summary>Makes the names of this run's results unique (UI thread only).</summary>
        public readonly TestNames Names = new();
    }

    /// <summary>
    /// Starts <paramref name="startInfo"/> through <c>ProcessJob</c>, writes every line to <paramref name="log"/> and hands it to
    /// <paramref name="onLine"/>, and waits for the end (and for the last line). Returns the exit code; throws
    /// <see cref="OperationCanceledException"/> when <paramref name="cancel"/> fires (the process tree is killed).
    /// </summary>
    private async Task<int> RunDotnetTestAsync(ProcessStartInfo startInfo, RunLogWriter log, Action<string, bool> onLine, CancellationToken cancel)
    {
        // Through ProcessJob like the services: closing the tool must not leave a test run (or its test host) behind.
        using var process = ProcessJob.Start(startInfo)
            ?? throw new InvalidOperationException("dotnet test could not be started.");
        // Measured by the monitor tick for the Tests page's counter in the status bar, until the process ends.
        int processId = process.Id;
        _testProcessIds.TryAdd(processId, 0);
        try
        {
            using var stop = cancel.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) { Debug.WriteLine($"[Tests] Kill failed: {ex.Message}"); }
            });

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not { } line) return;
                log.WriteLine(line);
                onLine(line, true);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not { } line) return;
                log.WriteLine(line);
                onLine(line, false);
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Also waits for the end of the redirected output, so every line is in the log and in the results.
            await process.WaitForExitAsync(cancel);
            return process.ExitCode;
        }
        finally
        {
            _testProcessIds.TryRemove(processId, out _);
        }
    }

    /// <summary>The <c>dotnet</c> start info of a job, with the <c>DOTNET_ROOT</c> a fallback install needs.</summary>
    private static ProcessStartInfo PrepareTestStartInfo(Func<string, ProcessStartInfo> create)
    {
        var dotnet = DotnetHost.Resolve() ?? throw new InvalidOperationException(DotnetHost.NotFoundMessage);
        var startInfo = create(dotnet.Path);
        if (DotnetHost.RootFor(dotnet) is { } dotnetRoot)
            startInfo.EnvironmentVariables["DOTNET_ROOT"] = dotnetRoot;
        return startInfo;
    }

    private static void TrackBuildLine(TestRunProgress progress, string line)
    {
        if (DotnetTest.Classify(line) == DotnetTest.LineKind.BuildError)
        {
            lock (progress.BuildErrors)
            {
                if (progress.BuildErrors.Count < MaxBuildErrorLines * 4) progress.BuildErrors.Add(line);
            }
        }
        if (DotnetTest.IsFileLockError(line)) progress.FileLocked = true;
        if (!string.IsNullOrWhiteSpace(line)) progress.LastLine = line;
    }

    private List<string> BuildErrorLines(TestRunProgress progress)
    {
        lock (progress.BuildErrors)
        {
            return [.. progress.BuildErrors
                .Select(l => DotnetTest.ShortenErrorLine(l, SolutionPath))
                .Distinct()
                .Take(MaxBuildErrorLines)];
        }
    }

    /// <summary>A hint for MSB3021 / MSB3027 (a file of the build output in use): typically the service under test is running.</summary>
    private static string? FileLockHint(TestProject project, TestRunProgress progress) =>
        !progress.FileLocked ? null
        : project.Service is { IsRunning: true } service
            ? $"A file of the build output is in use (MSB3021 / MSB3027): {service.Name} is running and locks its bin folder. Stop it and try again."
            : "A file of the build output is in use (MSB3021 / MSB3027): a running service or another build holds it. Stop it and try again.";

    private static string? JoinText(params string?[] parts)
    {
        var text = string.Join("\n\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        return text.Length == 0 ? null : text;
    }

    #endregion

    #region Run

    /// <summary>
    /// One <c>dotnet test</c> run of <paramref name="project"/>, of all its tests or of <paramref name="selection"/> (with a
    /// <c>--filter</c>, see <see cref="DotnetTest.BuildFilter"/>). The tests it is for go back to "not run" (the others keep
    /// their result), the build runs ("Building" until "Test run for …"), then each test turns passed / failed / skipped as the
    /// console reports it ("Running · 3 of 10"), and at the end the run's TRX results are merged into the list (they know every
    /// test's class, method and failure; a run of the whole project also drops the tests it did not report). A run stopped after
    /// some tests ran keeps them ("Stopped": the rest stay not run); one that ran no test (stopped while building, build failed,
    /// a filter that matched nothing) puts the previous outcomes back. Everything it prints goes to the project's log.
    /// </summary>
    private async Task RunTestProjectAsync(TestProject project, IReadOnlyList<TestCase>? selection = null)
    {
        var previous = project.ResultBeforeRun;
        project.ResultBeforeRun = null;

        // The selected tests that are still in the list (a run before this one may have dropped some).
        var targets = selection?.Where(c => ReferenceEquals(project.FindCase(c.Name), c)).ToList();
        if (selection != null && (targets == null || targets.Count == 0))
        {
            project.ApplySummary(previous);
            return;
        }
        var filter = targets != null ? DotnetTest.BuildFilter(targets, project.Cases) : null;
        bool partial = filter != null;
        var snapshot = project.CaptureOutcomes();

        var cts = new CancellationTokenSource();
        project.Cancellation = cts;
        project.ErrorText = null;
        project.Activity = "Starting dotnet test…";
        if (partial)
        {
            foreach (var test in targets!) test.Reset();
            project.RecountCases();
        }
        else
        {
            project.ResetOutcomes();
        }
        project.IsPartialRun = partial;
        project.RunTarget = partial ? targets!.Count : (project.CasesKnown ? project.Total : null);
        project.RunDone = 0;
        project.RunFailed = 0;
        project.State = TestRunState.Building;

        var progress = new TestRunProgress();
        var resultsDirectory = DotnetTest.ResultsDirectoryFor(project.FileStem);
        var title = partial ? $"{project.Name} tests ({targets!.Count} selected)" : $"{project.Name} tests";
        using var log = LogFiles.Open(LogFiles.PathForTests(project.FileStem), title, autoFlush: true);
        void Stamp(string text) => log.WriteLine($"[{DateTime.Now:HH:mm:ss}] {text}");
        if (partial) Stamp($"Filter: {(filter!.Length > 800 ? filter[..800] + "…" : filter)}");
        else if (targets != null) Stamp("The selection is too long for a filter: running every test of the project");

        var stopwatch = Stopwatch.StartNew();
        // TRX files older than this belong to an earlier run (file times are coarse on some file systems: 2 s of slack).
        var notBeforeUtc = DateTime.UtcNow.AddSeconds(-2);
        bool cancelled = false;
        int? exitCode = null;
        string? launchError = null;

        try
        {
            var startInfo = PrepareTestStartInfo(dotnet => DotnetTest.CreateStartInfo(dotnet, project.ProjectPath, resultsDirectory, filter));
            await Task.Run(() => DotnetTest.PrepareResultsDirectory(resultsDirectory), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            Stamp($"dotnet test {project.RelativeProjectPath}");

            exitCode = await RunDotnetTestAsync(startInfo, log, (line, _) =>
            {
                if (DotnetTest.TryParseResultLine(line, out var outcome, out var name))
                {
                    progress.Results.Enqueue((outcome, name));
                    Interlocked.Increment(ref progress.ResultCount);
                }
                else if (DotnetTest.Classify(line) == DotnetTest.LineKind.TestRunStarted)
                {
                    progress.TestsStarted = true;
                }
                else if (line.Contains(DotnetTest.NoTestMatchesLine, StringComparison.Ordinal))
                {
                    progress.NoTestMatched = true;
                }
                TrackBuildLine(progress, line);
                ScheduleTestProgress(project, cts, progress);
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            launchError = ex.Message;
        }

        stopwatch.Stop();
        // The results the last batch did not take yet.
        ApplyLiveResults(project, progress);

        bool anyResult = Volatile.Read(ref progress.ResultCount) > 0;
        bool ran = true;
        if (cancelled && !anyResult)
        {
            Stamp("[Test run stopped by user before any test ran]");
            project.RestoreOutcomes(snapshot);
            project.ApplySummary(previous);
            ran = false;
        }
        else if (cancelled)
        {
            Stamp("[Test run stopped by user]");
            project.State = TestRunState.Stopped;
        }
        else
        {
            TrxSummary? results = null;
            if (launchError == null)
            {
                try { results = await Task.Run(() => TrxReader.ReadAll(resultsDirectory, notBeforeUtc)); }
                catch (Exception ex) { launchError = $"Could not read the test results: {ex.Message}"; }
            }
            ran = ApplyRunResult(project, progress, results, exitCode, launchError, snapshot, partial, previous);
            if (!ran) Stamp("[No test matched the selection]");
        }

        if (ran)
        {
            project.Duration = stopwatch.Elapsed;
            project.LastRunTime = DateTime.Now;
            Stamp($"[Result] {project.StatusText}: {(project.CasesKnown ? project.CountsText : "no test ran")} "
                  + $"({stopwatch.Elapsed.TotalSeconds:F1} s, exit code {exitCode?.ToString() ?? "–"})");
            SaveTestResult(project);
        }

        project.Activity = null;
        project.IsPartialRun = false;
        project.RunTarget = null;
        project.RunDone = 0;
        project.RunFailed = 0;
        if (ReferenceEquals(project.Cancellation, cts)) project.Cancellation = null;
        cts.Dispose();
        if (ReferenceEquals(project, SelectedTestProject)) NotifyTestSelection();
    }

    /// <summary>Applies the live results and the activity line at most every 400 ms (a fast suite prints thousands of lines a second).</summary>
    private void ScheduleTestProgress(TestProject project, CancellationTokenSource run, TestRunProgress progress)
    {
        if (Interlocked.Exchange(ref progress.UpdateScheduled, 1) != 0) return;

        _ = Task.Delay(TestProgressInterval).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref progress.UpdateScheduled, 0);
            // A late update of a job that already ended (or of an older one) must not touch the result.
            if (!ReferenceEquals(project.Cancellation, run) || !project.IsActive) return;

            if (progress.TestsStarted && project.State == TestRunState.Building)
                project.State = TestRunState.Running;
            if (progress.LastLine is { } line)
                project.Activity = line.Trim() is { Length: > 200 } text ? text[..200] + "…" : line.Trim();
            ApplyLiveResults(project, progress);
        }), TaskScheduler.Default);
    }

    /// <summary>Marks the tests the console reported since the last batch (UI thread). A name the list did not have is added.</summary>
    private void ApplyLiveResults(TestProject project, TestRunProgress progress)
    {
        bool added = false, any = false;
        int done = 0, failed = 0;
        while (progress.Results.TryDequeue(out var result))
        {
            any = true;
            done++;
            if (result.Outcome == TestOutcome.Failed) failed++;
            var name = progress.Names.Unique(result.Name);
            var test = project.FindCase(name);
            if (test == null)
            {
                test = project.AddCase(name);
                added = true;
            }
            test.Outcome = result.Outcome;
        }
        if (!any) return;

        project.RunDone += done;
        project.RunFailed += failed;
        project.RecountCases();
        if (added) project.NotifyCasesAdded();
        else if (ReferenceEquals(project, SelectedTestProject)) _testTree?.RefreshCounts(TestCaseFilter);
        if (ReferenceEquals(project, SelectedTestProject)) NotifyTestSelection();
    }

    /// <summary>
    /// The result of a run that ended by itself. No TRX file and a non-zero exit code = the build failed (its error lines are
    /// shown, the previous outcomes come back); no TRX and exit code 0 = no test (the whole project) or a filter that matched
    /// nothing (a selection: everything is put back, and false is returned: nothing ran). Otherwise the TRX results are merged
    /// into the test cases, and a run that failed without a failed test (a crashed test host, a framework that did not build)
    /// says why. The state is Failed while any test of the project is failed, after a run of some tests too.
    /// </summary>
    private bool ApplyRunResult(TestProject project, TestRunProgress progress, TrxSummary? results, int? exitCode, string? launchError,
        List<(TestCase Case, TestOutcome Outcome, double? Duration, string? Message, string? Stack)> snapshot,
        bool partial, TestResultSummary? previous)
    {
        var errors = BuildErrorLines(progress);
        var lockHint = FileLockHint(project, progress);
        bool anyResult = Volatile.Read(ref progress.ResultCount) > 0;

        if (launchError != null || (results == null && exitCode != 0))
        {
            if (!anyResult) project.RestoreOutcomes(snapshot);
            project.ErrorText = launchError ?? JoinText(
                errors.Count > 0
                    ? string.Join('\n', errors)
                    : $"dotnet test exited with code {exitCode?.ToString() ?? "?"} before any test ran. Open the log for its output.",
                lockHint);
            project.State = TestRunState.BuildFailed;
            return true;
        }

        if (partial && (results == null || results.Results.Count == 0))
        {
            project.RestoreOutcomes(snapshot);
            project.ApplySummary(previous);
            project.ErrorText = progress.NoTestMatched
                ? "No test matched the selection (dotnet test --filter). Find tests or a run of the whole project refreshes the list."
                : "The selected tests did not run. Open the log for its output.";
            return false;
        }

        if (results == null)
        {
            project.SetCases([]);   // exit code 0 and nothing ran: "No tests found"
            project.ErrorText = null;
            project.State = TestRunState.Passed;
            return true;
        }

        project.MergeResults(results.Results.Select(r => new TestCase(r.Name, r.ClassName, r.MethodName)
        {
            Outcome = r.Outcome,
            DurationMs = r.DurationMs,
            Message = r.Message,
            StackTrace = r.StackTrace
        }), removeMissing: !partial);

        bool otherProblem = results.RunError != null || (exitCode != 0 && results.Failed == 0);
        project.ErrorText = otherProblem
            ? JoinText(results.RunError ?? (errors.Count > 0
                    ? string.Join('\n', errors)
                    : $"dotnet test exited with code {exitCode?.ToString() ?? "?"}. Open the log for its output."),
                lockHint)
            : null;
        project.State = project.Failed > 0 || otherProblem ? TestRunState.Failed : TestRunState.Passed;
        return true;
    }

    #endregion

    #region Find tests

    /// <summary>
    /// <c>dotnet test --list-tests</c> of <paramref name="project"/>: builds it and lists its test cases without running them.
    /// The list is merged with the known cases (their last outcome stays; new tests are "not run"; tests that are gone are
    /// dropped), the project's result is put back as it was, and the cases are saved. A failure (build error) keeps the old
    /// list and shows the errors in the inspector.
    /// </summary>
    private async Task DiscoverTestProjectAsync(TestProject project)
    {
        var previous = project.ResultBeforeRun;
        project.ResultBeforeRun = null;

        var cts = new CancellationTokenSource();
        project.Cancellation = cts;
        project.Activity = "Starting dotnet test --list-tests…";
        project.State = TestRunState.Discovering;

        var progress = new TestRunProgress();
        using var log = LogFiles.Open(LogFiles.PathForTests(project.FileStem), $"{project.Name} find tests", autoFlush: true);
        void Stamp(string text) => log.WriteLine($"[{DateTime.Now:HH:mm:ss}] {text}");

        bool cancelled = false;
        int? exitCode = null;
        string? launchError = null;
        try
        {
            var startInfo = PrepareTestStartInfo(dotnet => DotnetTest.CreateListStartInfo(dotnet, project.ProjectPath));
            Stamp($"dotnet test {project.RelativeProjectPath} --list-tests");
            exitCode = await RunDotnetTestAsync(startInfo, log, (line, isOutput) =>
            {
                if (TrackListedTest(progress, line, isOutput)) return;
                TrackBuildLine(progress, line);
                ScheduleDiscoveryProgress(project, cts, progress);
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            launchError = ex.Message;
        }

        // Find tests changes the list, never the result: the state, times and error text are put back first.
        project.ApplySummary(previous);

        if (cancelled)
        {
            Stamp("[Find tests stopped by user]");
        }
        else if (launchError != null || exitCode != 0)
        {
            var errors = BuildErrorLines(progress);
            project.ErrorText = JoinText(
                "Find tests failed: the test cases could not be listed.",
                launchError ?? (errors.Count > 0 ? string.Join('\n', errors) : $"dotnet test exited with code {exitCode}. Open the log for its output."),
                FileLockHint(project, progress));
            Stamp($"[Find tests failed, exit code {exitCode?.ToString() ?? "–"}]");
        }
        else
        {
            List<string> listed;
            lock (progress.ListedTests) listed = [.. progress.ListedTests];
            MergeListedTests(project, listed);
            Stamp($"[Find tests] {project.Total} test cases");
            if (project.CasesKnown) _ = TestCaseStore.SaveAsync(project.Key, project.Name, project.Cases);
        }

        project.Activity = null;
        if (ReferenceEquals(project.Cancellation, cts)) project.Cancellation = null;
        cts.Dispose();
    }

    /// <summary>A line of <c>--list-tests</c>: the header starts the list, an indented name is a test. True when it was a test name.</summary>
    private static bool TrackListedTest(TestRunProgress progress, string line, bool isOutput)
    {
        if (!isOutput) return false;
        if (line.Trim() == DotnetTest.ListHeader)
        {
            progress.InTestList = true;
            return false;
        }
        if (!progress.InTestList) return false;
        if (DotnetTest.ParseListedTest(line) is { } name)
        {
            lock (progress.ListedTests) progress.ListedTests.Add(name);
            return true;
        }
        progress.InTestList = false;
        return false;
    }

    /// <summary>
    /// Find tests of several projects (the top bar): instead of one <c>dotnet test --list-tests</c> after the other (each one builds
    /// its project and the shared ones again, and two at once would build the same shared project together), <b>one</b>
    /// <c>dotnet build</c> of a generated solution of all of them (<c>test-build\tests.slnx</c> in app data, MSBuild's own parallel
    /// nodes, a failing project does not stop the others; output in <c>logs\test-build.log</c>), then
    /// <c>dotnet test --no-build --list-tests</c> of up to 2–6 projects at a time (half the logical processors), which builds nothing.
    /// A project whose build failed gets "Find tests failed" with the build errors of its own and its referenced projects. Stop on
    /// a card puts that project's result back at once; the shared build stops when every project of the batch is stopped.
    /// </summary>
    private async Task DiscoverTestProjectsTogetherAsync(List<TestProject> batch)
    {
        var previous = new Dictionary<TestProject, TestResultSummary?>();
        using var buildCts = new CancellationTokenSource();
        int remaining = batch.Count;

        foreach (var project in batch)
        {
            previous[project] = project.ResultBeforeRun;
            project.ResultBeforeRun = null;
            project.IsQueuedForDiscovery = false;
            var cts = new CancellationTokenSource();
            project.Cancellation = cts;
            project.Activity = $"Building the {batch.Count} test projects together…";
            project.State = TestRunState.Discovering;
            cts.Token.Register(() => Dispatcher.UIThread.Post(() =>
            {
                // Stopped: its result comes back now, whatever phase the batch is in.
                if (ReferenceEquals(project.Cancellation, cts) && project.State == TestRunState.Discovering)
                {
                    project.ApplySummary(previous[project]);
                    project.Activity = null;
                    project.Cancellation = null;
                }
                if (--remaining == 0)
                {
                    try { buildCts.Cancel(); } catch (ObjectDisposedException) { }
                }
            }));
        }

        // ----- 1. One build of every project of the batch -----
        var progress = new TestRunProgress();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var errorsByProject = new Dictionary<string, List<string>>(comparer);
        var allErrors = new List<string>();
        int? buildExit = null;
        string? launchError = null;
        bool buildCancelled = false;
        using (var buildLog = LogFiles.Open(LogFiles.PathForTests("build"), $"Find tests: build of {batch.Count} test projects", autoFlush: true))
        {
            try
            {
                Directory.CreateDirectory(DotnetTest.BuildDirectory);
                var solution = Path.Combine(DotnetTest.BuildDirectory, "tests.slnx");
                await AtomicFile.WriteAllTextAsync(solution, DotnetTest.BatchSolutionText(batch.Select(p => p.ProjectPath)));
                var startInfo = PrepareTestStartInfo(dotnet => DotnetTest.CreateBuildStartInfo(dotnet, solution));
                buildLog.WriteLine($"[{DateTime.Now:HH:mm:ss}] dotnet build tests.slnx -m: {string.Join(", ", batch.Select(p => p.RelativeProjectPath))}");

                buildExit = await RunDotnetTestAsync(startInfo, buildLog, (line, _) =>
                {
                    if (DotnetTest.Classify(line) == DotnetTest.LineKind.BuildError)
                    {
                        lock (allErrors)
                        {
                            if (allErrors.Count < 400) allErrors.Add(line);
                            if (DotnetTest.ErrorProjectPath(line) is { } owner)
                            {
                                if (!errorsByProject.TryGetValue(owner, out var list)) errorsByProject[owner] = list = [];
                                if (list.Count < MaxBuildErrorLines * 2) list.Add(line);
                            }
                        }
                    }
                    if (DotnetTest.IsFileLockError(line)) progress.FileLocked = true;
                    if (!string.IsNullOrWhiteSpace(line)) progress.LastLine = line;
                    ScheduleBatchBuildProgress(batch, progress);
                }, buildCts.Token);
            }
            catch (OperationCanceledException)
            {
                buildCancelled = true;
            }
            catch (Exception ex)
            {
                launchError = ex.Message;
            }
            progress.BuildDone = true;
            buildLog.WriteLine($"[{DateTime.Now:HH:mm:ss}] [Build] {(buildCancelled ? "stopped" : $"exit code {buildExit?.ToString() ?? "–"}")}");
        }

        if (buildCancelled) return;   // every project was stopped and has its result back

        // ----- 2. List the tests of each project, several at a time; nothing is built -----
        using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 6));
        await Task.WhenAll(batch.Select(ListOneAsync));

        async Task ListOneAsync(TestProject project)
        {
            if (project.Cancellation is not { } cts || project.State != TestRunState.Discovering) return;   // stopped meanwhile
            if (launchError != null)
            {
                project.ApplySummary(previous[project]);
                project.ErrorText = JoinText("Find tests failed: the test projects could not be built.", launchError);
                EndDiscovery(project, cts);
                return;
            }

            try { await gate.WaitAsync(cts.Token); }
            catch (OperationCanceledException) { return; }
            try
            {
                List<string> errors;
                lock (allErrors)
                {
                    errors = [.. project.References.Prepend(project.ProjectPath)
                        .SelectMany(path => errorsByProject.GetValueOrDefault(path) ?? [])
                        .Select(l => DotnetTest.ShortenErrorLine(l, SolutionPath))
                        .Distinct()
                        .Take(MaxBuildErrorLines)];
                }
                await ListBuiltTestsAsync(project, cts, previous[project], errors, progress.FileLocked);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>The activity line of the projects of a batch while their shared build runs (at most every 400 ms).</summary>
    private static void ScheduleBatchBuildProgress(List<TestProject> batch, TestRunProgress progress)
    {
        if (Interlocked.Exchange(ref progress.UpdateScheduled, 1) != 0) return;

        _ = Task.Delay(TestProgressInterval).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref progress.UpdateScheduled, 0);
            if (progress.BuildDone || progress.LastLine is not { } line) return;
            var text = "Building: " + (line.Trim() is { Length: > 200 } long_ ? long_[..200] + "…" : line.Trim());
            foreach (var project in batch.Where(p => p.State == TestRunState.Discovering)) project.Activity = text;
        }), TaskScheduler.Default);
    }

    /// <summary>
    /// <c>dotnet test --no-build --list-tests</c> of a project the batch build has built: merges the names like Find tests of one
    /// project. A project whose build failed has no test assembly ("The test source file … was not found"): it gets the build
    /// errors of its own and its referenced projects (or a pointer to test-build.log).
    /// </summary>
    private async Task ListBuiltTestsAsync(TestProject project, CancellationTokenSource cts, TestResultSummary? previous,
        List<string> buildErrors, bool fileLocked)
    {
        project.Activity = "Listing the test cases…";
        var progress = new TestRunProgress();
        using var log = LogFiles.Open(LogFiles.PathForTests(project.FileStem), $"{project.Name} find tests", autoFlush: true);
        void Stamp(string text) => log.WriteLine($"[{DateTime.Now:HH:mm:ss}] {text}");
        Stamp("Built together with the other test projects (its output is in test-build.log)");
        foreach (var error in buildErrors) log.WriteLine(error);

        int? exitCode = null;
        string? launchError = null;
        try
        {
            var startInfo = PrepareTestStartInfo(dotnet => DotnetTest.CreateListStartInfo(dotnet, project.ProjectPath, noBuild: true));
            Stamp($"dotnet test {project.RelativeProjectPath} --no-build --list-tests");
            exitCode = await RunDotnetTestAsync(startInfo, log, (line, isOutput) =>
            {
                if (TrackListedTest(progress, line, isOutput)) return;
                if (!string.IsNullOrWhiteSpace(line)) progress.LastLine = line;
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Stamp("[Find tests stopped by user]");
            return;   // its result was put back when it was stopped
        }
        catch (Exception ex)
        {
            launchError = ex.Message;
        }

        project.ApplySummary(previous);
        if (launchError != null || exitCode != 0)
        {
            project.ErrorText = JoinText(
                "Find tests failed: the test cases could not be listed.",
                launchError ?? (buildErrors.Count > 0
                    ? string.Join('\n', buildErrors)
                    : "The build did not produce this project's tests. The build output is in logs\\test-build.log."),
                fileLocked ? "A file of the build output was in use (MSB3021 / MSB3027): a running service may lock its bin folder." : null);
            Stamp($"[Find tests failed, exit code {exitCode?.ToString() ?? "–"}]");
        }
        else
        {
            List<string> listed;
            lock (progress.ListedTests) listed = [.. progress.ListedTests];
            MergeListedTests(project, listed);
            Stamp($"[Find tests] {project.Total} test cases");
            if (project.CasesKnown) _ = TestCaseStore.SaveAsync(project.Key, project.Name, project.Cases);
        }
        EndDiscovery(project, cts);
    }

    private static void EndDiscovery(TestProject project, CancellationTokenSource cts)
    {
        project.Activity = null;
        if (ReferenceEquals(project.Cancellation, cts)) project.Cancellation = null;
        cts.Dispose();
    }

    private static void ScheduleDiscoveryProgress(TestProject project, CancellationTokenSource job, TestRunProgress progress)
    {
        if (Interlocked.Exchange(ref progress.UpdateScheduled, 1) != 0) return;

        _ = Task.Delay(TestProgressInterval).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref progress.UpdateScheduled, 0);
            if (!ReferenceEquals(project.Cancellation, job) || !project.IsActive) return;
            if (progress.LastLine is { } line)
                project.Activity = line.Trim() is { Length: > 200 } text ? text[..200] + "…" : line.Trim();
        }), TaskScheduler.Default);
    }

    /// <summary>
    /// The listed names become the project's cases. A known case keeps its object (class, last outcome, message). A listed
    /// theory whose rows a run reported one by one (<c>Name</c> listed, <c>Name(d: …)</c> run: data xUnit cannot list) keeps
    /// those rows instead of a new collapsed entry. A known case that is not listed any more is dropped.
    /// </summary>
    private static void MergeListedTests(TestProject project, List<string> listed)
    {
        var names = new TestNames();
        var known = project.Cases.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<TestCase>(listed.Count);

        foreach (var raw in listed)
        {
            var name = names.Unique(raw);
            if (known.TryGetValue(name, out var test))
            {
                merged.Add(test);
                used.Add(name);
                continue;
            }

            if (!name.Contains('('))
            {
                var rows = known.Values.Where(c => !used.Contains(c.Name) && c.Name.StartsWith(name + "(", StringComparison.Ordinal)).ToList();
                if (rows.Count > 0)
                {
                    merged.AddRange(rows);
                    foreach (var row in rows) used.Add(row.Name);
                    continue;
                }
            }
            merged.Add(new TestCase(name));
        }

        project.SetCases(merged);
    }

    #endregion
}
