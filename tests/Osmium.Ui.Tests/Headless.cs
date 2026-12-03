using Avalonia;
using Avalonia.Headless;
using Osmium.Ui;

[assembly: AvaloniaTestApplication(typeof(Osmium.Ui.Tests.TestApp))]

namespace Osmium.Ui.Tests;

/// <summary>The window process's application, headless with real Skia drawing (no display).</summary>
public static class TestApp
{
    /// <summary>The system face that stands in for Segoe UI on Linux (the runner image has it), so a render never falls back
    /// to an unnamed face.</summary>
    public const string LinuxUserFace = "DejaVu Sans";

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHarfBuzz()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .With(new Avalonia.Media.FontManagerOptions { DefaultFamilyName = LinuxUserFace });
}

/// <summary>
/// Runs test code on the one headless Avalonia session of this test assembly (its UI thread). Messages are reported to
/// <see cref="Ui.Unattended"/> and answered No, so no test ever waits on a dialog.
/// </summary>
public static class Headless
{
    private static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(Headless).Assembly);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Task Run(Action action) => Session.Dispatch(() =>
    {
        Ui.Unattended ??= _ => { };
        action();
    }, Ct);

    public static Task<T> Run<T>(Func<T> func) => Session.Dispatch(() =>
    {
        Ui.Unattended ??= _ => { };
        return func();
    }, Ct);

    public static Task Run(Func<Task> func) => Session.Dispatch(async () =>
    {
        Ui.Unattended ??= _ => { };
        await func();
        return true;
    }, Ct);
}
