namespace Osmium.Ui.UiaProbe;

public static partial class Probe
{
    /// <summary>
    /// The Archives page's automation checks, on the window the self-test left with the nested archive open in docs: the
    /// folder tree and its items, the file list with its rows and cells, the path bar's segments, the search box and the
    /// selection summary, each found by name and pattern.
    /// </summary>
    static partial void ArchivesScenario(ProbeContext ctx)
    {
        var all = ctx.Root.DescendantsAndSelf().ToList();

        var tree = all.FirstOrDefault(e => e.Name == "Folders in the archive");
        ctx.Expect(tree is not null, "Archives: the folder tree is named 'Folders in the archive'");
        ctx.Expect(tree?.Patterns.Contains("Selection") == true, "Archives: the folder tree offers the Selection pattern");
        var docs = tree?.DescendantsAndSelf().FirstOrDefault(e => e.ControlType == "TreeItem" && e.Name == "docs");
        ctx.Expect(docs is not null, "Archives: the tree item 'docs' is there");
        ctx.Expect(docs?.Patterns.Contains("ExpandCollapse") == true, "Archives: tree items offer ExpandCollapse");

        var list = all.FirstOrDefault(e => e.Name == "Files in docs");
        ctx.Expect(list is not null, "Archives: the file list is named 'Files in docs'");
        ctx.Expect(list?.Patterns.Contains("Selection") == true, "Archives: the file list offers the Selection pattern");
        var rows = list?.DescendantsAndSelf().Where(e => e.ControlType == "ListItem").ToList() ?? [];
        ctx.Expect(rows.Any(r => r.Name.StartsWith("img", StringComparison.Ordinal)), "Archives: the row 'img' is named by its cells");
        var readme = rows.FirstOrDefault(r => r.Name.StartsWith("readme.txt", StringComparison.Ordinal));
        ctx.Expect(readme is not null, "Archives: the row 'readme.txt' is named by its cells");
        ctx.Expect(readme?.Patterns.Contains("SelectionItem") == true, "Archives: rows offer SelectionItem");
        ctx.Expect(readme?.DescendantsAndSelf().Any(c => c.ControlType == "Text" && c.Name == "15 bytes") == true,
            "Archives: the Size cell of readme.txt reads '15 bytes'");

        ctx.Expect(all.Any(e => e.Name == "Path in the archive"), "Archives: the path bar is named 'Path in the archive'");
        ctx.Expect(ctx.Find("Go to nested.osa", "Button") is not null, "Archives: the path bar's first segment is 'Go to nested.osa'");
        ctx.Expect(ctx.Find("Go to docs", "Button") is not null, "Archives: the path bar's last segment is 'Go to docs'");

        ctx.Expect(ctx.Find("Search the archive", "Edit") is not null, "Archives: the search box is named 'Search the archive'");
        var summary = all.FirstOrDefault(e => e.ControlType == "Text" && e.Name.EndsWith("in this folder", StringComparison.Ordinal))
            ?? all.FirstOrDefault(e => e.ControlType == "Text" && (e.Name.StartsWith("Copied ", StringComparison.Ordinal) || e.Name.StartsWith("Ready: ", StringComparison.Ordinal) || e.Name.Contains(" selected", StringComparison.Ordinal)));
        ctx.Expect(all.Any(e => e.Name == "2 items in this folder"),
            $"Archives: the selection summary reads '2 items in this folder'{(summary is null ? "" : $" (it reads '{summary.Name}')")}");
        ctx.Expect(ctx.Find("More actions", "Button") is not null, "Archives: the More button is named");
    }
}
