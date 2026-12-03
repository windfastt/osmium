using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Osmium.Ui.Dialogs;

namespace Osmium.Ui;

/// <summary>
/// Message dialogs and file pickers. Every method is called on the UI thread (except <see cref="AskFromWorker"/>)
/// and never blocks it. Under <see cref="Unattended"/> (the self-test and headless tests) a message is reported to it
/// and answered No (or Cancel) without showing anything.
/// </summary>
public static class Ui
{
    /// <summary>Set by the self-test and tests: receives each message's text instead of showing it; questions answer No.</summary>
    public static Action<string>? Unattended { get; set; }

    /// <summary>Tests: replaces the storage provider a picker uses (the fake sees the owner it was given).</summary>
    internal static Func<TopLevel, IStorageProvider>? StorageProviderOverride { get; set; }

    /// <summary>Information with OK.</summary>
    public static Task InfoAsync(string text, string title = "Osmium") => ShowAsync(MessageKind.Info, text, title, null, null, false);

    /// <summary>An error with OK; <paramref name="path"/>, when given, is shown on its own line and wraps only after a
    /// separator.</summary>
    public static Task ErrorAsync(string text, string title = "Osmium", string? path = null) => ShowAsync(MessageKind.Error, text, title, null, null, false, path);

    /// <summary>A Yes/No question; <b>No</b> is the default and Esc answers it. True only for Yes.</summary>
    public static Task<bool> ConfirmAsync(string text, string title = "Osmium") => ShowAsync(MessageKind.Question, text, title, "Yes", "No", false);

    /// <summary>A question with the caller's two words; <paramref name="no"/> is the default unless
    /// <paramref name="yesIsDefault"/>. True only for <paramref name="yes"/>.</summary>
    public static Task<bool> AskAsync(string text, string yes, string no, string title = "Osmium", bool yesIsDefault = false) =>
        ShowAsync(MessageKind.Warning, text, title, yes, no, yesIsDefault);

    /// <summary><see cref="AskAsync"/> from another thread: posts to the UI thread and waits for the answer. Throws
    /// <see cref="InvalidOperationException"/> on the UI thread.</summary>
    public static bool AskFromWorker(string text, string yes, string no, string title = "Osmium", bool yesIsDefault = false)
    {
        if (Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("AskFromWorker was called on the UI thread.");
        return Dispatcher.UIThread.InvokeAsync(() => AskAsync(text, yes, no, title, yesIsDefault)).GetAwaiter().GetResult();
    }

    /// <summary>The dialog <see cref="InfoAsync"/> and the others would show, unshown (tests).</summary>
    internal static MessageDialog BuildMessage(MessageKind kind, string text, string title, string? yes, string? no, bool yesIsDefault = false, string? path = null) =>
        new(kind, text, title, yes, no, yesIsDefault, path);

    private static async Task<bool> ShowAsync(MessageKind kind, string text, string title, string? yes, string? no, bool yesIsDefault, string? path = null)
    {
        if (Unattended is { } report)
        {
            report(path is null ? text : text + " " + path);
            return false;
        }
        var dialog = BuildMessage(kind, text, title, yes, no, yesIsDefault, path);
        await dialog.ShowModalAsync();
        return dialog.Answer;
    }

    // ------------------------------------------------------------------ pickers

    /// <summary>The save picker; null when cancelled. Owned by the active Osmium window, or by a hidden owner created for
    /// it when none is open (and disposed afterwards).</summary>
    public static Task<string?> PickSaveFileAsync(string title, string? suggestedName, IReadOnlyList<FileType> fileTypes) =>
        WithOwnerAsync(async p => (await p.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title, SuggestedFileName = suggestedName, FileTypeChoices = Types(fileTypes),
        }))?.TryGetLocalPath());

    /// <summary>The folder picker; null when cancelled.</summary>
    public static Task<string?> PickFolderAsync(string title) =>
        WithOwnerAsync(async p => (await p.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false }))
            .Select(f => f.TryGetLocalPath()).FirstOrDefault(f => f is not null));

    /// <summary>The open picker; empty when cancelled.</summary>
    public static async Task<IReadOnlyList<string>> PickFilesAsync(string title, IReadOnlyList<FileType> fileTypes, bool multiple) =>
        await WithOwnerAsync<IReadOnlyList<string>>(async p => (await p.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = multiple, FileTypeFilter = Types(fileTypes),
        })).Select(f => f.TryGetLocalPath()).OfType<string>().ToList()) ?? [];

    private static List<FilePickerFileType>? Types(IReadOnlyList<FileType> types) =>
        types.Count == 0 ? null : types.Select(t => new FilePickerFileType(t.Name) { Patterns = t.Patterns }).ToList();

    private static async Task<T?> WithOwnerAsync<T>(Func<IStorageProvider, Task<T?>> pick)
    {
        if (Unattended is not null) return default;
        Window? owner = ThemedDialog.ActiveOwner(), hidden = null;
        if (owner is null)
        {
            hidden = new Window
            {
                Width = 1, Height = 1, ShowInTaskbar = false, Topmost = true, Opacity = 0, CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, WindowDecorations = WindowDecorations.None,
            };
            hidden.Show();
            owner = hidden;
        }
        try
        {
            var provider = StorageProviderOverride?.Invoke(owner) ?? owner.StorageProvider;
            return await pick(provider);
        }
        finally { hidden?.Close(); }
    }
}
