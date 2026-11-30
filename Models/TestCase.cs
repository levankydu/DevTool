using CommunityToolkit.Mvvm.ComponentModel;

namespace PathwayDevTool.Models
{
    /// <summary>The result of one test case in the last run (or NotRun: listed, never reached).</summary>
    public enum TestOutcome
    {
        NotRun,
        Passed,
        Failed,
        Skipped
    }

    /// <summary>
    /// One test case of a test project, as the runner names it (xUnit's display name: <c>Namespace.Class.Method</c>, with the
    /// arguments of a theory row). It comes from <c>dotnet test --list-tests</c> (Find tests), from the console while a run goes
    /// on, or from the run's TRX file, which is the only source that knows the class of a test with a custom display name.
    /// </summary>
    public partial class TestCase : ObservableObject
    {
        private const int ShownStackLines = 8;

        public TestCase(string name, string? className = null, string? methodName = null)
        {
            Name = name;
            ClassName = string.IsNullOrEmpty(className) ? InferClassName(name) : className;
            MethodName = string.IsNullOrEmpty(methodName) ? InferMethodName(name, ClassName) : methodName;
        }

        /// <summary>Unique within its project (a repeated name gets " #2", " #3", …, see <c>TestNames.Unique</c>).</summary>
        public string Name { get; }

        /// <summary><c>Namespace.Class</c>; empty when unknown (a custom display name that no run has resolved yet).</summary>
        public string ClassName { get; private set; }

        /// <summary>The test method (<c>Adds</c>, <c>Inline</c> for every row of a theory); empty when unknown.</summary>
        public string MethodName { get; private set; }

        /// <summary>
        /// <c>Namespace.Class.Method</c>, what <c>dotnet test --filter FullyQualifiedName=…</c> matches (every row of a theory at
        /// once); null while the class or the method is unknown.
        /// </summary>
        public string? FullyQualifiedName => ClassName.Length > 0 && MethodName.Length > 0 ? $"{ClassName}.{MethodName}" : null;

        /// <summary>A run's TRX file knows the real class and method (a custom display name): takes them. True when they changed.</summary>
        public bool UpdateIdentity(string? className, string? methodName)
        {
            bool changed = false;
            if (!string.IsNullOrEmpty(className) && className != ClassName)
            {
                ClassName = className;
                changed = true;
                OnPropertyChanged(nameof(ClassName));
                OnPropertyChanged(nameof(Namespace));
                OnPropertyChanged(nameof(ShortName));
            }
            if (!string.IsNullOrEmpty(methodName) && methodName != MethodName)
            {
                MethodName = methodName;
                changed = true;
            }
            return changed;
        }

        public string Namespace => ClassName.LastIndexOf('.') is var dot and > 0 ? ClassName[..dot] : "";

        /// <summary>The name under its class: <c>Adds</c>, <c>Inline(x: 1)</c>; the whole name when it does not start with the class.</summary>
        public string ShortName => ClassName.Length > 0 && Name.StartsWith(ClassName + ".", StringComparison.Ordinal)
            ? Name[(ClassName.Length + 1)..]
            : Name;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsPassed))]
        [NotifyPropertyChangedFor(nameof(IsFailed))]
        [NotifyPropertyChangedFor(nameof(IsSkipped))]
        [NotifyPropertyChangedFor(nameof(IsNotRun))]
        private TestOutcome outcome;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DurationText))]
        private double? durationMs;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasDetails))]
        [NotifyPropertyChangedFor(nameof(HasMessage))]
        private string? message;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasDetails))]
        [NotifyPropertyChangedFor(nameof(HasStackTrace))]
        [NotifyPropertyChangedFor(nameof(ShortStackTrace))]
        private string? stackTrace;

        /// <summary>The message and stack trace are open under the row (a click on a failed test). UI state only.</summary>
        [ObservableProperty]
        private bool isDetailsOpen;

        /// <summary>Selected in the Tests inspector's list (Run selected runs it). UI state only.</summary>
        [ObservableProperty]
        private bool isSelected;

        public bool IsPassed => Outcome == TestOutcome.Passed;
        public bool IsFailed => Outcome == TestOutcome.Failed;
        public bool IsSkipped => Outcome == TestOutcome.Skipped;
        public bool IsNotRun => Outcome == TestOutcome.NotRun;

        public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
        public bool HasStackTrace => !string.IsNullOrWhiteSpace(StackTrace);
        public bool HasDetails => HasMessage || HasStackTrace;

        public string DurationText => DurationMs switch
        {
            null => "",
            < 1 => "< 1 ms",
            < 1000 => $"{DurationMs:F0} ms",
            _ => $"{DurationMs / 1000:F1} s"
        };

        public string ShortStackTrace
        {
            get
            {
                if (string.IsNullOrWhiteSpace(StackTrace)) return "";
                var lines = StackTrace.Split('\n');
                return lines.Length <= ShownStackLines
                    ? StackTrace
                    : string.Join('\n', lines.Take(ShownStackLines)) + $"\n   … {lines.Length - ShownStackLines} more lines";
            }
        }

        /// <summary>Name, message and stack trace in one text (the copy button of a failure).</summary>
        public string Details => string.Join("\n\n", new[] { Name, Message, StackTrace }.Where(p => !string.IsNullOrWhiteSpace(p)));

        /// <summary>Forgets the result (a new run starts): not run, no duration, no message.</summary>
        public void Reset()
        {
            Outcome = TestOutcome.NotRun;
            DurationMs = null;
            Message = null;
            StackTrace = null;
            IsDetailsOpen = false;
        }

        /// <summary>
        /// The class of a display name, when it has the default form: <c>Ns.Class.Method(args)</c> → <c>Ns.Class</c>. A name with a
        /// space before its argument list is a custom display name: empty (unknown until a run's TRX file says).
        /// </summary>
        public static string InferClassName(string name)
        {
            var bare = BareName(name);
            if (bare.Contains(' ')) return "";
            int dot = bare.LastIndexOf('.');
            return dot > 0 ? bare[..dot] : "";
        }

        /// <summary>The method of a default display name under <paramref name="className"/>; empty when it does not have that form.</summary>
        public static string InferMethodName(string name, string className)
        {
            var bare = BareName(name);
            return className.Length > 0 && bare.StartsWith(className + ".", StringComparison.Ordinal) && !bare.Contains(' ')
                ? bare[(className.Length + 1)..]
                : "";
        }

        /// <summary>The name without the arguments of a theory row and without the " #2" that makes a repeated name unique.</summary>
        private static string BareName(string name)
        {
            int args = name.IndexOf('(');
            var bare = args >= 0 ? name[..args] : name;
            int repeat = bare.LastIndexOf(" #", StringComparison.Ordinal);
            if (repeat > 0 && bare[(repeat + 2)..].All(char.IsAsciiDigit)) bare = bare[..repeat];
            return bare;
        }

        public TestCaseRecord ToRecord() => new()
        {
            Name = Name,
            Class = ClassName,
            Method = MethodName,
            Outcome = Outcome.ToString(),
            DurationMs = DurationMs,
            Message = Message,
            StackTrace = StackTrace
        };

        public static TestCase FromRecord(TestCaseRecord record) => new(record.Name ?? "", record.Class, record.Method)
        {
            Outcome = Enum.TryParse<TestOutcome>(record.Outcome, out var outcome) ? outcome : TestOutcome.NotRun,
            DurationMs = record.DurationMs,
            Message = record.Message,
            StackTrace = record.StackTrace
        };
    }

    /// <summary>A test case as saved in <c>test-cases\&lt;project&gt;-&lt;hash&gt;.json</c> (plain data, no computed properties).</summary>
    public class TestCaseRecord
    {
        public string? Name { get; set; }
        public string? Class { get; set; }
        public string? Method { get; set; }
        public string? Outcome { get; set; }
        public double? DurationMs { get; set; }
        public string? Message { get; set; }
        public string? StackTrace { get; set; }
    }
}
