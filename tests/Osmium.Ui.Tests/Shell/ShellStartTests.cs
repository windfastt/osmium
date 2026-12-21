using Osmium.Ui.Archives;
using Osmium.Ui.Host;

namespace Osmium.Ui.Tests.Shell;

/// <summary>Everything the window starts gets a fixed working folder: the Windows folder, never the opened file's own.</summary>
public class ShellStartTests
{
    [Fact]
    public void AFileOpenedFromAnArchiveStartsInTheWindowsFolderNotBesideIt()
    {
        string file = Path.Combine(Path.GetTempPath(), "osmium-open", "report.txt");
        var request = ShellLaunch.RequestFor(file);
        Assert.Equal("open", request.Verb);
        Assert.Equal(file, request.File);
        Assert.Equal(ShellStart.WorkingFolder, request.Directory);
        Assert.NotEqual(Path.GetDirectoryName(file), request.Directory);
        Assert.Equal(0x100u, request.Mask); // waits for the shell; its own "open with" question stays
    }

    [Fact]
    public void ALinkOrLicenceFromTheAboutDialogStartsInTheWindowsFolder()
    {
        foreach (string target in new[] { "https://github.com/windfastt/osmium", Path.Combine(AppContext.BaseDirectory, "LICENSE.txt") })
        {
            var request = ShellOpen.RequestFor(target);
            Assert.Equal("open", request.Verb);
            Assert.Equal(target, request.File);
            Assert.Equal(ShellStart.WorkingFolder, request.Directory);
            Assert.Equal(0x400u, request.Mask); // no error box of the shell's own
        }
    }

    [Fact]
    public void TheWorkingFolderIsTheWindowsFolder()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Windows folder exists only on Windows.");
        string folder = ShellStart.WorkingFolder;
        Assert.True(Path.IsPathFullyQualified(folder), folder);
        Assert.True(File.Exists(Path.Combine(folder, "explorer.exe")), folder);
    }

    [Fact]
    public void ShowingInExplorerGoesThroughTheOneStarter()
    {
        var shown = new List<string>();
        ShellStart.RevealOverride = shown.Add;
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "osmium-out.osa");
            Assert.True(ShellStart.ShowInExplorer(path));
            Assert.Equal(path, Assert.Single(shown));
        }
        finally { ShellStart.RevealOverride = null; }
    }
}
