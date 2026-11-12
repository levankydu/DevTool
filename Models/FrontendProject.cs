using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PathwayDevTool.Models
{
    public partial class FrontendProject : ObservableObject
    {
        [ObservableProperty]
        private string? name;

        [ObservableProperty]
        private string? projectPath;

        [ObservableProperty]
        private bool isBuilding;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsSuccess))]
        [NotifyPropertyChangedFor(nameof(HasFailed))]
        [NotifyPropertyChangedFor(nameof(IsCancelled))]
        private string buildStatus = "Ready";

        [ObservableProperty]
        private DateTime? lastBuildTime;

        [ObservableProperty]
        private TimeSpan? buildDuration;

        [ObservableProperty]
        private int buildProgress;

        public Process? BuildProcess { get; set; }
        public CancellationTokenSource? BuildCancellation { get; set; }
        public FileSystemWatcher? FileWatcher { get; set; }
        public string? RelativeProjectPath { get; set; }

        // Status helpers used by the UI
        public bool IsSuccess => string.Equals(BuildStatus, "Success", StringComparison.OrdinalIgnoreCase);
        public bool HasFailed => string.Equals(BuildStatus, "Failed", StringComparison.OrdinalIgnoreCase);
        public bool IsCancelled => string.Equals(BuildStatus, "Cancelled", StringComparison.OrdinalIgnoreCase);

        #region Environment

        /// <summary>
        /// The clients the app can be built for, in the order of the Environment column's list. Empty when the app has no
        /// such choice (WebConfig): the column then shows a dash. Set once by the detector, through <see cref="SetEnvironments"/>.
        /// </summary>
        public List<FrontendEnvironment> Environments { get; private set; } = [];

        public bool HasEnvironments => Environments.Count > 0;

        /// <summary>The client the next build is for (see <see cref="FrontendEnvironment"/>). Null only without <see cref="Environments"/>.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(EnvironmentTooltip))]
        private FrontendEnvironment? selectedEnvironment;

        /// <summary>
        /// The environment common-lib was last built for by this tool (its name), null when not known. common-lib compiles
        /// the client's theme into <c>dist/pw-common</c>, so a build for another environment has to build it again even
        /// when its check box is off. Saved with the choice.
        /// </summary>
        public string? CommonLibBuiltFor { get; set; }

        public string EnvironmentTooltip
        {
            get
            {
                if (SelectedEnvironment is not { } environment) return "This app has no build environments";
                var text = $"Build for {environment.Describe()}";
                return environment.Note is { } note ? text + Environment.NewLine + note : text;
            }
        }

        // The environment without a client (None), which is what the apps' own .env files build.
        private FrontendEnvironment? DefaultEnvironment =>
            Environments.FirstOrDefault(e => e.ClientName.Length == 0) ?? Environments.FirstOrDefault();

        public void SetEnvironments(IEnumerable<FrontendEnvironment> environments)
        {
            Environments = [.. environments];
            OnPropertyChanged(nameof(Environments));
            OnPropertyChanged(nameof(HasEnvironments));
            SelectedEnvironment = DefaultEnvironment;
        }

        /// <summary>Puts the saved environment back by name (at load, before the view model listens); unknown = None.</summary>
        public void RestoreEnvironment(string? name, string? commonLibBuiltFor)
        {
            CommonLibBuiltFor = commonLibBuiltFor;
            SelectedEnvironment = Environments.FirstOrDefault(e => e.Name == name) ?? DefaultEnvironment;
        }

        // The environment being put back after a control wrote null (see below); null when that is not happening.
        private FrontendEnvironment? _keptEnvironment;

        partial void OnSelectedEnvironmentChanged(FrontendEnvironment? oldValue, FrontendEnvironment? newValue)
        {
            // A list control may write null back while its items are being replaced (the Cards / List switch re-creates
            // it). That is not a choice of the user's: the environment stays what it was, and nothing is saved.
            if (newValue == null && HasEnvironments)
            {
                if (_keptEnvironment != null)
                {
                    // The control refused the value again while it was being put back: keep it without asking again.
                    selectedEnvironment = _keptEnvironment;
                    return;
                }

                _keptEnvironment = oldValue ?? DefaultEnvironment;
                try { SelectedEnvironment = _keptEnvironment; }
                finally { _keptEnvironment = null; }
                return;
            }

            if (_keptEnvironment != null) return;
            SelectionChanged();
        }

        #endregion

        #region Modules

        /// <summary>
        /// The modules that can be built one by one, A→Z. Empty when the app is not built that way (a single-entry app,
        /// or a build script the tool cannot add a Vite config to): then there is no picker and Build runs the whole build.
        /// Filled once by the detector, through <see cref="SetModules"/>.
        /// </summary>
        public ObservableCollection<FrontendModule> Modules { get; } = [];

        /// <summary>The app's own Vite config file (<c>vite.config.ts</c>), which a build of selected modules wraps.</summary>
        public string? ViteConfigFile { get; set; }

        /// <summary>
        /// Variables the <c>build</c> script sets with cmd's <c>set NAME=VALUE &amp;&amp;</c> (Web Inmate's NODE_OPTIONS). They only
        /// take effect on Windows, so the build sets them on the process elsewhere (<c>NpmScript.CmdSetVariables</c>).
        /// </summary>
        public IReadOnlyDictionary<string, string> ScriptSetVariables { get; set; } = new Dictionary<string, string>();

        /// <summary>
        /// The app's shared chunks have fixed file names, so a build of selected modules overwrites them and the modules
        /// left out may stop working until the next full build (Web Inmate). The picker shows a warning for it.
        /// </summary>
        public bool HasFixedChunkNames { get; set; }

        /// <summary>
        /// The picker's "All": every module and common-lib are ticked and their check boxes disabled, and Build runs the app's
        /// own command. Off = only what is checked. Turning it on remembers the choice it replaces and turning it off brings
        /// that choice back (with nothing remembered, everything stays ticked).
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsPickingModules))]
        [NotifyPropertyChangedFor(nameof(ModuleSummary))]
        [NotifyPropertyChangedFor(nameof(BuildTooltip))]
        private bool buildAllModules = true;

        /// <summary>
        /// The app has a shared library that is built before the modules (Web Staff: <c>npm run build:common-lib</c> builds
        /// <c>src/common</c> into <c>dist/pw-common</c>, which the modules import). It is not a module: it has its own check
        /// box in the picker, <see cref="BuildCommonLib"/>, which applies to All modules as well as to a selection.
        /// </summary>
        public bool HasCommonLib { get; set; }

        /// <summary>Build the shared library first. Off = the modules are built against its last build.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(BuildTooltip))]
        private bool buildCommonLib = true;

        partial void OnBuildCommonLibChanged(bool value) => SelectionChanged();

        /// <summary>
        /// Raised when the build choice changes: <see cref="BuildAllModules"/>, <see cref="BuildCommonLib"/>, a module's check
        /// mark or <see cref="SelectedEnvironment"/> (the view model saves it).
        /// </summary>
        public event Action<FrontendProject>? ModuleSelectionChanged;

        /// <summary>The modules of the picker's SHARED section (<see cref="FrontendModule.IsShared"/>), A→Z.</summary>
        public List<FrontendModule> SharedModules { get; private set; } = [];

        /// <summary>The other modules (the pages), A→Z: the picker's main list.</summary>
        public List<FrontendModule> PageModules { get; private set; } = [];

        public bool HasSharedModules => SharedModules.Count > 0;

        /// <summary>The picker shows its SHARED section: common-lib and / or shared modules.</summary>
        public bool HasSharedSection => HasCommonLib || HasSharedModules;

        public bool HasModules => Modules.Count > 0;
        public bool IsPickingModules => !BuildAllModules;
        public int ModuleCount => Modules.Count;

        public List<string> SelectedModuleNames => [.. Modules.Where(m => m.IsSelected).Select(m => m.Name)];

        /// <summary>The choice builds something: All, or at least one module checked (or the app has no modules).</summary>
        public bool CanBuildChoice => !HasModules || BuildAllModules || Modules.Any(m => m.IsSelected);

        /// <summary>True when Build has to filter the entries: a choice is on and it leaves at least one module out.</summary>
        public bool IsPartialBuild => HasModules && !BuildAllModules && Modules.Any(m => !m.IsSelected);

        /// <summary>The picker button's text: "All", "3 of 26", "None".</summary>
        public string ModuleSummary
        {
            get
            {
                if (!HasModules) return "–";
                if (BuildAllModules) return "All";
                int selected = Modules.Count(m => m.IsSelected);
                return selected == 0 ? "None" : selected == Modules.Count ? "All" : $"{selected} of {Modules.Count}";
            }
        }

        public string BuildTooltip
        {
            get
            {
                string lib = HasCommonLib && !BuildCommonLib ? " (common-lib is not rebuilt)" : "";
                if (!IsPartialBuild) return (HasModules ? $"Build all {Modules.Count} modules" : "Build") + lib;
                var names = SelectedModuleNames;
                return names.Count == 0
                    ? "No module selected"
                    : $"Build {names.Count} of {Modules.Count} modules: {string.Join(", ", names)}{lib}";
            }
        }

        // The choice that "All" replaced: put back when All is turned off, and what is saved while All is on.
        private (HashSet<string> Names, bool CommonLib)? _choiceBeforeAll;

        // > 0 while several check marks change at once: one notification at the end instead of one per module.
        private int _bulkChange;

        /// <summary>The modules to save: the user's own choice, also while All hides it behind ticks everywhere.</summary>
        public List<string> ChoiceModuleNames => BuildAllModules && _choiceBeforeAll is { } before
            ? [.. Modules.Where(m => before.Names.Contains(m.Name)).Select(m => m.Name)]
            : SelectedModuleNames;

        /// <summary>The common-lib check mark to save (see <see cref="ChoiceModuleNames"/>).</summary>
        public bool ChoiceCommonLib => BuildAllModules && _choiceBeforeAll is { } before ? before.CommonLib : BuildCommonLib;

        public void SetModules(IEnumerable<string> names, IEnumerable<string>? sharedNames = null)
        {
            var shared = new HashSet<string>(sharedNames ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)
            {
                // All is on by default, so a new module starts ticked.
                var module = new FrontendModule(name, shared.Contains(name)) { IsSelected = BuildAllModules };
                module.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(FrontendModule.IsSelected)) SelectionChanged();
                };
                Modules.Add(module);
            }
            SharedModules = [.. Modules.Where(m => m.IsShared)];
            PageModules = [.. Modules.Where(m => !m.IsShared)];
            OnPropertyChanged(nameof(SharedModules));
            OnPropertyChanged(nameof(PageModules));
            OnPropertyChanged(nameof(HasSharedModules));
            OnPropertyChanged(nameof(HasSharedSection));
            OnPropertyChanged(nameof(HasModules));
            OnPropertyChanged(nameof(ModuleCount));
            OnPropertyChanged(nameof(ModuleSummary));
            OnPropertyChanged(nameof(BuildTooltip));
        }

        partial void OnBuildAllModulesChanged(bool value)
        {
            if (value)
            {
                _choiceBeforeAll = ([.. SelectedModuleNames], BuildCommonLib);
                SetChoice(_ => true, commonLib: true);
            }
            else if (_choiceBeforeAll is { } before)
            {
                _choiceBeforeAll = null;
                SetChoice(m => before.Names.Contains(m.Name), before.CommonLib);
            }
            SelectionChanged();
        }

        /// <summary>
        /// Puts a saved choice back (at load, before the view model listens). The check marks are set with All off, then
        /// All is applied, so with All on the saved check marks become the choice that turning All off brings back.
        /// </summary>
        public void RestoreChoice(bool all, IEnumerable<string> modules, bool commonLib)
        {
            var chosen = new HashSet<string>(modules, StringComparer.Ordinal);
            _bulkChange++;
            try
            {
                _choiceBeforeAll = null;
                BuildAllModules = false;
                SetChoice(m => chosen.Contains(m.Name), commonLib);
                BuildAllModules = all;
            }
            finally { _bulkChange--; }
            SelectionChanged();
        }

        private void SetChoice(Func<FrontendModule, bool> isSelected, bool commonLib)
        {
            _bulkChange++;
            try
            {
                foreach (var module in Modules) module.IsSelected = isSelected(module);
                BuildCommonLib = commonLib;
            }
            finally { _bulkChange--; }
        }

        private void SelectionChanged()
        {
            if (_bulkChange > 0) return;
            OnPropertyChanged(nameof(ModuleSummary));
            OnPropertyChanged(nameof(BuildTooltip));
            OnPropertyChanged(nameof(CanBuildChoice));
            ModuleSelectionChanged?.Invoke(this);
        }

        [RelayCommand]
        private void SelectAllModules()
        {
            SetChoice(_ => true, BuildCommonLib);
            SelectionChanged();
        }

        [RelayCommand]
        private void ClearModules()
        {
            SetChoice(_ => false, BuildCommonLib);
            SelectionChanged();
        }

        #endregion
    }
}
