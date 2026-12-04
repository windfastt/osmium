namespace Osmium.Core.Archives.Foreign.Tar;

/// <summary>
/// What a run does with each entry of a TAR archive, decided in archive order from the listing alone: the check
/// before the start (<see cref="TarSource"/>'s count of what is decoded beyond the selected files) and the run itself
/// feed the same entries through one of these, so both take the same decisions about hard links.
/// </summary>
/// <param name="selected">Whether the operation chose the entry.</param>
/// <param name="leftAlone">Chosen entries the sink leaves alone whatever their data: refused, or already there in
/// Skip mode (a hard link by its own name).</param>
/// <param name="writes">Extracting (a test hands hard links on without data, as it reads none for them).</param>
/// <param name="wrote">When the listing is not complete: whether the run wrote a file under an archive path, asked of
/// the extraction itself instead of decided here (nothing is counted before the start then).</param>
internal sealed class TarLinks(Func<ForeignEntry, bool> selected, IReadOnlySet<int> leftAlone, bool writes, Func<string, bool>? wrote = null)
{
    internal enum Step
    {
        /// <summary>Not chosen: read through.</summary>
        NotSelected,
        /// <summary>Handed to the sink, which refuses it or leaves it as already there without reading its data.</summary>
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

    /// <summary>The decision for the next entry, in archive order (every entry, chosen or not).</summary>
    public Decision Next(ForeignEntry e)
    {
        string? own = EntryNames.Normalize(e.Path, int.MaxValue, out var n) is null ? n : null;
        if (e.HasData && own is not null) _files[own] = e.Index;
        if (!selected(e)) return new(Step.NotSelected, -1);
        if (leftAlone.Contains(e.Index)) return new(Step.LeftAlone, -1);
        if (!writes || e.Type != EntryType.HardLink)
        {
            if (writes && e.HasData && own is not null) _written[own] = e.Index;
            return new(Step.HandOn, -1);
        }
        if (e.LinkTarget is not { } lt || EntryNames.Normalize(lt, int.MaxValue, out var key) is not null) return new(Step.HandOn, -1);
        if (wrote is not null ? wrote(key!) : _written.ContainsKey(key!))
        {
            int source = wrote is null ? _written[key!] : -1;
            // A copy is a file a later link can name, as the extraction records it: a chain copies the same file
            // again. It stands for an earlier entry, so a chain cannot loop.
            if (own is not null && wrote is null) _written[own] = source;
            return new(Step.Copy, source);
        }
        // A link left for the second pass is written after the main pass: a link naming it then names no file.
        if (_files.TryGetValue(key!, out int t)) return new(_served.Add(t) ? Step.SecondPass : Step.CopyOfSecondPass, t);
        return new(Step.HandOn, -1);
    }
}
