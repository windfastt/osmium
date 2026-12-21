using Osmium.Core.Archives;

namespace Osmium.Core.Tests.Foreign;

/// <summary>
/// No text a user sees calls a method or format by a trademark ("Deflate64", "ZIP64") or names a product: not the
/// methods and details of any archive Osmium opens, and not the string literals or the markup text of the tray, the
/// window, the desktop code, the command-line tool or the engine. The command-line test project checks every run's
/// output the same way.
/// </summary>
public class UserTextNamesTests
{
    private static readonly string[] Forbidden =
        ["Deflate64", "Deflate 64", "ZIP64", "Zip64", "WinZip", "WinRAR", "7-Zip", "PKZIP", "PKWARE", "Bandizip", "PeaZip", "NanaZip"];

    /// <summary>The accepted exceptions: (file, text, reason). The first two are engine strings that the app shows and
    /// the command-line tool may print, nominative uses covered by the trademark sentence of the notices, reworded
    /// together with the codec registry; the third is an error message that is to be reworded where it is.</summary>
    private static readonly (string File, string Text, string Reason)[] Allowed =
    [
        ("src/Osmium.Core/Codecs/StandardCodecs.cs", "The 7-Zip algorithm.", "the LZMA codec's description names where the algorithm comes from"),
        ("src/Osmium.Core/Analysis/Sniffer.cs", "7-Zip", "the detected-type label for 7z files; rules may match on it, so it is not renamed in this release"),
        ("src/Osmium.Core/Archives/Zip/ZipHeaders.cs", "No ZIP64 end of central directory.", "the ZIP writer's read-back of a file it has just written; to be reworded in that file"),
    ];

    private static string? FirstForbidden(string text) =>
        Forbidden.FirstOrDefault(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    public static TheoryData<string> Fixtures() => [.. ForeignData.AllFixtures()];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void MethodsAndDetailsOfEveryFixtureUseGenericNames(string fixture)
    {
        using var s = ArchiveSources.Open(ForeignData.Fixture(fixture.Split('/')), new ArchiveOpenOptions { Password = () => fixture.Contains("headers") ? "Pässwörd ü" : null },
            TestContext.Current.CancellationToken);
        foreach (var item in s.Items)
            Assert.Null(FirstForbidden(item.Method ?? ""));
        foreach (var d in s.Details)
            Assert.Null(FirstForbidden(d.Label + " " + d.Value));
        Assert.Null(FirstForbidden(s.FormatName));
    }

    [Fact]
    public void MethodsAndDetailsOfGeneratedArchivesUseGenericNames()
    {
        using var t = new TempDir();
        (string, byte[])[] tree = [("a/b.txt", ForeignData.Text(1000)), ("a/", [])];
        foreach (var (name, data) in new[]
        {
            ("g.zip", ForeignData.Zip(tree)), ("g.tar", ForeignData.Tar(tree)), ("g.tgz", ForeignData.GZip(ForeignData.Tar(tree))),
            ("g.gz", ForeignData.GZip(tree[0].Item2)), ("g.bz2", ForeignData.BZip2(tree[0].Item2)), ("g.zst", ForeignData.Zstd(tree[0].Item2)),
        })
        {
            using var s = ArchiveSources.Open(ForeignData.Write(t, name, data), null, TestContext.Current.CancellationToken);
            foreach (var item in s.Items) Assert.Null(FirstForbidden(item.Method ?? ""));
            foreach (var d in s.Details) Assert.Null(FirstForbidden(d.Label + " " + d.Value));
        }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Osmium.sln"))) return dir.FullName;
        throw new InvalidOperationException("Osmium.sln was not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void StringLiteralsOfTheAppTheToolAndTheEngineUseGenericNames()
    {
        string root = RepoRoot();
        var problems = new List<string>();
        int literals = 0;
        bool sawAllowed = false;
        foreach (var project in new[] { "Osmium.Tray", "Osmium.Ui", "Osmium.Desktop", "Osmium.Cli", "Osmium.Core" })
        {
            string dir = Path.Combine(root, "src", project);
            Assert.True(Directory.Exists(dir), $"{dir} does not exist: the list of projects is out of date");
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                bool markup = file.EndsWith(".axaml", StringComparison.Ordinal);
                if (!markup && !file.EndsWith(".cs", StringComparison.Ordinal)) continue;
                string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (rel.Contains("/obj/", StringComparison.Ordinal) || rel.Contains("/bin/", StringComparison.Ordinal)) continue;
                string content = File.ReadAllText(file);
                foreach (string lit in markup ? MarkupTexts(content) : StringLiterals(content))
                {
                    literals++;
                    string text = lit;
                    foreach (var (f, allowed, _) in Allowed)
                        if (f == rel && text.Contains(allowed, StringComparison.Ordinal))
                        {
                            sawAllowed = true;
                            text = text.Replace(allowed, "", StringComparison.Ordinal);
                        }
                    if (FirstForbidden(text) is { } word) problems.Add($"{rel}: {word} in \"{lit}\"");
                }
            }
        }
        Assert.Empty(problems);
        Assert.True(literals > 1000, $"only {literals} string literals were found");
        Assert.True(sawAllowed, "the allowed exceptions were not found; update the list");
    }

    /// <summary>Every attribute value and text node of a markup file (.axaml); nothing from comments.</summary>
    internal static List<string> MarkupTexts(string markup)
    {
        var doc = System.Xml.Linq.XDocument.Parse(markup);
        return [.. doc.Descendants().SelectMany(e => e.Attributes().Select(a => a.Value)
            .Concat(e.Nodes().OfType<System.Xml.Linq.XText>().Select(t => t.Value)))];
    }

    /// <summary>The text of every string literal in <paramref name="code"/>, interpolation holes left out; nothing from
    /// comments.</summary>
    internal static List<string> StringLiterals(string code)
    {
        var lexer = new Lexer(code);
        lexer.Code(inHole: false);
        return lexer.Found;
    }

    /// <summary>A C# tokenizer just deep enough to tell literals from comments: literals are read first, so a comment
    /// marker inside one is text, and comments are skipped whole, so a literal inside one is not.</summary>
    private sealed class Lexer(string s)
    {
        private int _i;
        public List<string> Found { get; } = [];

        private char At(int k) => _i + k < s.Length ? s[_i + k] : '\0';

        /// <summary>Code up to the end, or (in an interpolation hole) up to the brace that closes it.</summary>
        public void Code(bool inHole)
        {
            int depth = 0;
            while (_i < s.Length)
            {
                char c = s[_i];
                if (c == '/' && At(1) == '/') { while (_i < s.Length && s[_i] != '\n') _i++; }
                else if (c == '/' && At(1) == '*')
                {
                    int end = s.IndexOf("*/", _i + 2, StringComparison.Ordinal);
                    _i = end < 0 ? s.Length : end + 2;
                }
                else if (c == '\'') Character();
                else if (StringStart() is var (dollars, verbatim, quotes, length) && length > 0) { _i += length; Found.Add(String(dollars, verbatim, quotes)); }
                else if (inHole && c == '{') { depth++; _i++; }
                else if (inHole && c == '}') { if (depth-- == 0) return; _i++; }
                else _i++;
            }
        }

        private void Character()
        {
            _i++;
            while (_i < s.Length && s[_i] != '\'' && s[_i] != '\n') _i += s[_i] == '\\' ? 2 : 1;
            _i++;
        }

        /// <summary>At a string's opening: its '$' count, whether it is verbatim, its quote count (3 or more: raw) and the
        /// length of the opening; length 0 when no string starts here.</summary>
        private (int Dollars, bool Verbatim, int Quotes, int Length) StringStart()
        {
            int k = 0, dollars = 0;
            bool verbatim = false;
            while (At(k) == '$' || At(k) == '@')
            {
                if (At(k) == '$') dollars++; else verbatim = true;
                k++;
            }
            if (At(k) != '"' || (k > 0 && _i > 0 && (char.IsLetterOrDigit(s[_i - 1]) || s[_i - 1] == '_'))) return (0, false, 0, 0);
            int quotes = 0;
            while (At(k + quotes) == '"') quotes++;
            if (quotes == 2) quotes = 1; // "": an empty string
            return (dollars, verbatim, quotes, k + quotes);
        }

        /// <summary>The text of a string whose opening was just read, holes left out.</summary>
        private string String(int dollars, bool verbatim, int quotes)
        {
            var text = new System.Text.StringBuilder();
            bool raw = quotes >= 3;
            int braces = Math.Max(1, dollars);
            while (_i < s.Length)
            {
                char c = s[_i];
                if (raw && c == '"' && Count('"') >= quotes) { _i += quotes; break; }
                if (!raw && c == '"')
                {
                    if (verbatim && At(1) == '"') { text.Append('"'); _i += 2; continue; }
                    _i++;
                    break;
                }
                if (!raw && !verbatim && c == '\\')
                {
                    if (At(1) is '"' or '\\' or '\'') text.Append(At(1));
                    else text.Append(s, _i, Math.Min(2, s.Length - _i));
                    _i += 2;
                    continue;
                }
                if (!raw && !verbatim && c == '\n') break; // an unterminated string: stop at the line's end
                if (dollars > 0 && c == '{')
                {
                    int n = Count('{');
                    if (!raw && n >= 2) { text.Append('{'); _i += 2; continue; }
                    if (n >= braces)
                    {
                        text.Append(s, _i, n - braces);
                        _i += n;
                        Code(inHole: true);
                        _i += braces;
                        continue;
                    }
                }
                text.Append(c);
                _i++;
            }
            return text.ToString();
        }

        private int Count(char c)
        {
            int n = 0;
            while (At(n) == c) n++;
            return n;
        }
    }

    [Fact]
    public void TheLexerReadsVerbatimStringsCommentsInsideLiteralsAndLiteralsInsideComments()
    {
        // a verbatim string that ends in a backslash
        Assert.Equal([@"C:\dir\", "ZIP64"], StringLiterals("""var a = @"C:\dir\" + "ZIP64";"""));
        // comment markers inside literals are text
        Assert.Equal(["/* ZIP64 */", "see https://example.org // ZIP64", "x"], StringLiterals("""f("/* ZIP64 */", "see https://example.org // ZIP64"); g("x");"""));
        // literals inside comments are not text a user sees
        Assert.Equal(["kept"], StringLiterals("""
            // say "ZIP64"
            /* and "WinZip" */ h("kept"); // "7-Zip"
            """));
        // and the other shapes: escapes, interpolation holes with strings in them, characters, raw strings
        Assert.Equal(["a \"q\" b", "inner", "n=, ", "'", "raw ZIP64 \"x\" end"],
            StringLiterals(""""s("a \"q\" b"); t($"n={(b ? "inner" : x)}, {y}"); c('"'); d("'"); r("""raw ZIP64 "x" end""");""""));
    }

}
