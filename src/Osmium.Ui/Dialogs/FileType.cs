namespace Osmium.Ui.Dialogs;

/// <summary>A file type a picker offers: its name and its patterns ("Osmium archive", ["*.osa"]).</summary>
public sealed record FileType(string Name, IReadOnlyList<string> Patterns)
{
    /// <summary>"Name|*.a;*.b" as the link carries it.</summary>
    public override string ToString() => Name + "|" + string.Join(';', Patterns);

    /// <summary>Reads <see cref="ToString"/>'s form; a text without "|" is a name for every file.</summary>
    public static FileType Parse(string text)
    {
        int bar = text.IndexOf('|');
        return bar < 0 ? new FileType(text, ["*"]) : new FileType(text[..bar], text[(bar + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries));
    }

    public static FileType OsmiumArchive { get; } = new("Osmium archive", ["*.osa"]);
    public static FileType AllFiles { get; } = new("All files", ["*"]);
}
