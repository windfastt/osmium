using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Osmium.Desktop.Jobs;

namespace Osmium.Desktop.Link;

/// <summary>
/// Keeps every message on the link within its size whatever the data: each field is capped in bytes
/// (<see cref="LinkProtocol.Cap"/>), a job snapshot carries at most <see cref="LinkProtocol.MaxLeftOutLines"/> left-out
/// lines, and every list of the state is split into pages of at most <see cref="LinkProtocol.MaxPage"/> bytes. Names
/// come from archives (a ZIP name can be 65,535 bytes) and a session's log grows, so without these a hostile archive or
/// a long session could make the state too large to send.
/// </summary>
public static class LinkLimits
{
    /// <summary>A job snapshot as the link carries it: fields capped, no log (it comes through a job-log request, in
    /// pages), and at most 200 left-out lines of at most 1 KiB each, followed by a line with the count of the rest.</summary>
    public static JobSnapshot Cap(JobSnapshot j)
    {
        var details = j.LeftOutDetails;
        if (details.Count > 0)
        {
            var lines = details.Take(LinkProtocol.MaxLeftOutLines).Select(l => LinkProtocol.Cap(l, LinkProtocol.MaxLeftOutLine)).ToList();
            if (details.Count > LinkProtocol.MaxLeftOutLines)
                lines.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"… and {details.Count - LinkProtocol.MaxLeftOutLines:N0} more (the job's log lists them)"));
            details = lines;
        }
        return j with
        {
            Name = Name(j.Name),
            Phase = Name(j.Phase),
            Detail = NameOrNull(j.Detail),
            Error = j.Error is null ? null : LinkProtocol.Cap(j.Error, LinkProtocol.MaxLogMessage),
            Output = NameOrNull(j.Output),
            Log = [],
            LeftOutDetails = details,
        };
    }

    /// <summary>A log entry with its message capped.</summary>
    public static LogEntry Cap(LogEntry e) => e with { Message = LinkProtocol.Cap(e.Message, LinkProtocol.MaxLogMessage) };

    public static StagingItem Cap(StagingItem s) => s with { Id = Name(s.Id), Archive = Name(s.Archive), Description = Name(s.Description) };

    public static WatchFolderState Cap(WatchFolderState w) =>
        w with { Folder = Name(w.Folder), Status = Name(w.Status), LastError = NameOrNull(w.LastError) };

    /// <summary>A name, path or short text capped at <see cref="LinkProtocol.MaxName"/> bytes.</summary>
    public static string Name(string s) => LinkProtocol.Cap(s, LinkProtocol.MaxName);

    private static string? NameOrNull(string? s) => s is null ? null : Name(s);

    /// <summary>
    /// Splits <paramref name="items"/> into pages of at most <see cref="LinkProtocol.MaxPage"/> bytes of items (at least
    /// one item per page; capped items are far smaller than a page). <paramref name="make"/> gets the items, the page's
    /// number from 0 and whether it is the last. An empty list
    /// is one empty last page, so the window always learns that the part is complete.
    /// </summary>
    public static IEnumerable<TPage> Pages<TItem, TPage>(IReadOnlyList<TItem> items, Func<IReadOnlyList<TItem>, int, bool, TPage> make)
        where TPage : PagedPart
    {
        var info = (JsonTypeInfo<TItem>)LinkJson.Default.GetTypeInfo(typeof(TItem))!;
        var page = new List<TItem>();
        int bytes = 0, number = 0;
        for (int i = 0; i < items.Count; i++)
        {
            int size = JsonSerializer.SerializeToUtf8Bytes(items[i], info).Length + 1;
            if (page.Count > 0 && bytes + size > LinkProtocol.MaxPage)
            {
                yield return make(page, number++, false);
                page = [];
                bytes = 0;
            }
            page.Add(items[i]);
            bytes += size;
        }
        yield return make(page, number, true);
    }
}

/// <summary>
/// Turns the job manager's snapshots into the link's job messages: a job whose state changed (queued, running, paused,
/// finished, failed, canceled) is sent whole at once and never coalesced away; a running job whose progress changed
/// sends only its progress fields, at most once per <see cref="Changes"/> call (the caller calls it at most ten times a
/// second, so the latest wins). Not thread-safe: the tray calls it on its one thread.
/// </summary>
public sealed class JobFeed
{
    private readonly Dictionary<Guid, JobSnapshot> _sent = [];

    /// <summary>The messages that bring the window from what was sent last to <paramref name="now"/>.</summary>
    public IReadOnlyList<LinkMessage> Changes(IReadOnlyList<JobSnapshot> now)
    {
        var messages = new List<LinkMessage>();
        foreach (var j in now)
        {
            if (!_sent.TryGetValue(j.Id, out var last) || last.State != j.State || last.Error != j.Error || last.Output != j.Output
                || last.LeftOut != j.LeftOut || last.Recycle != j.Recycle)
                messages.Add(new JobChanged(LinkLimits.Cap(j)));
            else if (last.Fraction != j.Fraction || last.BytesIn != j.BytesIn || last.BytesOut != j.BytesOut || last.BytesTotal != j.BytesTotal
                || last.Phase != j.Phase || last.Detail != j.Detail)
                messages.Add(new JobProgress(j.Id, LinkLimits.Name(j.Phase), j.Fraction, j.BytesIn, j.BytesOut, j.BytesTotal, j.Elapsed, j.Eta,
                    j.Detail is null ? null : LinkLimits.Name(j.Detail)));
            else continue;
            _sent[j.Id] = j;
        }
        return messages;
    }

    /// <summary>Records <paramref name="jobs"/> as sent whole (the state on connect).</summary>
    public void Sent(IReadOnlyList<JobSnapshot> jobs)
    {
        _sent.Clear();
        foreach (var j in jobs) _sent[j.Id] = j;
    }
}
