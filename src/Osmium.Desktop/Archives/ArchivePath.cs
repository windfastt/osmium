namespace Osmium.Desktop.Archives;

/// <summary>
/// How an entry's stored name is shown in the archive browser: the same display rule as extraction ('\' becomes '/',
/// leading "./" goes, "." and empty components go), and which names extraction refuses because they would leave the
/// destination (absolute, drive, network and ".." paths). Those are listed in a pseudo-folder of their own.
/// </summary>
public static class ArchivePath
{
    /// <summary>"docs\\img\\a.png" → "docs/img/a.png"; "./a//b/./c" → "a/b/c"; "" or "./" → "".</summary>
    public static string Normalise(string stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        string s = stored.Replace('\\', '/');
        if (s.IndexOf("/.", StringComparison.Ordinal) < 0 && s.IndexOf("//", StringComparison.Ordinal) < 0
            && !s.StartsWith('.') && !s.StartsWith('/') && !s.EndsWith('/'))
            return s; // the common case: already clean, no copy
        var parts = new List<string>();
        foreach (var part in s.Split('/'))
            if (part.Length > 0 && part != ".") parts.Add(part);
        return string.Join('/', parts);
    }

    /// <summary>
    /// Why extraction refuses this name, or null when it does not: an absolute path ("/etc/x"), a drive ("C:x",
    /// "C:\\x"), a network path ("\\\\host\\share") or a ".." component.
    /// </summary>
    public static string? IsUnsafe(string stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        string s = stored.Replace('\\', '/');
        if (s.StartsWith("//", StringComparison.Ordinal)) return "a network path";
        if (s.StartsWith('/')) return "an absolute path";
        if (s.Length >= 2 && char.IsAsciiLetter(s[0]) && s[1] == ':') return "a path with a drive letter";
        foreach (var part in s.Split('/'))
            if (part == "..") return "'..' in the path";
        return null;
    }

    /// <summary>The last component of a normalised path ("docs/a.txt" → "a.txt").</summary>
    public static string NameOf(string normalised)
    {
        int slash = normalised.LastIndexOf('/');
        return slash < 0 ? normalised : normalised[(slash + 1)..];
    }

    /// <summary>The folder of a normalised path ("docs/img/a.png" → "docs/img"; "a.txt" → "").</summary>
    public static string FolderOf(string normalised)
    {
        int slash = normalised.LastIndexOf('/');
        return slash < 0 ? "" : normalised[..slash];
    }

    /// <summary>The extension of a name, lower case with the dot, after trailing dots and spaces are trimmed (".txt");
    /// empty when it has none.</summary>
    public static string ExtensionOf(string name)
    {
        string trimmed = name.TrimEnd('.', ' ');
        int dot = trimmed.LastIndexOf('.');
        return dot <= 0 || dot == trimmed.Length - 1 ? "" : trimmed[dot..].ToLowerInvariant();
    }
}
