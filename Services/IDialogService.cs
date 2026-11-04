namespace PathwayDevTool.Services;

public enum MessageIcon { Info, Warning, Error }

public interface IDialogService
{
    Task<string?> OpenFolderAsync(string title);
    Task ShowMessageAsync(string message, string title, MessageIcon icon = MessageIcon.Info);
    Task<bool> ConfirmAsync(string message, string title);
}
