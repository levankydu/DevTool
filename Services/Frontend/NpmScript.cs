using System.Text.RegularExpressions;

namespace PathwayDevTool.Services.Frontend;

/// <summary>Reading the npm scripts of a frontend app.</summary>
public static partial class NpmScript
{
    /// <summary>
    /// The variables a script sets with cmd's <c>set NAME=VALUE &amp;&amp; …</c> (Web Inmate's build:
    /// <c>set NODE_OPTIONS=--max-old-space-size=18000 &amp;&amp; vite build …</c>). npm runs scripts through cmd on Windows, where
    /// that sets the variable for the rest of the line, and through <c>sh</c> elsewhere, where <c>set</c> only replaces the
    /// positional parameters: the variable is silently not set (checked: <c>sh -c 'set NODE_OPTIONS=x &amp;&amp; node -p
    /// process.env.NODE_OPTIONS'</c> prints <c>undefined</c>). The build therefore sets these on the process itself outside
    /// Windows, so a Linux build gets what the script asks for (Inmate: Node's 18 GB heap instead of the ~4 GB default).
    /// </summary>
    public static IReadOnlyDictionary<string, string> CmdSetVariables(string? script)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(script)) return variables;

        foreach (Match match in CmdSet().Matches(script))
        {
            var value = match.Groups["value"].Value.Trim();
            if (value.Length > 0) variables[match.Groups["name"].Value] = value;
        }
        return variables;
    }

    // "set NAME=VALUE" or set "NAME=VALUE", at the start of the script or after "&&", up to the next "&&" or the end.
    [GeneratedRegex("""(?:^|&&)\s*set\s+"?(?<name>[A-Za-z_][A-Za-z0-9_]*)=(?<value>[^&"]*)"?\s*(?=&&|$)""", RegexOptions.IgnoreCase)]
    private static partial Regex CmdSet();
}
