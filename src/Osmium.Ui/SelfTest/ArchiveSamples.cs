using System.IO.Hashing;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

namespace Osmium.Ui.SelfTest;

/// <summary>
/// Archives the Archives page's self-test steps and headless tests open: a small nested archive made the way the app
/// makes archives, and large synthetic ones written directly (many entries sharing one small block).
/// </summary>
internal static class ArchiveSamples
{
    /// <summary>The names of the nested archive's top level, folders first.</summary>
    public static readonly string[] NestedTop = ["docs", "empty", "src", "Überblick 日本語.txt", "file10.txt", "file2.txt", "report (2).txt", "report.txt", "setup.exe"];

    /// <summary>
    /// The nested archive: docs/ (a readme, img/ with three PNG-named files), src/a/b/c/, an empty folder, report.txt
    /// and report (2).txt, file2.txt and file10.txt, a non-ASCII name and a setup.exe stub of text bytes.
    /// </summary>
    public static async Task<string> NestedAsync(string dir, CancellationToken ct, string name = "nested.osa")
    {
        string src = Path.Combine(dir, "nested-source");
        if (Directory.Exists(src)) Directory.Delete(src, recursive: true);
        void Write(string text, params string[] parts)
        {
            string path = Path.Combine([src, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        Write("Read me first.\n", "docs", "readme.txt");
        Write(new string('p', 1200), "docs", "img", "photo1.png");
        Write(new string('q', 2400), "docs", "img", "photo2.png");
        Write(new string('r', 3600), "docs", "img", "photo10.png");
        Write("namespace A.B.C;\n", "src", "a", "b", "c", "code.cs");
        Directory.CreateDirectory(Path.Combine(src, "empty"));
        Write("The quarterly report.\n", "report.txt");
        Write("The quarterly report, second copy.\n", "report (2).txt");
        Write("two\n", "file2.txt");
        Write("ten\n", "file10.txt");
        Write("Zusammenfassung und Übersicht.\n", "Überblick 日本語.txt");
        Write("MZ this is only text, not a program.\n", "setup.exe");
        var inputs = Directory.EnumerateFileSystemEntries(src).ToList();
        var scan = Scanner.Scan(inputs, null, ct);
        var plan = await new Planner(new PlanOptions { Profile = Profile.ByName("balanced"), MemoryBudget = 1L << 30, Threads = 2 }).BuildAsync(scan, ct);
        string output = Path.Combine(dir, name);
        if (File.Exists(output)) File.Delete(output);
        return (await ArchiveBuilder.BuildAsync(plan, new BuildOptions { OutputPath = output, MemoryBudget = 1L << 30, Threads = 2 }, ct)).Path;
    }

    /// <summary>An archive of the given file names, every one holding the same few bytes from one shared block.</summary>
    public static string Synthetic(string path, IEnumerable<string> names, IEnumerable<string>? folders = null)
    {
        var data = "same small content\n"u8.ToArray();
        if (File.Exists(path)) File.Delete(path);
        using var w = new OsaWriter(path);
        var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), data, CodecContext.None);
        int frame = w.WriteBlock(desc, BlockBody.Hash128(data), payload, data.Length);
        var hash = XxHash128.HashToUInt128(data);
        var when = new DateTime(2026, 11, 2, 9, 30, 0, DateTimeKind.Utc);
        var entries = new List<ArchiveEntry>();
        foreach (var f in folders ?? []) entries.Add(new ArchiveEntry { Path = f, Kind = EntryKind.Directory, ModifiedUtc = when });
        foreach (var n in names)
            entries.Add(new ArchiveEntry { Path = n, Kind = EntryKind.File, Size = data.Length, Segments = [new Segment(frame, 0, data.Length)], Hash = hash, ModifiedUtc = when });
        w.Finish(entries);
        w.Commit(overwrite: true);
        return path;
    }

    /// <summary>100,000 files in 1,000 folders of 100 ("d0042/file0042-07.txt").</summary>
    public static string Spread(string path) =>
        Synthetic(path, Enumerable.Range(0, 100_000).Select(i => $"d{i / 100:D4}/file{i:D6}.txt"));

    /// <summary>100,000 files in one folder ("all/file000123.txt").</summary>
    public static string Flat(string path) =>
        Synthetic(path, Enumerable.Range(0, 100_000).Select(i => $"all/file{i}.txt"));

    /// <summary>10,000 sibling folders with one file each, and a chain of folders 60 deep (the reader's path depth limit
    /// is 64) ending in one file.</summary>
    public static string WideAndDeep(string path, int depth = 60)
    {
        string chain = string.Join('/', Enumerable.Range(0, depth).Select(i => "level" + i));
        var names = Enumerable.Range(0, 10_000).Select(i => $"wide/sib{i}/one.txt").Append(chain + "/leaf.txt");
        return Synthetic(path, names);
    }
}
