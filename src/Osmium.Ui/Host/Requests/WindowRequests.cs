using Avalonia.Controls.ApplicationLifetimes;
using Osmium.Desktop.Link;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Pages;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Host.Requests;

/// <summary>
/// The tray process's requests to this window process: pages, questions, password prompts and pickers. They are shown
/// one at a time, first in first out, each naming its job or archive in its title, through the kit's dialogs and
/// pickers, without a main window when none is open. Runs on the UI thread.
/// </summary>
internal sealed class WindowRequests(HostLink host)
{
    private readonly Queue<LinkMessage> _queue = new();
    private bool _busy;

    /// <summary>Requests waiting or being shown (the linger never ends while one is).</summary>
    public int Pending => _queue.Count + (_busy ? 1 : 0);

    /// <summary>Queues a request from the tray; requests are handled in the order they arrived.</summary>
    public void Enqueue(LinkMessage request)
    {
        if (request is Heartbeat) { _ = host.ReplyAsync(request, new HeartbeatReply()); return; }
        _queue.Enqueue(request);
        if (!_busy) _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        _busy = true;
        try
        {
            while (_queue.TryDequeue(out var request))
            {
                LinkMessage? reply;
                try { reply = await HandleAsync(request); }
                catch (Exception e) when (e is IOException or InvalidOperationException)
                {
                    AppLog.Warn($"A request from Osmium could not be shown ({LinkCodec.KindOf(request)}): {e.Message}");
                    reply = SafeOutcome(request);
                }
                if (reply is not null) await host.ReplyAsync(request, reply);
            }
        }
        finally { _busy = false; }
    }

    /// <summary>The answer a request gets when it cannot be shown: the default that writes nothing.</summary>
    internal static LinkMessage? SafeOutcome(LinkMessage request) => request switch
    {
        AskQuestion => new AskQuestionReply(false),
        AskPasswordRequest => new PasswordAnswer(null),
        PickRequest => new PickReply([]),
        UnsavedPagesRequest or RunningOperationsRequest => new NamesReply([]),
        _ => null,
    };

    private async Task<LinkMessage?> HandleAsync(LinkMessage request)
    {
        switch (request)
        {
            case ShowPage s:
                host.ShowMain(s.Page);
                return new Done();
            case OpenArchive o:
                host.ShowMain(PageNames.Archives);
                await host.EnsureMain().Page<ArchivesPage>(PageNames.Archives).OpenArchiveAsync(o.Path);
                return new Done();
            case AddPaths a:
                host.ShowMain(PageNames.Compress);
                host.EnsureMain().Page<CompressPage>(PageNames.Compress).AddPaths(a.Paths);
                return new Done();
            case AskQuestion q:
                return new AskQuestionReply(await Ui.AskAsync(q.Text, q.Yes, q.No, q.Title, q.YesIsDefault));
            case AskPasswordRequest p:
                return new PasswordAnswer(await Passwords.PasswordDialog.AskAsync(p.Prompt, p.Confirm, p.Retry));
            case PickRequest p:
                var types = p.FileTypes.Select(FileType.Parse).ToList();
                return new PickReply(p.Kind switch
                {
                    PickKind.SaveFile => await Ui.PickSaveFileAsync(p.Title, p.SuggestedName, types) is { } f ? [f] : [],
                    PickKind.Folder => await Ui.PickFolderAsync(p.Title) is { } d ? [d] : [],
                    _ => await Ui.PickFilesAsync(p.Title, types, p.Multiple),
                });
            case UnsavedPagesRequest:
                return new NamesReply(host.Main?.PagesWithUnsavedChanges() ?? []);
            case RunningOperationsRequest:
                return new NamesReply([]);
            case ExitWindow:
                if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
                return null;
            default:
                AppLog.Warn("An unknown request from Osmium was ignored: " + LinkCodec.KindOf(request));
                return null;
        }
    }
}
