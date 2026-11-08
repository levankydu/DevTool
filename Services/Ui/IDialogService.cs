namespace PathwayDevTool.Services.Ui;

public enum MessageIcon { Info, Warning, Error, Question, Success }

public interface IDialogService
{
    Task<string?> OpenFolderAsync(string title);
    Task<string?> OpenFileAsync(string title, string filterName, string patterns, string startPath);
    Task ShowMessageAsync(string message, string title, MessageIcon icon = MessageIcon.Info);
    Task<bool> ConfirmAsync(string message, string title);
}
