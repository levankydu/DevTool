namespace PathwayDevTool.Models
{
    /// <summary>
    /// The build choice of one frontend (modules, common-lib, environment), saved in <c>frontend-modules.json</c> by project name.
    /// <see cref="Modules"/> is kept while <see cref="All"/> is on, so switching All off brings the last choice back.
    /// </summary>
    public class FrontendModuleChoice
    {
        public bool All { get; set; } = true;

        public List<string> Modules { get; set; } = [];

        /// <summary>Build the shared library first (Web Staff's <c>build:common-lib</c>). Missing in an older file = on.</summary>
        public bool CommonLib { get; set; } = true;

        /// <summary>The build environment by name (<see cref="FrontendEnvironment.Name"/>). Missing or unknown = None.</summary>
        public string? Environment { get; set; }

        /// <summary>The environment common-lib was last built for by the tool (<see cref="FrontendProject.CommonLibBuiltFor"/>).</summary>
        public string? CommonLibBuiltFor { get; set; }
    }
}
