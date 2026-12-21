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

    [Fact]
    public void TheLicensePageReadsTheLicenseAsUtf8()
    {
        // Setup reads a plain-text license file as ANSI unless it starts with a UTF-8 byte order mark; the license has
        // characters beyond ASCII. The page shows the program folder's copy, which the build writes with the mark.
        Assert.Contains("\nLicenseFile={#SourceDir}\\LICENSE.txt\n", Script(), StringComparison.Ordinal);
        string publish = RepoFile("build", "publish.ps1");
        Assert.Contains("\nSet-Content \"$out/LICENSE.txt\" -Value (Get-Content LICENSE -Raw -Encoding utf8) "
            + "-Encoding utf8BOM -NoNewline\n", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("Copy-Item LICENSE ", publish, StringComparison.Ordinal);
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
    public void TheWindowExecutableIsNamedOnceAndTheChecksThatCloseOsmiumLookForIt()
    {
        // A window can outlive a tray that crashed and holds files in the folder: closing Osmium looks for it too.
        string iss = Script();
        Assert.Single(Regex.Matches(iss, Regex.Escape("Osmium.Window.exe")));
        Assert.Contains("#define WindowExe \"Osmium.Window.exe\"", iss, StringComparison.Ordinal);
        Assert.Contains("'-Tray \"{#AppExe}\" -Window \"{#WindowExe}\" -Skip \"'", Body(iss, "CloseRunning"), StringComparison.Ordinal);
        string script = RepoFile("installer", "close-running.ps1");
        Assert.Contains("[string] $Window = 'Osmium.Window.exe'", script, StringComparison.Ordinal);
        Assert.Contains("-Filter \"Name = '$Tray' OR Name = '$Window'\"", script, StringComparison.Ordinal);
        Assert.Contains("$_.ExecutablePath -eq $windowPath", script, StringComparison.Ordinal);
    }

    /// <summary>The paths, relative to the installation folder, that [InstallDelete] names, with their entry types.</summary>
    private static List<(string Type, string Path)> InstallDeletes(string iss)
    {
        int start = iss.IndexOf("\n[InstallDelete]\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "osmium.iss has no [InstallDelete] section");
        int end = iss.IndexOf("\n[", start + 2, StringComparison.Ordinal);
        var entries = new List<(string, string)>();
        foreach (string line in iss[start..end].Split('\n').Skip(2))
        {
            if (line.Length == 0 || line.StartsWith(';')) continue;
            // Every entry applies only over an earlier Osmium build: a fresh install deletes nothing.
            var m = Regex.Match(line, @"^Type: (files|dirifempty); Name: ""\{app\}\\([^""]+)""; Check: HadWindowsFormsBuild$");
            Assert.True(m.Success, "an [InstallDelete] entry that is not a file or empty folder in {app}, or that applies "
                + "without an earlier build: " + line);
            entries.Add((m.Groups[1].Value, m.Groups[2].Value));
        }
        return entries;
    }

    [Fact]
    public void AnUpgradeDeletesWhatTheWindowsFormsBuildsShippedAndNothingThisVersionShips()
    {
        // Setup never removes a file it does not install: the files Osmium 0.1.1 shipped and this version does not are
        // named one by one, or by a translation pattern no shipped file matches, and only folders that end up empty go.
        // Nothing is removed unless the folder holds an earlier Osmium build, decided once before the first deletion.
        string iss = Script();
        var entries = InstallDeletes(iss);
        var files = entries.Where(e => e.Type == "files").Select(e => e.Path).ToList();
        foreach (string name in new[] { "Osmium.App.dll", "Osmium.App.deps.json", "Osmium.App.runtimeconfig.json",
                     "System.Windows.Forms.dll", "System.Drawing.Common.dll", "Microsoft.VisualBasic.Forms.dll",
                     "Osmium.App.pdb", "Osmium.Core.pdb", "Osmium.Desktop.pdb", "osmium.pdb" })
            Assert.Contains(name, files);
        int check = iss.IndexOf("function HadWindowsFormsBuild(): Boolean;", StringComparison.Ordinal);
        Assert.True(check >= 0, "osmium.iss has no HadWindowsFormsBuild");
        string body = iss[check..iss.IndexOf("\nend;\n", check, StringComparison.Ordinal)];
        foreach (string required in new[] { "if not WindowsFormsBuildKnown then", "FileExists(Dir + '{#AppExe}')",
                     "FileExists(Dir + 'Osmium.App.dll')", "FileExists(Dir + 'Osmium.App.runtimeconfig.json')",
                     "WindowsFormsBuildKnown := True;" })
            Assert.Contains(required, body, StringComparison.Ordinal);
        foreach (string culture in new[] { "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant" })
        {
            Assert.Contains(culture + "\\System.Windows.Forms*.resources.dll", files);
            Assert.Contains(("dirifempty", culture), entries);
        }
        foreach (string path in entries.Select(e => e.Path))
        {
            Assert.DoesNotContain("..", path, StringComparison.Ordinal);
            Assert.False(path.Contains('*', StringComparison.Ordinal)
                && !Regex.IsMatch(path, @"^[A-Za-z-]+\\System\.Windows\.Forms\*\.resources\.dll$"),
                "a pattern beyond the Windows Forms translations: " + path);
        }
        // What this version ships is never named; publish.ps1 checks the published folder against the list.
        foreach (string shipped in new[] { "Osmium.App.exe", "Osmium.Window.exe", "osmium.exe", "osmium.dll", "Osmium.Core.dll",
                     "Osmium.Desktop.dll", "THIRD-PARTY-NOTICES.txt", "close-running.ps1", "files-in-use.ps1" })
            Assert.DoesNotContain(entries, e => string.Equals(e.Path, shipped, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("if ($shipped.Count -gt 0) { throw ", RepoFile("build", "publish.ps1"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheInstallerTestsUpgradeTheReleased011WhileItRuns()
    {
        // The 0.1.1 setup is downloaded and run only when its SHA-256 is the one published with it: the x64 one by
        // default, the ARM64 one where CI runs the arm64 setup.
        string tests = RepoFile("build", "installer-tests.ps1");
        Assert.Contains("[string] $PreviousSetupName = 'Osmium-0.1.1-win-x64-setup.exe'", tests, StringComparison.Ordinal);
        Assert.Contains("[string] $PreviousSha256 = '688440FE5449382D5448CF66A1A38474FDFB1E42377789445AFB383977012B5E'", tests, StringComparison.Ordinal);
        Assert.Contains("$previousSha256 = $PreviousSha256.ToUpperInvariant()", tests, StringComparison.Ordinal);
        string ci = RepoFile(Path.Combine(".github", "workflows"), "ci.yml");
        Assert.Contains("-PreviousSetupName Osmium-0.1.1-win-arm64-setup.exe -PreviousSha256 45E274825588734A1EE077F3A0CE4E73464866615935F45F18F41CC30E00CC31", ci, StringComparison.Ordinal);
        int check = tests.IndexOf("$previousOk = (Test-Path $previous) -and (Get-FileHash -Algorithm SHA256 -LiteralPath $previous).Hash -eq $previousSha256", StringComparison.Ordinal);
        int gate = tests.IndexOf("\nif ($previousOk) {\n", StringComparison.Ordinal);
        Assert.True(check >= 0 && gate > check, "the 0.1.1 setup is not checked before it runs");
        Assert.Equal(2, Regex.Matches(tests, @"InstallPrevious '").Count);
        Assert.True(tests.IndexOf("InstallPrevious '", StringComparison.Ordinal) > gate);
        Assert.Contains("SystemRun 'All-users upgrade over 0.1.1, silently as SYSTEM, while its tray runs' $setupExe", tests, StringComparison.Ordinal);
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

    [Fact]
    public void TheInnoSetupThatBuildsReleasesIsAlwaysInstalledFromTheCheckedPackage()
    {
        // Whatever Inno Setup the machine already has, the package is downloaded, its SHA-256 checked, and installed
        // over it; only then is the compiler's version read, and the compiler run.
        string publish = RepoFile("build", "publish.ps1");
        string[] steps =
        [
            "\n    $innoPackageSha256 = '",
            "\n            Invoke-WebRequest -UseBasicParsing \"https://community.chocolatey.org/api/v2/package/innosetup/$innoVersion\" -OutFile $package\n",
            "\n    $hash = (Get-FileHash -Algorithm SHA256 $package).Hash\n",
            "\n    if ($hash -ne $innoPackageSha256) { throw ",
            "\n    choco install innosetup --version $innoVersion --source $feed --allow-downgrade --force ",
            "\n    $installed = InnoVersion $iscc\n",
            "\n    if (-not $installed -or $installed -ne $innoVersion) {\n        throw ",
            "\n    & $iscc ",
        ];
        int at = 0;
        foreach (string step in steps)
        {
            int next = publish.IndexOf(step, at, StringComparison.Ordinal);
            Assert.True(next >= 0, $"publish.ps1 lacks, at the top level of the installer step and in this order: {step.Trim()}");
            at = next + 1;
        }
        // The version is read once, after the install: never to decide whether to install.
        Assert.Single(Regex.Matches(publish, @"InnoVersion \$iscc"));
    }

    [Fact]
    public void TheInstallerTestsCheckAfterEveryAllUsersInstallThatStandardUsersCannotWrite()
    {
        string tests = RepoFile("build", "installer-tests.ps1");
        // The check reads the ACLs of every file and folder for the four groups every standard user is in.
        int function = tests.IndexOf("\nfunction CheckNoStandardWrite(", StringComparison.Ordinal);
        Assert.True(function >= 0, "installer-tests.ps1 has no CheckNoStandardWrite");
        string body = tests[function..tests.IndexOf("\n}\n", function, StringComparison.Ordinal)];
        foreach (string sid in new[] { "'S-1-1-0'", "'S-1-5-4'", "'S-1-5-11'", "'S-1-5-32-545'" }) Assert.Contains(sid, body, StringComparison.Ordinal);
        Assert.Contains("Get-ChildItem -LiteralPath $dir -Recurse -Force", body, StringComparison.Ordinal);
        Assert.DoesNotContain("uacOff", body, StringComparison.Ordinal);

        // Each run of setup for all users, elevated or as SYSTEM, is followed by the check before the next run of setup
        // or of an uninstaller, unless the run was meant to install nothing and the script checks that it did not.
        var runs = Regex.Matches(tests, @"^.*(?:\bInstall '|\bSystemRun '|= Uninstall ).*$", RegexOptions.Multiline);
        int allUsers = 0, asSystem = 0;
        for (int i = 0; i < runs.Count; i++)
        {
            string line = runs[i].Value;
            bool system = line.Contains("SystemRun '", StringComparison.Ordinal) && line.Contains("$setupExe", StringComparison.Ordinal);
            if (!system && !(line.Contains("Install '", StringComparison.Ordinal) && line.Contains("'/ALLUSERS'", StringComparison.Ordinal))) continue;
            allUsers++;
            if (system) asSystem++;
            int end = i + 1 < runs.Count ? runs[i + 1].Index : tests.Length;
            string after = tests[(runs[i].Index + runs[i].Length)..end];
            bool nothingInstalled = after.Contains("'no second copy was installed'", StringComparison.Ordinal)
                || after.Contains("'nothing was installed outside Program Files'", StringComparison.Ordinal);
            Assert.True(nothingInstalled || after.Contains("\nCheckNoStandardWrite $", StringComparison.Ordinal)
                    || after.Contains("    CheckNoStandardWrite $", StringComparison.Ordinal),
                $"no CheckNoStandardWrite after: {line.Trim()}");
        }
        Assert.True(allUsers >= 8, $"only {allUsers} all-users runs of setup were found");
        Assert.True(asSystem >= 2, $"only {asSystem} runs of setup as SYSTEM were found");
        // One of them installs into a folder of its own inside Program Files.
        Assert.Contains("CheckNoStandardWrite $customDir ", tests, StringComparison.Ordinal);
    }

    // Pascal Script's reserved words (its tokenizer's keyword table), and type names a declaration would hide.
    private static readonly HashSet<string> ReservedInCode = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "array", "as", "begin", "case", "chr", "class", "const", "constructor", "destructor", "div", "do",
        "downto", "else", "end", "except", "exit", "export", "external", "finalization", "finally", "for", "forward",
        "function", "goto", "if", "implementation", "in", "inherited", "initialization", "interface", "is", "label",
        "mod", "nil", "not", "of", "or", "ord", "out", "override", "default", "private", "procedure", "program",
        "property", "protected", "public", "published", "record", "repeat", "set", "shl", "shr", "then", "to", "try",
        "type", "unit", "until", "uses", "var", "virtual", "while", "with", "xor",
        "string", "integer", "boolean", "cardinal", "char", "result",
    };

    /// <summary>Every name the [Code] section declares: routines, their parameters, and constants and variables.</summary>
    private static List<string> DeclaredInCode(string iss)
    {
        string code = iss[iss.IndexOf("\n[Code]\n", StringComparison.Ordinal)..];
        var names = new List<string>();
        foreach (Match m in Regex.Matches(code, @"\n(?:function|procedure) (\w+)(?:\(([^)]*)\))?"))
        {
            names.Add(m.Groups[1].Value);
            foreach (var group in m.Groups[2].Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string list = group.Split(':')[0].Trim();
                list = Regex.Replace(list, @"^(?:var|const|out)\s+", "", RegexOptions.IgnoreCase);
                names.AddRange(list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            }
        }
        // Lines of var and const blocks: "  A, B: Type;" and "  Name = value;".
        foreach (Match block in Regex.Matches(code, @"(?<=\n)(?:var|const)\n((?:  .*\n)+)"))
            foreach (Match line in Regex.Matches(block.Groups[1].Value, @"^  ([\w, ]+?)\s*[:=]", RegexOptions.Multiline))
                names.AddRange(line.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return names;
    }

    [Fact]
    public void TheCodeDeclaresNoReservedWord()
    {
        var names = DeclaredInCode(Script());
        Assert.Contains("RunKey", names);
        Assert.Contains("CurUninstallStep", names);
        Assert.Contains("ElevatedOriginalUser", names);
        Assert.DoesNotContain(names, ReservedInCode.Contains);
    }

    [Fact]
    public void ReservedWordsAreFoundInEveryKindOfDeclaration()
    {
        var names = DeclaredInCode("x\n[Code]\nconst\n  Unit = 1;\nvar\n  A, Type: Integer;\n\n" +
            "function Program(Uses, Begin: String; var Interface: Integer): Boolean;\nvar\n  Record: String;\nbegin\nend;\n");
        Assert.Equal(["Program", "Uses", "Begin", "Interface", "Unit", "A", "Type", "Record"], names);
        Assert.Equal(["A"], names.Where(n => !ReservedInCode.Contains(n)));
    }

    [Fact]
    public void UninstallingAnAllUsersCopyRemovesItsUsersRunValues()
    {
        // At sign-in Windows would try to start the deleted tray. Before the files go, the uninstaller removes every
        // loaded user's Run value that starts this installation's tray, and only those: another copy keeps its own.
        string iss = Script();
        string remove = Body(iss, "RemoveUsersStartup");
        Assert.Contains("RegGetSubkeyNames(HKU, '', Users)", remove, StringComparison.Ordinal);
        Assert.Contains("Ours := Uppercase('\"' + ExpandConstant('{app}\\{#AppExe}') + '\"');", remove, StringComparison.Ordinal);
        Assert.Contains("(Pos(Ours, Uppercase(Trim(Value))) = 1)", remove, StringComparison.Ordinal);
        Assert.Contains("RegDeleteValue(HKU, Key, RunValue);", remove, StringComparison.Ordinal);
        string step = Body(iss, "CurUninstallStepChanged");
        int at = step.IndexOf("if (CurUninstallStep = usUninstall) and IsAdminInstallMode then RemoveUsersStartup();", StringComparison.Ordinal);
        Assert.True(at >= 0, "the uninstall step does not remove the users' Run values");
        Assert.True(at < step.IndexOf("usPostUninstall", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAllUsersUpgradeClosesEveryUsersOsmiumOrChangesNothing()
    {
        // Setup run as SYSTEM (a managed deployment) cannot close a tray in a user's session with Restart Manager, and a
        // file still in use part way through the copy would leave two versions in the folder. So before any file is
        // touched, each tray started from the folder is asked to quit as its user, the way its Exit does; if anything
        // still holds a file there, setup stops with nothing changed.
        string iss = Script();
        Assert.Contains("Source: \"close-running.ps1\"; Flags: dontcopy", iss, StringComparison.Ordinal);
        string prepare = Body(iss, "PrepareToInstall");
        Assert.Contains("if IsAdminInstallMode then Result := CloseRunningCopies() else StopRunning();", prepare, StringComparison.Ordinal);
        Assert.Contains("ExtractTemporaryFile('close-running.ps1');", Body(iss, "CloseRunningCopies"), StringComparison.Ordinal);
        Assert.Contains("ExecAndCaptureOutput(", Body(iss, "RunCheck"), StringComparison.Ordinal);
        Assert.Contains("Log('Osmium was closed for ' + Closed", Body(iss, "CurStepChanged"), StringComparison.Ordinal);

        string script = RepoFile("installer", "close-running.ps1");
        Assert.Contains("-Argument '--quit'", script, StringComparison.Ordinal);
        Assert.Contains("-LogonType Interactive", script, StringComparison.Ordinal);
        Assert.Contains("[IO.FileShare]::None", script, StringComparison.Ordinal);
        // Nothing is ended by force: a job cut off mid-write could leave a half archive behind.
        foreach (var kill in new[] { "Stop-Process", "taskkill", ".Kill(", "Stop-ScheduledTask" })
            Assert.DoesNotContain(kill, script, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnAllUsersUninstallClosesEveryUsersOsmiumOrDeletesNothing()
    {
        // The uninstaller holds no packed files, so an all-users install keeps the script in its own folder, which only
        // administrators can change. The uninstaller's first phase runs from the folder until the end, so its files and
        // the script itself are left out of the in-use check.
        string iss = Script();
        Assert.Contains("Source: \"close-running.ps1\"; DestDir: \"{app}\"; Flags: ignoreversion; Check: IsAdminInstallMode", iss, StringComparison.Ordinal);
        string init = Body(iss, "InitializeUninstall");
        Assert.Contains("CloseRunning(ExpandConstant('{app}'), 'unins*,close-running.ps1,files-in-use.ps1')", init, StringComparison.Ordinal);
        Assert.Contains("Result := False;", init, StringComparison.Ordinal);
        Assert.Contains("CloseRunning(ExpandConstant('{tmp}'), '')", Body(iss, "CloseRunningCopies"), StringComparison.Ordinal);
        Assert.Contains("[string] $Skip = ''", RepoFile("installer", "close-running.ps1"), StringComparison.Ordinal);
    }

    [Fact]
    public void RestartManagerMustFindNoProgramUsingTheFolderBeforeAnythingChanges()
    {
        // A second check, independent of the open check: Windows' Restart Manager lists every process using a file in
        // the folder, in any session. Setup and uninstall go on only when both find nothing.
        string iss = Script();
        Assert.Contains("Source: \"files-in-use.ps1\"; Flags: dontcopy", iss, StringComparison.Ordinal);
        Assert.Contains("Source: \"files-in-use.ps1\"; DestDir: \"{app}\"; Flags: ignoreversion; Check: IsAdminInstallMode", iss, StringComparison.Ordinal);
        string close = Body(iss, "CloseRunning");
        int open = close.IndexOf("'close-running.ps1'", StringComparison.Ordinal);
        int rm = close.IndexOf("'files-in-use.ps1'", StringComparison.Ordinal);
        Assert.True(open >= 0 && rm > open, "Restart Manager is not asked after the open check");
        Assert.Contains("ExtractTemporaryFile('files-in-use.ps1');", Body(iss, "CloseRunningCopies"), StringComparison.Ordinal);
        Assert.Contains("'unins*,close-running.ps1,files-in-use.ps1'", Body(iss, "InitializeUninstall"), StringComparison.Ordinal);

        string script = RepoFile("installer", "files-in-use.ps1");
        foreach (var call in new[] { "RmStartSession", "RmRegisterResources", "RmGetList", "RmEndSession" })
            Assert.Contains(call, script, StringComparison.Ordinal);
        Assert.DoesNotContain("RmShutdown", script, StringComparison.Ordinal);
        Assert.Contains("checked: ", RepoFile("installer", "close-running.ps1"), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryRoutineInTheCodeEndsBeforeTheNextBegins()
    {
        // At the top level of [Code], a routine's closing "end;" is followed only by a comment, a declaration or the end.
        string code = Script()[Script().IndexOf("\n[Code]\n", StringComparison.Ordinal)..];
        var lines = code.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i] != "end;") continue;
            string next = lines.Skip(i + 1).FirstOrDefault(l => l.Trim().Length > 0) ?? "";
            Assert.True(next.Length == 0 || Regex.IsMatch(next, @"^(?:\{|function |procedure |var$|const$)"),
                $"line {i + 1} of [Code] ends a routine, and then comes: {next}");
        }
    }

    [Fact]
    public void BothChecksNameTheFilesInUse()
    {
        // The open check takes every error in one catch and unwraps it itself, instead of trusting typed catch clauses
        // with a .NET method's wrapped exception, and can print each file's outcome. Restart Manager names the files a
        // process uses, after it reported one, by halving the list.
        string open = RepoFile("installer", "close-running.ps1");
        Assert.DoesNotContain("catch [", open, StringComparison.Ordinal);
        Assert.Contains("$env:OSMIUM_CHECK_TRACE -eq '1'", open, StringComparison.Ordinal);
        Assert.Contains("Write-Output \"in use: $file\"", open, StringComparison.Ordinal);
        string rm = RepoFile("installer", "files-in-use.ps1");
        Assert.Contains("function FilesInUse([string[]] $all, [int] $max)", rm, StringComparison.Ordinal);
        Assert.Contains("foreach ($file in FilesInUse $files 20) { Write-Output \"in use: $file\" }", rm, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("close-running.ps1", new[] { "CimCmdlets", "ScheduledTasks" })]
    [InlineData("files-in-use.ps1", new string[0])]
    public void TheElevatedChecksLoadNothingFromAUsersFolders(string name, string[] modules)
    {
        // Setup and the uninstaller run these scripts elevated. Windows PowerShell looks for a command's module in the
        // user's Documents folder first, so before any command the module path is cut to PowerShell's own folder, which
        // only administrators change, and the modules used are loaded from there by full path. Nothing is compiled
        // either: a compiler writes its output to the user's temporary folder before loading it.
        string script = RepoFile("installer", name);
        var rest = Regex.Replace(script, @"^<#.*?#>\s*", "", RegexOptions.Singleline);
        rest = Regex.Replace(rest, @"^param\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)\s*", "", RegexOptions.Singleline);
        Assert.StartsWith("$env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')\n", rest, StringComparison.Ordinal);
        foreach (var module in modules)
            Assert.Contains($"Import-Module ([IO.Path]::Combine($PSHOME, 'Modules', '{module}'))", rest, StringComparison.Ordinal);
        Assert.DoesNotContain("Add-Type", script, StringComparison.OrdinalIgnoreCase);
    }
}
