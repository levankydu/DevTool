namespace PathwayDevTool.Models
{
    /// <summary>
    /// A build environment of a frontend: the client (tenant) the app is built for. The apps read it from
    /// <c>VITE_CLIENT_NAME</c> (theme, logo, tenant translations) and compare it in upper case; the tool sets it in the
    /// environment of the build process, where it wins over the app's <c>.env</c> file, which is never edited.
    /// </summary>
    /// <param name="Name">The name shown in the Environment column and saved in <c>frontend-modules.json</c>.</param>
    /// <param name="ClientName">The value of <c>VITE_CLIENT_NAME</c>; empty = no client (the default theme).</param>
    /// <param name="Legacy">Also set <c>VITE_BUILD_LEGACY=true</c> (Web Inmate's legacy bundles).</param>
    /// <param name="Note">What else the choice changes, for the tooltip and the build log.</param>
    public sealed record FrontendEnvironment(string Name, string ClientName, bool Legacy = false, string? Note = null)
    {
        public const string ClientVariable = "VITE_CLIENT_NAME";
        public const string LegacyVariable = "VITE_BUILD_LEGACY";

        public static readonly FrontendEnvironment None = new("None", "");
        public static readonly FrontendEnvironment Zurich = new("Zurich", "ZURICH");
        public static readonly FrontendEnvironment Grau = new("Grau", "GRAU");

        /// <summary>Web Inmate only: its config then builds just <c>calendarv2</c> and <c>media</c>.</summary>
        public static readonly FrontendEnvironment Luxembourg = new("Luxembourg", "LUXEMBOURG", Legacy: true,
            Note: "Builds only calendarv2 and media, with the legacy bundles");

        /// <summary>
        /// The variables to set on the build process. The client name is always set, also when empty: an empty value
        /// still beats a client left in the app's <c>.env</c>. The legacy flag is only ever switched on; any other
        /// environment leaves it to the app's <c>.env</c> (its config treats every non-empty value, even "false", as on
        /// for the output target, so writing "false" here would change the build).
        /// </summary>
        public IEnumerable<KeyValuePair<string, string>> Variables
        {
            get
            {
                yield return new(ClientVariable, ClientName);
                if (Legacy) yield return new(LegacyVariable, "true");
            }
        }

        /// <summary>"Zurich (VITE_CLIENT_NAME=ZURICH)", for the build log and the tooltip.</summary>
        public string Describe()
        {
            var variables = string.Join(", ", Variables.Select(v => v.Value.Length == 0 ? $"{v.Key} is empty" : $"{v.Key}={v.Value}"));
            return $"{Name} ({variables})";
        }

        public override string ToString() => Name;
    }
}
