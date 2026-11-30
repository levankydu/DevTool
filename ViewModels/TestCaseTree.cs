using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using PathwayDevTool.Models;
using System.Collections.ObjectModel;

namespace PathwayDevTool.ViewModels;

/// <summary>Which test cases the Tests inspector lists.</summary>
public enum TestCaseFilter
{
    All,
    Failed,
    NotRun,
    Passed,
    Skipped
}

/// <summary>Orders names with their digit runs as numbers: <c>Case_2</c> before <c>Case_10</c>, <c>Inline(x: 9)</c> before <c>Inline(x: 10)</c>.</summary>
internal sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return -1;
        if (b == null) return 1;

        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var na = a.AsSpan(si, i - si).TrimStart('0');
                var nb = b.AsSpan(sj, j - sj).TrimStart('0');
                if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                int digits = na.SequenceCompareTo(nb);
                if (digits != 0) return digits;
                continue;
            }
            int c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
            if (c != 0) return c;
            i++;
            j++;
        }
        int rest = (a.Length - i).CompareTo(b.Length - j);
        return rest != 0 ? rest : string.CompareOrdinal(a, b);
    }
}

/// <summary>A namespace row (depth 0) or a class row (depth 1) of the test-case tree, with the counts of the tests under it.</summary>
public sealed partial class TestTreeNode : ObservableObject
{
    public TestTreeNode(string key, string title, string tooltip, int depth)
    {
        Key = key;
        Title = title;
        Tooltip = tooltip;
        Depth = depth;
    }

    /// <summary>Remembers the node's open state across rebuilds (a new run replaces every test case).</summary>
    public string Key { get; }

    public string Title { get; }

    public string Tooltip { get; }

    public int Depth { get; }

    /// <summary>The row's padding: its depth as indent.</summary>
    public Thickness Indent => new(6 + Depth * 18, 3, 8, 3);

    /// <summary>The classes of a namespace.</summary>
    public List<TestTreeNode> Classes { get; } = [];

    /// <summary>The tests of a class.</summary>
    public List<TestCase> Cases { get; } = [];

    public IEnumerable<TestCase> AllCases => Depth == 0 ? Classes.SelectMany(c => c.Cases) : Cases;

    /// <summary>The user's open state (All filter).</summary>
    public bool IsExpanded { get; set; }

    /// <summary>What the chevron shows: open (the user's state, or always while a filter is on).</summary>
    [ObservableProperty]
    private bool isOpen;

    /// <summary>Selected in the list: Run selected runs every test under it (that matches the filter).</summary>
    [ObservableProperty]
    private bool isSelected;

    /// <summary>"(689)": every test under it, or the matching ones while a filter is on.</summary>
    [ObservableProperty]
    private string countText = "";

    // The status icon: failed if any failed, else not run if any did not run, else passed if any passed, else skipped.
    [ObservableProperty]
    private bool showFailed;

    [ObservableProperty]
    private bool showNotRun;

    [ObservableProperty]
    private bool showPassed;

    [ObservableProperty]
    private bool showSkipped;

    internal void SetCounts(int total, int matching, int failed, int notRun, int passed, bool filtered)
    {
        CountText = $"({(filtered ? matching : total)})";
        ShowFailed = failed > 0;
        ShowNotRun = !ShowFailed && notRun > 0;
        ShowPassed = !ShowFailed && !ShowNotRun && passed > 0;
        ShowSkipped = !ShowFailed && !ShowNotRun && !ShowPassed;
    }
}

/// <summary>
/// The test cases of one project grouped by namespace and class, flattened into the rows of one virtualized list (a tree view
/// of 2 500 tests in nested controls would lay them all out). Opening a node inserts its rows, closing removes them, so the
/// list keeps its scroll position; a filter shows every group that has a matching test, open.
/// </summary>
public sealed class TestCaseTree
{
    private readonly List<TestTreeNode> _namespaces = [];
    private readonly HashSet<string> _expanded;

    /// <param name="expanded">The keys of the open nodes, kept by the caller per project and updated here.</param>
    public TestCaseTree(IEnumerable<TestCase> cases, HashSet<string> expanded)
    {
        _expanded = expanded;
        var comparer = StringComparer.OrdinalIgnoreCase;
        foreach (var ns in cases.GroupBy(c => c.Namespace).OrderBy(g => g.Key.Length == 0 ? 1 : 0).ThenBy(g => g.Key, comparer))
        {
            var nsNode = new TestTreeNode("ns:" + ns.Key, ns.Key.Length == 0 ? "(no namespace)" : ns.Key, ns.Key, 0)
            {
                IsExpanded = expanded.Contains("ns:" + ns.Key)
            };
            foreach (var cls in ns.GroupBy(c => c.ClassName).OrderBy(g => g.Key, comparer))
            {
                var title = cls.Key.Length == 0 ? "(class not known until the tests run)" : cls.Key[(cls.Key.LastIndexOf('.') + 1)..];
                var clsNode = new TestTreeNode("cls:" + cls.Key, title, cls.Key, 1) { IsExpanded = expanded.Contains("cls:" + cls.Key) };
                clsNode.Cases.AddRange(cls.OrderBy(c => c.Name, NaturalComparer.Instance));
                nsNode.Classes.Add(clsNode);
            }
            _namespaces.Add(nsNode);
        }
    }

    /// <summary>Every namespace and class node.</summary>
    public IEnumerable<TestTreeNode> Nodes => _namespaces.SelectMany(ns => ns.Classes.Prepend(ns));

    /// <summary>Opens every node that holds a failed test (the first look at a project with failures).</summary>
    public void ExpandFailures()
    {
        foreach (var ns in _namespaces)
        {
            foreach (var cls in ns.Classes.Where(c => c.Cases.Any(t => t.IsFailed)))
            {
                cls.IsExpanded = ns.IsExpanded = true;
                _expanded.Add(cls.Key);
                _expanded.Add(ns.Key);
            }
        }
    }

    public static bool Matches(TestCase test, TestCaseFilter filter) => filter switch
    {
        TestCaseFilter.Failed => test.IsFailed,
        TestCaseFilter.NotRun => test.IsNotRun,
        TestCaseFilter.Passed => test.IsPassed,
        TestCaseFilter.Skipped => test.IsSkipped,
        _ => true
    };

    /// <summary>The rows to show: namespaces, the classes of open namespaces, the tests of open classes (with a filter: all open).</summary>
    public ObservableCollection<object> Flatten(TestCaseFilter filter)
    {
        RefreshCounts(filter);
        bool filtered = filter != TestCaseFilter.All;
        var rows = new List<object>();
        foreach (var ns in _namespaces)
        {
            if (filtered && !ns.AllCases.Any(t => Matches(t, filter))) continue;
            ns.IsOpen = filtered || ns.IsExpanded;
            rows.Add(ns);
            if (ns.IsOpen) AddClassRows(ns, rows, filter);
        }
        return new ObservableCollection<object>(rows);
    }

    private static void AddClassRows(TestTreeNode ns, List<object> rows, TestCaseFilter filter)
    {
        bool filtered = filter != TestCaseFilter.All;
        foreach (var cls in ns.Classes)
        {
            if (filtered && !cls.Cases.Any(t => Matches(t, filter))) continue;
            cls.IsOpen = filtered || cls.IsExpanded;
            rows.Add(cls);
            if (cls.IsOpen) rows.AddRange(cls.Cases.Where(t => Matches(t, filter)));
        }
    }

    /// <summary>Opens or closes a node in place (All filter only: with a filter every group is open).</summary>
    public void Toggle(TestTreeNode node, ObservableCollection<object> rows, TestCaseFilter filter)
    {
        if (filter != TestCaseFilter.All) return;
        int index = rows.IndexOf(node);
        if (index < 0) return;

        node.IsExpanded = !node.IsExpanded;
        node.IsOpen = node.IsExpanded;
        if (node.IsExpanded) _expanded.Add(node.Key);
        else _expanded.Remove(node.Key);

        if (node.IsExpanded)
        {
            var added = new List<object>();
            if (node.Depth == 0) AddClassRows(node, added, filter);
            else added.AddRange(node.Cases);
            for (int i = 0; i < added.Count; i++) rows.Insert(index + 1 + i, added[i]);
        }
        else
        {
            while (index + 1 < rows.Count && IsUnder(rows[index + 1], node)) rows.RemoveAt(index + 1);
        }
    }

    private static bool IsUnder(object row, TestTreeNode node) =>
        row is TestCase || (row is TestTreeNode child && child.Depth > node.Depth);

    /// <summary>The counts and status icons of every node, from the tests' current outcomes (after each batch of a run).</summary>
    public void RefreshCounts(TestCaseFilter filter)
    {
        bool filtered = filter != TestCaseFilter.All;
        foreach (var ns in _namespaces)
        {
            int nsTotal = 0, nsMatching = 0, nsFailed = 0, nsNotRun = 0, nsPassed = 0;
            foreach (var cls in ns.Classes)
            {
                int matching = 0, failed = 0, notRun = 0, passed = 0;
                foreach (var test in cls.Cases)
                {
                    if (Matches(test, filter)) matching++;
                    switch (test.Outcome)
                    {
                        case TestOutcome.Failed: failed++; break;
                        case TestOutcome.NotRun: notRun++; break;
                        case TestOutcome.Passed: passed++; break;
                    }
                }
                cls.SetCounts(cls.Cases.Count, matching, failed, notRun, passed, filtered);
                nsTotal += cls.Cases.Count;
                nsMatching += matching;
                nsFailed += failed;
                nsNotRun += notRun;
                nsPassed += passed;
            }
            ns.SetCounts(nsTotal, nsMatching, nsFailed, nsNotRun, nsPassed, filtered);
        }
    }
}
