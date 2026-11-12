using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Ui;

namespace PathwayDevTool.Views;

/// <summary>
/// The modules to build for one frontend, opened modal from its Modules button (Frontend page). The check boxes are bound to
/// the <see cref="FrontendProject"/> itself, so the card and the saved <c>frontend-modules.json</c> follow every click.
/// Save keeps the choice; Cancel, Esc and the title bar's close button restore the one taken when the window opened, through
/// <see cref="FrontendProject.RestoreChoice"/>. The window only chooses: building stays the card's Build button.
/// </summary>
public partial class ModulePickerWindow : Window
{
    private readonly FrontendProject? _project;
    private readonly (bool All, List<string> Modules, bool CommonLib) _before;
    private bool _saved;

    // For the XAML previewer only.
    public ModulePickerWindow() => InitializeComponent();

    public ModulePickerWindow(FrontendProject project) : this()
    {
        _project = project;
        _before = (project.BuildAllModules, project.ChoiceModuleNames, project.ChoiceCommonLib);

        DataContext = project;
        Title = $"Modules · {project.Name}";

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowChrome.ApplyTitleBar(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (_project != null && !_saved)
            _project.RestoreChoice(_before.All, _before.Modules, _before.CommonLib);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        _saved = true;
        Close();
    }
}
