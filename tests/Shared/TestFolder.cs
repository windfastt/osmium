namespace Osmium.Testing;

/// <summary>
/// The tests' temporary folders. <see cref="Create"/> makes a new folder with a name the system picks and has never
/// given out, never one that already exists; <see cref="Delete"/> removes one even when it holds read-only files, and
/// never lets an error of its own fail the test that used it. Every test project compiles this file.
/// </summary>
internal static class TestFolder
{
    /// <summary>A new, empty folder in the system's temporary folder, its name starting with <paramref name="prefix"/>.</summary>
    public static string Create(string prefix) => Directory.CreateTempSubdirectory(prefix).FullName;

    /// <summary>
    /// Removes <paramref name="path"/> and what it holds. Read-only files (an extracted desktop.ini, say) cannot be
    /// deleted on Windows until the attribute is cleared: on an access error it clears the attributes and tries once
    /// more. Links are removed, never followed. What still cannot be removed (a file another process holds open) is
    /// left for the system's cleanup of its temporary folder.
    /// </summary>
    public static void Delete(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
                };
                foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", options))
                    File.SetAttributes(entry, FileAttributes.Normal);
                File.SetAttributes(path, FileAttributes.Directory);
                Directory.Delete(path, recursive: true);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
        }
    }
}
