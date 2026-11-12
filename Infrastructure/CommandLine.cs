using System.Text;

namespace PathwayDevTool.Infrastructure;

/// <summary>
/// Splits a command-line string into arguments. The rules are the Windows ones (<c>CommandLineToArgvW</c>), which .NET's
/// own parser uses on every OS: whitespace separates arguments, double quotes group, <c>\"</c> is a literal quote and
/// backslashes only count in front of a quote. It lets a user-written template ("/v:{host} /u:{user}") be cut into
/// arguments <b>before</b> any value is put in, so a value with a space or a quote stays one argument and reaches the
/// program through <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/> unchanged.
/// </summary>
internal static class CommandLine
{
    public static List<string> Split(string? commandLine)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine)) return result;

        var current = new StringBuilder();
        bool inQuotes = false;
        bool hasToken = false; // "" is an (empty) argument, so a token can exist with no characters
        int i = 0;
        while (i < commandLine.Length)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                int start = i;
                while (i < commandLine.Length && commandLine[i] == '\\') i++;
                int slashes = i - start;
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    // 2n backslashes + quote = n backslashes and the quote toggles; 2n+1 = n backslashes and a literal quote.
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 1)
                    {
                        current.Append('"');
                        i++;
                    }
                }
                else
                {
                    current.Append('\\', slashes);
                }
                hasToken = true;
            }
            else if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                i++;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                i++;
            }
            else
            {
                current.Append(c);
                hasToken = true;
                i++;
            }
        }
        if (hasToken) result.Add(current.ToString());
        return result;
    }

    /// <summary>
    /// <paramref name="value"/> as one argument of a Windows command line, in double quotes, the inverse of <see cref="Split"/>:
    /// a quote becomes <c>\"</c> and the backslashes in front of it (or in front of the closing quote) are doubled.
    /// </summary>
    public static string QuoteArgument(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"')
                builder.Append('\\', backslashes * 2 + 1).Append('"');
            else
                builder.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return builder.Append('\\', backslashes * 2).Append('"').ToString();
    }

    /// <summary>A POSIX shell single-quoted literal (an inner <c>'</c> is written <c>'\''</c>).</summary>
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
