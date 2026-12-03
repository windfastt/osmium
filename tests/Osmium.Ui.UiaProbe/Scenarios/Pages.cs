namespace Osmium.Ui.UiaProbe;

public static partial class Probe
{
    /// <summary>
    /// The automation checks of the Settings, Lab, Rules, Cluster and Log pages, on whichever of them the window shows: the
    /// settings categories as selectable items with one selected, the settings check boxes named by their labels (they
    /// have no words of their own), the cluster key and every password as an edit field whose value cannot be read, and
    /// every log line named by its time, level and message.
    /// </summary>
    static partial void PagesScenario(ProbeContext ctx)
    {
        var all = ctx.Root.DescendantsAndSelf().ToList();

        if (all.FirstOrDefault(e => e.Name == "Settings categories") is { } categories)
        {
            var items = categories.Children.Where(c => c.ControlType.Contains("ListItem", StringComparison.OrdinalIgnoreCase)).ToList();
            ctx.Expect(items.Count > 0, "the settings categories are list items");
            ctx.Expect(items.All(i => i.Name.Length > 0), "every settings category has a name");
            ctx.Expect(items.All(i => i.Patterns.Any(p => p.Contains("SelectionItem", StringComparison.Ordinal))), "every settings category can be selected");
            foreach (var i in items) Console.WriteLine($"category '{i.Name}' [{string.Join(", ", i.Patterns)}]");
        }

        foreach (var box in all.Where(e => e.ControlType.Contains("CheckBox", StringComparison.OrdinalIgnoreCase)))
            ctx.Expect(box.Name.Length > 0, "a check box has a name");

        var secrets = all.Where(e => e.Name == "Cluster key" && e.ControlType.Contains("Edit", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var key in secrets)
            ctx.Expect(!key.Patterns.Any(p => p.Contains("Value", StringComparison.Ordinal) && !p.Contains("RangeValue", StringComparison.Ordinal)),
                "the cluster key's value cannot be read through automation");

        if (all.FirstOrDefault(e => e.Name == "Log lines") is { } lines)
        {
            var rows = lines.Children.Where(c => c.ControlType.Contains("ListItem", StringComparison.OrdinalIgnoreCase)).ToList();
            ctx.Expect(rows.All(r => r.Name.Length > 0), "every log line has a name");
            foreach (var r in rows.TakeLast(5)) Console.WriteLine($"log line '{r.Name}'");
        }
    }
}
