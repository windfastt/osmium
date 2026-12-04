namespace Osmium.Core.Archives.Foreign.Tar;

/// <summary>
/// What a run does with each entry of a TAR archive, decided in archive order from the listing alone: the check
/// before the start (<see cref="TarSource"/>'s count of what is decoded beyond the selected files) and the run itself
/// feed the same entries through one of these, so both take the same decisions about hard links.
/// </summary>
/// <param name="selected">The entry's path below the destination when the operation chose it; null otherwise.</param>
/// <param name="leftAlone">Chosen entries the sink leaves alone whatever their data: refused, or already there in
/// Skip mode (a hard link by its own name).</param>
/// <param name="writes">Extracting (a test hands hard links on without data, as it reads none for them).</param>
/// <param name="maxCopies">How many entries the extraction writes under one name; it refuses the ones after
/// (<see cref="GuardedExtractor.MaxCopiesOfOneName"/>), counting them as it does here.</param>
/// <param name="wrote">When the listing is not complete: whether the run wrote a file under an archive path, asked of
/// the extraction itself instead of decided here (nothing is counted before the start then).</param>
internal sealed class TarLinks(Func<ForeignEntry, string?> selected, IReadOnlySet<int> leftAlone, bool writes, int maxCopies,
    Func<string, bool>? wrote = null)
{
    internal enum Step
    {
        /// <summary>Not chosen: read through.</summary>
        NotSelected,
        /// <summary>Handed to the sink, which refuses it (also as one name too many) or leaves it as already there,
        /// without reading its data.</summary>
        LeftAlone,
        /// <summary>Handed on with its own data, if any: a file written or tested in the main pass, a folder, a
        /// symbolic link, a hard link in a test, or one naming no file the archive holds before it (refused).</summary>
        HandOn,
        /// <summary>A hard link to a file this run wrote earlier in the main pass (or to such a link): a copy of it.</summary>
        Copy,
        /// <summary>The first hard link to a file the main pass did not write: that file is read by one more pass.</summary>
        SecondPass,
        /// <summary>A later hard link to the file of a <see cref="SecondPass"/> link: a copy of what that link wrote.</summary>
        CopyOfSecondPass,
    }

    /// <param name="Target">For a hard link that is written, the file entry whose data it is; -1 otherwise.</param>
    internal readonly record struct Decision(Step Step, int Target);

    // The last file entry of each archive path so far: what a hard link names.
    private readonly Dictionary<string, int> _files = new(StringComparer.Ordinal);
    // The archive paths written in the main pass so far, each with the file entry whose data is there.
    private readonly Dictionary<string, int> _written = new(StringComparer.Ordinal);
    // Files a SecondPass link already reads.
    private readonly HashSet<int> _served = [];
    // How many entries the extraction took so far for each name below the destination, compared as it compares them.
    private readonly Dictionary<string, int> _copies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The decision for the next entry, in archive order (every entry, chosen or not).</summary>
    public Decision Next(ForeignEntry e)
    {
        string? own = EntryNames.Normalize(e.Path, int.MaxValue, out var n) is null ? n : null;
        if (e.HasData && own is not null) _files[own] = e.Index;
        if (selected(e) is not { } rel) return new(Step.NotSelected, -1);
        if (leftAlone.Contains(e.Index)) return new(Step.LeftAlone, -1);
        if (!writes || e.Type is not (EntryType.File or EntryType.HardLink)) return new(Step.HandOn, -1);
        var d = Decide(e);
        if (d.Step == Step.HandOn && e.Type == EntryType.HardLink) return d;
        // A link left for the second pass is written after the main pass: its name counts then (see Serve).
        if (d.Step == Step.SecondPass)
        {
            _served.Add(d.Target);
            return d;
        }
        if (d.Step == Step.CopyOfSecondPass) return d;
        // A file, or a link with a file to copy, is counted under its name; the extraction refuses the ones after the
        // last it allows before writing anything, so they leave the plan as they are.
        if (!Take(rel)) return new(Step.LeftAlone, -1);
        switch (d.Step)
        {
            case Step.HandOn:
                if (own is not null) _written[own] = e.Index;
                break;
            case Step.Copy:
                // A copy is a file a later link can name, as the extraction records it: a chain copies the same file
                // again. It stands for an earlier entry, so a chain cannot loop.
                if (own is not null && wrote is null) _written[own] = d.Target;
                break;
        }
        return d;
    }

    /// <summary>
    /// After the main pass: the links <see cref="Next"/> left for the second pass, in the order the extraction writes
    /// them (by the file they name, then in archive order), each with whether it is written. Their names count now,
    /// after every name of the main pass. A link copying the file of a <see cref="Step.SecondPass"/> link that was
    /// not written is refused before its name counts, as the extraction refuses it.
    /// </summary>
    public List<(ForeignEntry Link, Decision Decision, bool Taken)> Serve(IEnumerable<(ForeignEntry Link, Decision Decision)> pending)
    {
        var read = new HashSet<int>();
        var served = new List<(ForeignEntry, Decision, bool)>();
        foreach (var (link, d) in pending.OrderBy(p => p.Decision.Target))
        {
            bool taken = (d.Step != Step.CopyOfSecondPass || read.Contains(d.Target)) && (selected(link) is not { } rel || Take(rel));
            if (taken && d.Step == Step.SecondPass) read.Add(d.Target);
            served.Add((link, d, taken));
        }
        return served;
    }

    /// <summary>Counts one more entry under the name <paramref name="rel"/> takes in the destination; false when that
    /// is one more than the extraction allows.</summary>
    private bool Take(string rel)
    {
        if (EntryNames.Normalize(rel, int.MaxValue, out var name) is not null) return true;
        EntryNames.MapForWindows(name!, out var mapped);
        return (_copies[mapped] = _copies.GetValueOrDefault(mapped) + 1) <= maxCopies;
    }

    /// <summary>What the extraction does with a chosen file or hard link it does not leave alone, before its name is
    /// counted; nothing is recorded yet.</summary>
    private Decision Decide(ForeignEntry e)
    {
        if (e.Type != EntryType.HardLink) return new(Step.HandOn, -1);
        if (e.LinkTarget is not { } lt || EntryNames.Normalize(lt, int.MaxValue, out var key) is not null) return new(Step.HandOn, -1);
        if (wrote is not null ? wrote(key!) : _written.ContainsKey(key!)) return new(Step.Copy, wrote is null ? _written[key!] : -1);
        // A link left for the second pass is written after the main pass: a link naming it then names no file.
        if (_files.TryGetValue(key!, out int t)) return new(_served.Contains(t) ? Step.CopyOfSecondPass : Step.SecondPass, t);
        return new(Step.HandOn, -1);
    }
}
