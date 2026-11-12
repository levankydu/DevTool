using CommunityToolkit.Mvvm.ComponentModel;

namespace PathwayDevTool.Models
{
    /// <summary>
    /// One module of a frontend app: a folder under <c>src/</c> with its own <c>app.ts</c> / <c>app.js</c>, which the
    /// app's Vite config turns into one entry. <see cref="Name"/> is the entry name (<c>news</c>, <c>syscon/phone</c>).
    /// </summary>
    public partial class FrontendModule : ObservableObject
    {
        public FrontendModule(string name, bool isShared = false)
        {
            Name = name;
            IsShared = isShared;
        }

        public string Name { get; }

        /// <summary>
        /// Not a page of its own: a piece that is built to be embedded in the .cshtml pages (Web Staff's <c>user</c>,
        /// <c>groups</c>, …). Display only: the picker lists these in the SHARED section, beside common-lib.
        /// </summary>
        public bool IsShared { get; }

        [ObservableProperty]
        private bool isSelected;
    }
}
