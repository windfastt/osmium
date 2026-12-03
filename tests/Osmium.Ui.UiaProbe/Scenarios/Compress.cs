namespace Osmium.Ui.UiaProbe;

public static partial class Probe
{
    /// <summary>The Compress page's automation checks, on the window the self-test leaves (Compress, sample files, .osa):
    /// the list, the format as radio buttons, the path box, Encrypt and Compress are found by name, and no password
    /// field anywhere offers its value. (The password dialog itself is checked headless: the probe reads the window it
    /// is given and opens nothing.)</summary>
    static partial void CompressScenario(ProbeContext ctx)
    {
        ctx.Expect(ctx.Find("Files and folders to compress", "List") is not null, "the Compress page's list");
        foreach (var format in new[] { "Osmium archive (.osa)", "ZIP file" })
            ctx.Expect(ctx.Find(format, "RadioButton") is not null, $"the format \"{format}\" as a radio button");
        ctx.Expect(ctx.Find("Save as", "Edit") is { } box && box.Patterns.Any(p => p.Contains("Value", StringComparison.Ordinal)), "the Save as box with its value");
        ctx.Expect(ctx.Find("Encrypt with a password", "CheckBox") is not null, "Encrypt");
        ctx.Expect(ctx.Find("Compress", "Button") is { } b && b.Patterns.Any(p => p.Contains("Invoke", StringComparison.Ordinal)), "the Compress button");
        ctx.Expect(ctx.Root.DescendantsAndSelf().Any(e => e.Name.StartsWith("Profile: ", StringComparison.Ordinal) && e.ControlType == "Button"), "the profile button names the profile");
        foreach (var secret in ctx.Root.DescendantsAndSelf().Where(e => e.Name is "Password" or "Confirm password" && e.ControlType == "Edit"))
            ctx.Expect(!secret.Patterns.Any(p => p.Contains("Value", StringComparison.Ordinal)), $"the {secret.Name} box offers no value");
    }
}
