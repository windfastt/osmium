namespace Osmium.Ui.SelfTest;

internal static partial class SelfTest
{
    /// <summary>The steps and screenshots of the Jobs, Lab, Rules, Cluster, Settings and Log pages and the Tune dialog.</summary>
    static partial void PageSteps(SelfTestContext ctx)
    {
        foreach (var id in new[] { "page-jobs", "page-lab", "page-rules", "page-cluster", "settings-general", "settings-experimental", "page-log", "dialog-tune" })
            ctx.Skip(id, "page not built yet");
    }
}
