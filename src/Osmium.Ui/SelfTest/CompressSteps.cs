namespace Osmium.Ui.SelfTest;

internal static partial class SelfTest
{
    /// <summary>The Compress page's steps and screenshots, and the password dialog's.</summary>
    static partial void CompressSteps(SelfTestContext ctx)
    {
        foreach (var id in new[] { "page-compress", "page-compress-filled", "dialog-password" })
            ctx.Skip(id, "page not built yet");
    }
}
