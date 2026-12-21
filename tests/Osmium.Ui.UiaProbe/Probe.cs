using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Osmium.Ui.UiaProbe;

/// <summary>
/// <c>Osmium.Ui.UiaProbe --app &lt;publish folder&gt; --out &lt;folder&gt; [--page &lt;page&gt;]</c>: for each state (the shell
/// with the kit, the Compress and Archives pages as their self-test steps leave them, and the Settings page, or only
/// <c>--page</c>), starts the published app isolated as a self-test run (<c>Osmium.App.exe --selftest-ui
/// &lt;out&gt;\run-&lt;page&gt; --probe &lt;page&gt;</c>: its own pipes, no mutex, every data folder under the run), waits for the
/// window to be ready, walks the window process's automation tree, checks names, control types and patterns and that
/// state's scenario (for the shell also the kit, a keyboard-only pass and the native tray menu), prints the tree to
/// <c>uia-tree-&lt;page&gt;.txt</c> and ends both processes; exits with 0 when nothing failed.
/// </summary>
public static partial class Probe
{
    private const int MaxElements = 6000, MaxDepth = 40;

    public static int Main(string[] args)
    {
        string? app = null, outDir = null, only = null;
        for (int i = 0; i + 1 < args.Length; i += 2)
            switch (args[i])
            {
                case "--app": app = args[i + 1]; break;
                case "--out": outDir = args[i + 1]; break;
                case "--page": only = args[i + 1]; break;
            }
        if (app is null || outDir is null)
        {
            Console.Error.WriteLine("usage: Osmium.Ui.UiaProbe --app <publish folder> --out <folder> [--page shell|compress|archives|<page>]");
            return 2;
        }
        outDir = Path.GetFullPath(outDir);
        Directory.CreateDirectory(outDir);
        using var log = new StreamWriter(Path.Combine(outDir, "uia-probe.log")) { AutoFlush = true };
        var output = new Tee(Console.Out, log);
        var failures = new List<string>();
        // One isolated start per state: the shell with the kit, then each page as its self-test steps leave it.
        foreach (var page in only is null ? ["shell", "compress", "archives", "Settings"] : new[] { only })
        {
            output.WriteLine($"--- {page}");
            failures.AddRange(RunOne(Path.GetFullPath(app), outDir, page, output));
        }
        output.WriteLine(failures.Count == 0 ? "ok    the probe found nothing" : $"{failures.Count} failure(s)");
        return failures.Count == 0 ? 0 : 1;
    }

    /// <summary>Starts the app isolated for <paramref name="page"/>, waits until the window says it is ready, walks its
    /// windows and runs that state's checks; the failures.</summary>
    private static List<string> RunOne(string app, string outDir, string page, TextWriter output)
    {
        string run = Path.Combine(outDir, "run-" + page.ToLowerInvariant());
        var launched = DateTime.Now.AddSeconds(-1);
        var start = new ProcessStartInfo(Path.Combine(app, "Osmium.App.exe")) { UseShellExecute = false, WorkingDirectory = outDir };
        foreach (var a in new[] { "--selftest-ui", run, "--probe", page }) start.ArgumentList.Add(a);
        using var tray = Process.Start(start) ?? throw new InvalidOperationException("Osmium.App.exe did not start.");
        Process? window = null;
        var failures = new List<string>();
        void Fail(string why) { failures.Add(why); output.WriteLine("FAIL  " + why); }
        try
        {
            window = WaitFor(() => Process.GetProcessesByName("Osmium.Window").FirstOrDefault(p => Started(p) >= launched), TimeSpan.FromSeconds(60));
            if (window is null) { Fail($"{page}: the window process did not start"); return failures; }
            // The page's self-test steps run first (the Archives steps build a 100,000-entry archive).
            string ready = Path.Combine(run, "probe-ready");
            if (WaitFor(() => File.Exists(ready) ? "" : null, TimeSpan.FromMinutes(10)) is null) { Fail($"{page}: the window did not get ready"); return failures; }
            if (File.Exists(Path.Combine(run, "probe-steps.log")))
                foreach (var line in File.ReadAllLines(Path.Combine(run, "probe-steps.log"))) output.WriteLine("steps " + line);
            var windows = WaitFor(() =>
            {
                var found = TopWindows(window.Id);
                return found.Any(w => w.Current.Name == "Osmium") && (page != "shell" || found.Count(w => w.Current.Name.StartsWith("Osmium kit", StringComparison.Ordinal)) == 2)
                    ? found : null;
            }, TimeSpan.FromSeconds(60));
            if (windows is null) { Fail($"{page}: the probe's windows did not open"); return failures; }
            Thread.Sleep(1000); // the last layout and the automation tree settle

            var trees = windows.Select(w => Walk(w)).ToList();
            var root = new ProbeElement("windows of the window process", "Desktop", [], trees);
            var ctx = new ProbeContext(root, output);
            using (var tree = new StreamWriter(Path.Combine(outDir, $"uia-tree-{page.ToLowerInvariant()}.txt")))
                new ProbeContext(root, tree).Print();

            ShellChecks(ctx);
            SecretChecks(ctx, windows);
            switch (page)
            {
                case "shell":
                    KitChecks(ctx, windows);
                    KeyboardPass(ctx, windows.First(w => w.Current.Name == "Osmium"));
                    TrayMenuChecks(ctx, tray.Id);
                    break;
                case "compress": CompressScenario(ctx); break;
                case "archives": ArchivesScenario(ctx); break;
                default: PagesScenario(ctx); break;
            }
            failures.AddRange(ctx.Failures);
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException or TimeoutException or IOException)
        {
            Fail($"{page}: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            foreach (var p in new[] { window, tray })
                try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (Win32Exception) { }
            window?.Dispose();
            // The steps' sample archives are large; their logs and screenshots stay.
            try { if (Directory.Exists(Path.Combine(run, "work"))) Directory.Delete(Path.Combine(run, "work"), recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { output.WriteLine($"note  {page}: its work folder stays: {e.Message}"); }
        }
        return failures;
    }

    // ------------------------------------------------------------------ checks

    /// <summary>The rail: every page an item with a name and SelectionItem; every button and check box named.</summary>
    private static void ShellChecks(ProbeContext ctx)
    {
        var all = ctx.Root.DescendantsAndSelf().ToList();
        foreach (var name in new[] { "Compress", "Jobs", "Archives", "Lab", "Rules", "Cluster", "Settings", "Log" })
        {
            var item = all.FirstOrDefault(e => e.Name == name && e.ControlType == "ListItem");
            ctx.Expect(item is not null, $"the rail has the item {name}");
            if (item is not null) ctx.Expect(item.Patterns.Contains("SelectionItem"), $"the rail item {name} can be selected");
        }
        ctx.Expect(all.Any(e => e.Name == "Pages" && e.ControlType == "List"), "the rail's page list is named Pages");
        foreach (var b in all.Where(e => e.ControlType == "Button"))
            ctx.Expect(b.Name.Length > 0, "a button has a name");
        foreach (var c in all.Where(e => e.ControlType == "CheckBox"))
            ctx.Expect(c.Name.Length > 0 && c.Patterns.Contains("Toggle"), $"the check box '{c.Name}' is named and can be toggled");
    }

    /// <summary>The kit's controls: lists with Selection and Scroll, rows that can be selected, header cells that can be
    /// invoked, tree items that expand, and the segmented choice and buttons named.</summary>
    private static void KitChecks(ProbeContext ctx, IReadOnlyList<AutomationElement> windows)
    {
        var all = ctx.Root.DescendantsAndSelf().ToList();
        var lists = all.Where(e => e.ControlType is "List" or "DataGrid" && e.Name is not ("Pages" or "Settings and log")).ToList();
        ctx.Expect(lists.Count > 0, "the kit shows a list");
        foreach (var l in lists)
        {
            ctx.Expect(l.Name.Length > 0, $"the list '{l.Name}' has a name");
            ctx.Expect(l.Patterns.Contains("Selection"), $"the list '{l.Name}' has the Selection pattern");
            ctx.Expect(l.Patterns.Contains("Scroll") || l.Children.Any(c => c.Patterns.Contains("Scroll")), $"the list '{l.Name}' can be scrolled");
            if (!l.Patterns.Contains("Grid")) Console.WriteLine($"note  the list '{l.Name}' has no Grid pattern (Avalonia offers none)");
            var rows = l.DescendantsAndSelf().Where(e => e.ControlType is "ListItem" or "DataItem").ToList();
            if (rows.Count > 0) ctx.Expect(rows.All(r => r.Patterns.Contains("SelectionItem")), $"the rows of '{l.Name}' can be selected");
            else Console.WriteLine($"note  the list '{l.Name}' shows no rows here");
        }
        ctx.Expect(all.Any(e => e.ControlType is "Button" or "HeaderItem" && e.Name == "Name" && e.Patterns.Contains("Invoke")),
            "a list's Name header can be invoked (sorts)");
        var trees = all.Where(e => e.ControlType == "Tree").ToList();
        ctx.Expect(trees.Count > 0 && trees.All(t => t.Patterns.Contains("Selection")), "the kit's folder tree is a tree with the Selection pattern");
        var treeItems = all.Where(e => e.ControlType == "TreeItem").ToList();
        ctx.Expect(treeItems.Count > 0, "the kit shows tree items");
        ctx.Expect(treeItems.Where(t => t.Name == "docs").All(t => t.Patterns.Contains("ExpandCollapse")), "a folder in the tree can be expanded");
        _ = windows;
    }

    /// <summary>A secret box is an edit field whose text cannot be read through its name, help text or any pattern.</summary>
    private static void SecretChecks(ProbeContext ctx, IReadOnlyList<AutomationElement> windows)
    {
        int found = 0;
        foreach (var w in windows)
            foreach (AutomationElement p in w.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "SecretBox")))
            {
                found++;
                string name = p.Current.Name;
                ctx.Expect(p.Current.ControlType == ControlType.Edit, $"the secret box '{name}' is an edit field");
                bool readable = name.Contains("correct horse", StringComparison.Ordinal) || p.Current.HelpText.Contains("correct horse", StringComparison.Ordinal);
                if (p.TryGetCurrentPattern(ValuePattern.Pattern, out var v) && ((ValuePattern)v).Current.Value is { Length: > 0 }) readable = true;
                if (p.TryGetCurrentPattern(TextPattern.Pattern, out var t) && ((TextPattern)t).DocumentRange.GetText(-1) is { Length: > 0 }) readable = true;
                ctx.Expect(!readable, $"the secret box '{name}' gives its text to no pattern");
                // Avalonia 12's UI Automation bridge has no IsPassword property: reported, not failed, until it has.
                if (!p.Current.IsPassword) Console.WriteLine($"note  the secret box '{name}' does not report IsPassword (Avalonia 12 cannot)");
            }
        if (windows.Any(w => w.Current.Name.StartsWith("Osmium kit", StringComparison.Ordinal)))
            ctx.Expect(found > 0, "the kit's secret box is there");
    }

    /// <summary>Tab moves the focus through named controls of the main window, and it never leaves the window.</summary>
    private static void KeyboardPass(ProbeContext ctx, AutomationElement main)
    {
        var handle = new IntPtr(main.Current.NativeWindowHandle);
        if (!SetForegroundWindow(handle))
        {
            Console.WriteLine("skip  the keyboard pass: the main window could not take the foreground");
            return;
        }
        Thread.Sleep(300);
        int pid = main.Current.ProcessId;
        var seen = new List<string>();
        for (int i = 0; i < 20; i++)
        {
            Press(0x09); // Tab
            Thread.Sleep(120);
            var focused = AutomationElement.FocusedElement;
            if (focused is null) continue;
            ctx.Expect(focused.Current.ProcessId == pid, "Tab keeps the focus in Osmium's window");
            seen.Add($"{focused.Current.ControlType.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal)} '{focused.Current.Name}'");
        }
        Console.WriteLine("Tab order: " + string.Join(" → ", seen));
        ctx.Expect(seen.Distinct().Count() >= 4, "Tab reaches at least four controls");
        ctx.Expect(seen.All(s => !s.EndsWith("''", StringComparison.Ordinal)), "every control Tab reaches has a name");
    }

    /// <summary>The native tray menu: opened as a right-click on the icon would, its items named; Esc closes it.</summary>
    private static void TrayMenuChecks(ProbeContext ctx, int trayPid)
    {
        IntPtr owner = IntPtr.Zero;
        while ((owner = FindWindowExW(IntPtr.Zero, owner, "Osmium.Tray", null)) != IntPtr.Zero)
            if (GetWindowThreadProcessId(owner, out uint pid) != 0 && pid == trayPid) break;
        if (owner == IntPtr.Zero) { ctx.Expect(false, "the tray window was found"); return; }
        PostMessageW(owner, 0x8001, (UIntPtr)((600u << 16) | 800u), (IntPtr)0x7B);
        var menu = WaitFor(() =>
        {
            IntPtr w = IntPtr.Zero;
            while ((w = FindWindowExW(IntPtr.Zero, w, "#32768", null)) != IntPtr.Zero)
                if (GetWindowThreadProcessId(w, out uint pid) != 0 && pid == trayPid) return (IntPtr?)w;
            return null;
        }, TimeSpan.FromSeconds(10));
        if (menu is null) { ctx.Expect(false, "the tray menu opened"); return; }
        Thread.Sleep(400);
        try
        {
            var element = AutomationElement.FromHandle(menu.Value);
            var items = element.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem));
            Console.WriteLine("tray menu: " + string.Join(", ", items.Cast<AutomationElement>().Select(i => i.Current.Name)));
            ctx.Expect(items.Count >= 3, "the tray menu's items are menu items");
            ctx.Expect(items.Cast<AutomationElement>().All(i => i.Current.Name.Length > 0), "every tray menu item has a name");
            ctx.Expect(items.Cast<AutomationElement>().Any(i => i.Current.Name.Replace("&", "", StringComparison.Ordinal) == "Exit"), "the tray menu has Exit");
        }
        finally
        {
            PostMessageW(menu.Value, 0x0100, (UIntPtr)0x1B, IntPtr.Zero);
            Thread.Sleep(500);
            PostMessageW(owner, 0x001F, UIntPtr.Zero, IntPtr.Zero);
        }
    }

    // ------------------------------------------------------------------ the walk

    private static ProbeElement Walk(AutomationElement root)
    {
        int count = 0;
        return Walk(root, 0, ref count);
    }

    private static ProbeElement Walk(AutomationElement e, int depth, ref int count)
    {
        var info = e.Current;
        var patterns = e.GetSupportedPatterns().Select(p => p.ProgrammaticName.Replace("PatternIdentifiers.Pattern", "", StringComparison.Ordinal)).ToList();
        var children = new List<ProbeElement>();
        if (depth < MaxDepth)
        {
            var child = TreeWalker.ControlViewWalker.GetFirstChild(e);
            while (child is not null && ++count < MaxElements)
            {
                children.Add(Walk(child, depth + 1, ref count));
                child = TreeWalker.ControlViewWalker.GetNextSibling(child);
            }
        }
        return new ProbeElement(info.Name ?? "", info.ControlType.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal), patterns, children);
    }

    private static List<AutomationElement> TopWindows(int pid) =>
        AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, pid))
            .Cast<AutomationElement>().ToList();

    private static DateTime Started(Process p)
    {
        try { return p.StartTime; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return DateTime.MinValue; }
    }

    private static T? WaitFor<T>(Func<T?> probe, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            try { if (probe() is { } found) return found; }
            catch (ElementNotAvailableException) { }
            Thread.Sleep(250);
        }
        return default;
    }

    private static void Press(ushort key)
    {
        var inputs = new INPUT[2];
        inputs[0] = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = key } };
        inputs[1] = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = key, dwFlags = 2 } };
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    /// <summary>Writes to the console and the probe's log.</summary>
    private sealed class Tee(TextWriter a, TextWriter b) : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void Write(char value) { a.Write(value); b.Write(value); }
        public override void WriteLine(string? value) { a.WriteLine(value); b.WriteLine(value); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [LibraryImport("user32.dll")]
    private static partial uint SendInput(uint count, [In] INPUT[] inputs, int size);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hwnd);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? title);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
}
