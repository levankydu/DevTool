namespace PathwayDevTool.Services.Testing;

/// <summary>
/// Makes test names unique within a project. A theory whose rows print the same arguments (<c>NonSerializable(d: Dummy { })</c>
/// twice), or a test run for two target frameworks, reports one name more than once; the later ones become <c>Name #2</c>,
/// <c>Name #3</c>, …, in the order they are met. The console during a run, the TRX file and Find tests use the same rule.
/// </summary>
public sealed class TestNames
{
    private readonly Dictionary<string, int> _seen = new(StringComparer.Ordinal);

    public string Unique(string name)
    {
        int count = _seen.TryGetValue(name, out var seen) ? seen + 1 : 1;
        _seen[name] = count;
        return count == 1 ? name : $"{name} #{count}";
    }
}
