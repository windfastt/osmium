namespace Osmium.Core.Archives;

/// <summary>How <see cref="ZipCreator"/> writes a ZIP file.</summary>
public sealed record ZipOptions
{
    public required string OutputPath { get; init; }
    /// <summary>Replace an existing file at <see cref="OutputPath"/> (only once the new one is complete).</summary>
    public bool Overwrite { get; init; }
    /// <summary>With <see cref="Overwrite"/>: replace the existing file even when files were left out of the new ZIP or
    /// it holds no file. Without it the existing file is kept and the operation fails with the list of what was left out.</summary>
    public bool AllowPartial { get; init; }
    /// <summary>Read the written file back and check every entry before it takes its place.</summary>
    public bool Verify { get; init; } = true;
    /// <summary>Store files that are already compressed (images, video, archives) instead of deflating them.</summary>
    public bool StoreCompressedTypes { get; init; } = true;
    public System.IO.Compression.CompressionLevel Level { get; init; } = System.IO.Compression.CompressionLevel.Optimal;
    public Osmium.Core.Pipeline.PauseGate? Gate { get; init; }
    public Action<ZipProgress>? Progress { get; init; }
}

/// <summary>What a ZIP being made is doing: adding files, or reading the written ZIP back to check it.</summary>
public enum ZipPhase { Writing, Verifying }

/// <summary>Progress of a ZIP being written; <see cref="Current"/> is the file being added, if any.</summary>
public sealed record ZipProgress(long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? Current,
    ZipPhase Phase = ZipPhase.Writing);

/// <summary>What <see cref="ZipCreator.CreateAsync"/> wrote.</summary>
public sealed record ZipResult
{
    public string OutputPath { get; init; } = "";
    public int FilesWritten { get; init; }
    /// <summary>Of <see cref="FilesWritten"/>, stored without compression.</summary>
    public int FilesStored { get; init; }
    /// <summary>Of <see cref="FilesWritten"/>, compressed with Deflate.</summary>
    public int FilesDeflated { get; init; }
    /// <summary>Files that are not in the ZIP because they could not be read, were links, pipes or devices when opened,
    /// or have a name a ZIP file cannot hold safely.</summary>
    public int LeftOutUnreadable { get; init; }
    /// <summary>Files that are not in the ZIP because they changed: after the scan, found when opened (never read), or
    /// while they were read. Each has a line in <see cref="Warnings"/> that says which.</summary>
    public int LeftOutChanged { get; init; }
    /// <summary>Inputs the scan left out (a folder that could not be listed, a path not found, a link, a cloud
    /// placeholder), and inputs that are the ZIP file itself; each has a line in <see cref="Warnings"/>.</summary>
    public int LeftOutSkipped { get; init; }
    public long BytesIn { get; init; }
    public long BytesOut { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public int LeftOut => LeftOutUnreadable + LeftOutChanged + LeftOutSkipped;
}

/// <summary>Writes ZIP files.</summary>
public static class ZipCreator
{
    /// <summary>Writes the scanned files and folders to <see cref="ZipOptions.OutputPath"/>.</summary>
    /// <remarks>
    /// <para>The ZIP is written to <c>&lt;OutputPath&gt;.partial-&lt;random&gt;</c> in the output folder (a new name
    /// for every pass, the output's name cut short where the whole would pass 255 characters), read back
    /// and checked entry by entry (<see cref="ZipOptions.Verify"/>), and only then moved into place; a cancellation or
    /// any failure deletes the partial file this run created and touches nothing else. An existing output is replaced
    /// only by a ZIP from which nothing was left out and that holds at least one file, unless
    /// <see cref="ZipOptions.AllowPartial"/> is set; otherwise it is kept and an <see cref="IOException"/> lists what
    /// was left out. Every folder of the scan is an entry ("dir/"), so
    /// empty folders survive. ZIP files are never encrypted.</para>
    /// <para>A file that cannot be read is left out (<see cref="ZipResult.LeftOutUnreadable"/>), and so is one that is a
    /// link, a pipe or a device when it is opened (links are never followed), one that is no longer the file the scan
    /// saw, one of exactly 4,294,967,295 bytes, and every file and folder whose name would extract somewhere else on
    /// some system or cannot be stored: a part that is "." or "..", a Windows device name, or ends with a dot or a
    /// space, or that holds a control character, '\' or ':', text that is not valid Unicode, or more than 65,535 bytes
    /// of name. An input that is the output file itself (by its path or its file identity) is left out too
    /// (<see cref="ZipResult.LeftOutSkipped"/>, with what the scan skipped). Each such file or folder has a line in
    /// <see cref="ZipResult.Warnings"/>; so does each set of names that differ only in case. A file whose size or
    /// last-write time is no longer the scanned one when it is opened, or changes while it is read, is left out too
    /// (<see cref="ZipResult.LeftOutChanged"/>), and no file is read past its scanned size: the ZIP is written again
    /// without a file that changed while it was read, never with a torn copy. The third time files change while they
    /// are read, the operation fails with <see cref="Osmium.Core.Planning.SourceChangedException"/>.</para>
    /// <para>Progress: while files are added (<see cref="ZipPhase.Writing"/>), <see cref="ZipProgress.Current"/> names
    /// the file being added and BytesDone counts the source bytes read; a file that cannot be read is taken off the
    /// totals. While the finished ZIP is checked (<see cref="ZipPhase.Verifying"/>), Current is null, FilesDone equals
    /// FilesTotal and BytesDone counts the checked bytes from 0 again. Reports come at most every 100 ms, and once at
    /// the end. Writing starts again from 0 after a changed file.</para>
    /// </remarks>
    /// <exception cref="IOException">The output is inside a folder being compressed, or exists and
    /// <see cref="ZipOptions.Overwrite"/> is false, or the only input is the output itself (nothing is written then);
    /// or files were left out and an existing output was kept.</exception>
    /// <exception cref="InvalidDataException">The written ZIP did not verify (nothing is left behind).</exception>
    public static Task<ZipResult> CreateAsync(Osmium.Core.Planning.ScanResult scan, ZipOptions options, CancellationToken ct)
        => CreateAsync(scan, options, null, ct);

    internal static Task<ZipResult> CreateAsync(Osmium.Core.Planning.ScanResult scan, ZipOptions options, Zip.ZipTestHooks? hooks, CancellationToken ct)
        => Task.Run(() => Zip.ZipWriter.Write(scan, options, hooks, ct), ct);
}
