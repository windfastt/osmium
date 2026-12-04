using System.Text.RegularExpressions;
using Osmium.Desktop.Shell;

namespace Osmium.Desktop.Tests;

/// <summary>The installer removes every key the app can write, for every extension any version registered, and never
/// starts a file its user could have replaced with more rights than that user has.</summary>
public partial class InstallerSyncTests
{
    private static string Script() => RepoFile("installer", "osmium.iss");

    private static string RepoFile(string folder, string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Osmium.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        // A Windows checkout may have CRLF line ends.
        return File.ReadAllText(Path.Combine(dir.FullName, folder, name)).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    [Fact]
    public void UninstallRemovesEveryOwnedKey()
    {
        string iss = Script();
        foreach (var key in ShellRegistrationPlan.OwnedKeys)
        {
            bool whole = iss.Contains($"RegDeleteKeyIncludingSubkeys(HKA, '{key}');", StringComparison.Ordinal);
            // .osa's open-with list may hold other programs: only Osmium's value goes.
            bool value = key.EndsWith(@"\OpenWithProgids", StringComparison.Ordinal)
                && iss.Contains($"RegDeleteValue(HKA, '{key}', '{ShellRegistrationPlan.ProgId}');", StringComparison.Ordinal);
            Assert.True(whole || value, "the uninstaller does not remove " + key);
        }
        foreach (var ext in ShellRegistrationPlan.ArchiveExtensionsEverRegistered)
            Assert.Contains($@"SystemFileAssociations\{ext}\shell\Osmium", iss, StringComparison.Ordinal);
    }

    [Fact]
    public void SendToOffersZipAndTheTaskNamesArchives()
    {
        string iss = Script();
        Assert.Contains("Osmium (ZIP)\"; Filename: \"{app}\\{#AppExe}\"; Parameters: \"--shell zip\"", iss, StringComparison.Ordinal);
        Assert.Contains("Add Osmium to the Explorer menu of files, folders and archives", iss, StringComparison.Ordinal);
        Assert.Contains("any kept copies of files you changed after opening them from an archive?", iss, StringComparison.Ordinal);
    }

    /// <summary>The body of the [Code] function or procedure <paramref name="name"/>.</summary>
    private static string Body(string iss, string name)
    {
        var m = Regex.Match(iss, @"\n(?:function|procedure) " + Regex.Escape(name) + @"\b.*?\nbegin\n(.*?)\nend;\n", RegexOptions.Singleline);
        Assert.True(m.Success, "no function " + name);
        return m.Groups[1].Value;
    }

    [GeneratedRegex(@"\bExec(?:AsOriginalUser)?\(ExpandConstant\('\{app\}")]
    private static partial Regex RunsAnInstalledFile();

    [Fact]
    public void TheTrayExecutableIsNamedOnce()
    {
        string iss = Script();
        Assert.Single(Regex.Matches(iss, Regex.Escape("Osmium.App.exe")));
        Assert.Contains("#define AppExe \"Osmium.App.exe\"", iss, StringComparison.Ordinal);
        // The uninstall entry setup looks for is this AppId's.
        string id = Regex.Match(iss, @"AppId=\{\{([0-9A-F-]{36})\}").Groups[1].Value;
        Assert.Contains($@"\Uninstall\{{{id}}}_is1""", iss, StringComparison.Ordinal);
    }

    [Fact]
    public void SetupAndUninstallStartInstalledFilesOnlyWhereThatIsSafe()
    {
        string iss = Script();
        // Every start of a file in {app}: setup's through the two gated helpers, the uninstaller's behind its own gate.
        foreach (Match m in RunsAnInstalledFile().Matches(iss))
        {
            string before = iss[Math.Max(0, m.Index - 400)..m.Index];
            Assert.True(before.Contains("MayRunInstalledProgram() and", StringComparison.Ordinal)
                || before.Contains("UninstallMayRunInstalledProgram() and", StringComparison.Ordinal), "an ungated start of an installed file: " + iss.Substring(m.Index, 80));
        }
        Assert.Equal(4, RunsAnInstalledFile().Matches(iss).Count);
        Assert.Contains("IsAdminInstallMode or not OriginalUserIsElevated()", Body(iss, "MayRunInstalledProgram"), StringComparison.Ordinal);
        // --quit runs as the user who runs the tray; the tray is never started elevated.
        Assert.Contains("RunInstalledAsUser('--quit', Code)", Body(iss, "StopRunning"), StringComparison.Ordinal);
        Assert.Contains("runasoriginaluser; Check: not OriginalUserIsElevated", iss, StringComparison.Ordinal);
        Assert.DoesNotContain("{app}", iss[iss.IndexOf("[UninstallRun]", StringComparison.Ordinal)..iss.IndexOf("[Code]", StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    [Fact]
    public void AnAllUsersInstallStaysUnderProgramFilesAndReplacesAPerUserCopy()
    {
        string iss = Script();
        string prepare = Body(iss, "PrepareToInstall");
        Assert.True(prepare.IndexOf("InstallFolderProblem", StringComparison.Ordinal) < prepare.IndexOf("RemovePerUserCopy", StringComparison.Ordinal));
        Assert.True(prepare.IndexOf("RemovePerUserCopy", StringComparison.Ordinal) < prepare.IndexOf("StopRunning", StringComparison.Ordinal));
        Assert.Contains("{commonpf64}", Body(iss, "InstallFolderProblem"), StringComparison.Ordinal);
        string remove = Body(iss, "RemovePerUserCopy");
        Assert.Contains("ExecAsOriginalUser(RemoveQuotes(Uninstaller)", remove, StringComparison.Ordinal);
        Assert.Contains("or OriginalUserHasPerUserCopy() then", remove, StringComparison.Ordinal); // still there: stop
    }

    [Fact]
    public void TasksTurnedOffOnAnUpgradeRemoveWhatTheyAdded()
    {
        string iss = Script();
        string post = Body(iss, "CurStepChanged");
        Assert.Contains("then AddToPath(ExpandConstant('{app}')) else RemoveFromPath(ExpandConstant('{app}'))", post, StringComparison.Ordinal);
        Assert.Contains("RegValueExists(HKA, EnvKey(), 'Path')", Body(iss, "AddToPath"), StringComparison.Ordinal);
        // Both rules go on every all-users install, before the task is looked at; then they cover both programs.
        string firewall = Body(iss, "UpdateFirewall");
        Assert.True(firewall.IndexOf("DeleteRule(RuleDiscovery)", StringComparison.Ordinal) < firewall.IndexOf("WizardIsTaskSelected('firewall')", StringComparison.Ordinal));
        Assert.Equal(2, Regex.Matches(firewall, Regex.Escape("{#CliExe}')) and Added")).Count);
        Assert.Contains("IsAdminInstallMode", post, StringComparison.Ordinal);
        // Start with Windows is the user's own Run value; an all-users one an earlier version wrote is removed.
        Assert.Contains("WizardIsTaskSelected('startup') and not IsAdminInstallMode", Body(iss, "Features"), StringComparison.Ordinal);
        Assert.Contains("RegDeleteValue(HKLM, RunKey, RunValue)", Body(iss, "RemoveMachineStartup"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheLicensePageSaysWhereTheOtherLicensesAre() =>
        Assert.Contains("THIRD-PARTY-NOTICES.txt in the installation folder", Script(), StringComparison.Ordinal);

    [Fact]
    public void TheInstallerIsBuiltOnlyByThePinnedInnoSetup()
    {
        // The compiler's own version decides: release builds pass the pinned version, and the script stops with an
        // error under any other compiler.
        string iss = Script();
        Assert.Contains("#ifdef RequiredInnoVersion\n  #if DecodeVer(Ver) != RequiredInnoVersion\n", iss, StringComparison.Ordinal);
        string publish = RepoFile("build", "publish.ps1");
        Assert.Contains("\"/DRequiredInnoVersion=$innoVersion\"", publish, StringComparison.Ordinal);
        // A version that cannot be read never passes for the pinned one.
        Assert.DoesNotContain("FileMajorPart).$(", publish, StringComparison.Ordinal);
    }
}
