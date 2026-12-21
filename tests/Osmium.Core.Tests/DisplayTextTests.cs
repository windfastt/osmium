using Osmium.Core.Text;

namespace Osmium.Core.Tests;

public class DisplayTextTests
{
    [Theory]
    [InlineData("a\u001b[31mred", "a\\u001b[31mred")]               // ESC: a terminal colour sequence stays inert
    [InlineData("nul\0here", "nul\\u0000here")]
    [InlineData("del\u007f", "del\\u007f")]
    [InlineData("next\u0085line", "next\\u0085line")]                // C1 NEL
    [InlineData("tab\tand\nline", "tab\\u0009and\\u000aline")]
    [InlineData("invoice\u202Efdp.exe", "invoice<U+202E>fdp.exe")]  // RIGHT-TO-LEFT OVERRIDE
    [InlineData("a\u2066b\u2069c", "a<U+2066>b<U+2069>c")]
    [InlineData("\u061C\u200E\u200F\u202A\u202B\u202C\u202D\u2067\u2068", "<U+061C><U+200E><U+200F><U+202A><U+202B><U+202C><U+202D><U+2067><U+2068>")]
    public void ControlAndDirectionCharactersBecomeVisible(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input));

    [Fact]
    public void LoneSurrogatesBecomeMarkers()
    {
        Assert.Equal("a<U+D800>b", DisplayText.Escape("a\uD800b"));
        Assert.Equal("a<U+DC00>b", DisplayText.Escape("a\uDC00b"));
        Assert.Equal("<U+D83D>", DisplayText.Escape("\uD83D"));                // a high surrogate at the end
        Assert.Equal("<U+DE00><U+D83D>", DisplayText.Escape("\uDE00\uD83D")); // a pair in the wrong order
        Assert.NotEqual(DisplayText.Escape("a\uD800"), DisplayText.Escape("a\uFFFD"));
    }

    [Theory]
    [InlineData("pay\u200Bpal.exe", "pay<U+200B>pal.exe")]           // ZERO WIDTH SPACE
    [InlineData("pay\u200Cpal", "pay<U+200C>pal")]                   // ZWNJ between Latin letters
    [InlineData("pay\u200Dpal", "pay<U+200D>pal")]                   // ZWJ between Latin letters
    [InlineData("\u2060\u2061\u2062\u2063\u2064", "<U+2060><U+2061><U+2062><U+2063><U+2064>")]
    [InlineData("bom\uFEFF.txt", "bom<U+FEFF>.txt")]
    [InlineData("soft\u00ADhyphen", "soft<U+00AD>hyphen")]
    [InlineData("a\u180Eb", "a<U+180E>b")]                           // MONGOLIAN VOWEL SEPARATOR
    [InlineData("\u0600x", "<U+0600>x")]                             // ARABIC NUMBER SIGN (format)
    [InlineData("a\uFFF9b\uFFFBc", "a<U+FFF9>b<U+FFFB>c")]           // interlinear annotation
    public void FormatCharactersBecomeVisible(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input));

    [Theory]
    [InlineData("a\U000E0001b", "a<U+E0001>b")]                       // LANGUAGE TAG
    [InlineData("x\U000E0041\U000E007F", "x<U+E0041><U+E007F>")]      // tag characters
    [InlineData("a\U0001D173b", "a<U+1D173>b")]                       // musical format character
    [InlineData("a\U0001BCA0b", "a<U+1BCA0>b")]                       // shorthand format character
    public void SupplementaryFormatCharactersAreReadWhole(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input));

    [Theory]
    [InlineData("line\u2028break", "line<U+2028>break")]
    [InlineData("para\u2029break", "para<U+2029>break")]
    public void LineAndParagraphSeparatorsBecomeVisible(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input));

    [Theory]
    [InlineData("a\u2065b", "a<U+2065>b")]                           // unassigned, default-ignorable
    [InlineData("a\uFFF0b", "a<U+FFF0>b")]
    [InlineData("a\U000E0002b", "a<U+E0002>b")]
    [InlineData("a\U000E0FFFb", "a<U+E0FFF>b")]
    [InlineData("a\u034Fb", "a<U+034F>b")]                           // COMBINING GRAPHEME JOINER
    [InlineData("\u3164.txt", "<U+3164>.txt")]                       // HANGUL FILLER: a blank-looking name
    [InlineData("\uFFA0.txt", "<U+FFA0>.txt")]
    [InlineData("a\u115F\u1160b", "a<U+115F><U+1160>b")]
    [InlineData("a\u17B4b", "a<U+17B4>b")]
    [InlineData("a\u180Bb", "a<U+180B>b")]                           // MONGOLIAN FREE VARIATION SELECTOR
    public void DefaultIgnorableCodePointsBecomeVisible(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input));

    [Theory]
    [InlineData("a\uFE0Fb", "a<U+FE0F>b")]                           // after a letter
    [InlineData("\uFE0F.txt", "<U+FE0F>.txt")]                       // at the start
    [InlineData("\u8FBB\U000E0100", "\u8FBB<U+E0100>")]               // ideographic variation selector
    [InlineData("1\uFE0Fx", "1<U+FE0F>x")]                           // a digit that is not a keycap
    public void VariationSelectorsWithoutASymbolBeforeThemBecomeVisible(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input));

    [Theory]
    [InlineData("\u263A\uFE0F\uFE0F", "\u263A\uFE0F<U+FE0F>")]                  // a second selector after a symbol
    [InlineData("\u263A\uFE0F\uFE0F\uFE0F", "\u263A\uFE0F<U+FE0F><U+FE0F>")]   // three of them
    [InlineData("\u263A\uFE0E\uFE0F", "\u263A\uFE0E<U+FE0F>")]                  // text then emoji presentation
    [InlineData("1\uFE0F\uFE0F\u20E3", "1<U+FE0F><U+FE0F><U+20E3>")]            // a keycap with a doubled selector
    [InlineData("1\uFE0F\u20E3\uFE0F", "1\uFE0F\u20E3<U+FE0F>")]                 // a selector after a keycap
    [InlineData("\u263A\uFE0F\u0301\uFE0F", "\u263A\uFE0F\u0301<U+FE0F>")]        // a combining mark between two selectors
    [InlineData("\u263A\uFE0F\u0301\uFE0F\u0302\uFE0F", "\u263A\uFE0F\u0301<U+FE0F><U+0302><U+FE0F>")] // a mark after a shown selector is shown too
    [InlineData("\u263A\uFE0E\u0301\uFE0F", "\u263A\uFE0E\u0301<U+FE0F>")]        // text presentation, a mark, then emoji
    [InlineData("\u263A\u0301\uFE0F", "\u263A\u0301\uFE0F")]                      // a mark before the only selector
    [InlineData("#\uFE0F\u20E3\u0301\uFE0F", "#\uFE0F\u20E3\u0301<U+FE0F>")]       // a keycap, a mark, then a selector
    [InlineData("\u263A\uFE0F\u0301\u263A\uFE0F", "\u263A\uFE0F\u0301\u263A\uFE0F")] // a new symbol keeps its own selector
    public void OnlyTheFirstVariationSelectorAfterASymbolIsKept(string input, string expected)
    {
        Assert.Equal(expected, DisplayText.Escape(input));
        Assert.NotEqual(DisplayText.Escape("\u263A\uFE0F"), DisplayText.Escape("\u263A\uFE0F\uFE0F"));
        Assert.NotEqual(DisplayText.Escape("\u263A\uFE0F\u0301"), DisplayText.Escape("\u263A\uFE0F\u0301\uFE0F"));
    }

    [Theory]
    [InlineData("\u2764\uFE0F.png")]                                  // heavy black heart + emoji presentation
    [InlineData("\u263A\uFE0E.txt")]                                  // text presentation
    [InlineData("\U0001F3F3\uFE0F\u200D\U0001F308.png")]              // rainbow flag
    [InlineData("1\uFE0F\u20E3 first.txt")]                           // keycap
    [InlineData("\U0001F44D\U0001F3FD ok.txt")]                       // skin tone modifier
    public void EmojiSequencesAreUnchanged(string input) => Assert.Same(input, DisplayText.Escape(input));

    [Theory]
    [InlineData("\u0301abc", "<U+0301>abc")]                          // a combining mark at the start
    [InlineData("a \u0301b", "a <U+0301>b")]                          // after a space
    [InlineData("a\u202E\u0301b", "a<U+202E><U+0301>b")]              // after an escaped character
    [InlineData("a\u0007\u0301", "a\\u0007<U+0301>")]
    [InlineData("\u0301\u0302", "<U+0301><U+0302>")]
    public void CombiningMarksWithoutABaseBecomeVisible(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input));

    [Theory]
    [InlineData("a\u0301\u0302b")]                                    // stacked marks on a letter
    [InlineData("\u0915\u094D\u200D\u0937")]                          // Devanagari half form with ZWJ
    [InlineData("\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645")]  // Persian with ZWNJ
    public void MarksAndJoinersInWordsAreUnchanged(string input) => Assert.Same(input, DisplayText.Escape(input));

    [Theory]
    [InlineData("a\u001bb", "a\\u001bb")]
    [InlineData("a\\u001bb", "a\\u005cu001bb")]                       // a name that spells an escape
    [InlineData("a\u202Eb", "a<U+202E>b")]
    [InlineData("a<U+202E>b", "a<U+003C>U+202E>b")]                   // a name that spells a marker
    [InlineData("a<U+D800>", "a<U+003C>U+D800>")]
    [InlineData("\\\u001b", "\\\\u001b")]                              // a backslash before an escape
    public void DifferentNamesNeverLookTheSame(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input));

    [Theory]
    [InlineData("C:\\Users\\me\\file.txt")]                            // backslashes in paths stay as they are
    [InlineData("a < b.txt")]
    [InlineData("<Unknown>")]
    [InlineData("\\x\\")]
    public void BackslashesAndAngleBracketsThatSpellNothingAreUnchanged(string input) =>
        Assert.Same(input, DisplayText.Escape(input));

    [Theory]
    [InlineData("")]
    [InlineData("plain name.txt")]
    [InlineData("ünïcödé — файл.txt")]
    [InlineData("報告書 2026.docx")]
    [InlineData("מסמך.pdf")]                    // right-to-left letters are not direction controls
    [InlineData("photo \U0001F600\U0001F1E9\U0001F1EA.jpg")]                  // surrogate pairs, a flag
    [InlineData("\U0001F469\u200D\U0001F469\u200D\U0001F467 family.png")]    // zero-width joiners in an emoji
    public void OtherTextIsUnchanged(string input) => Assert.Same(input, DisplayText.Escape(input));

    [Fact]
    public void EscapingKeepsWhatSurroundsTheCharacter() =>
        Assert.Equal("😀\\u001b😀<U+202E>報", DisplayText.Escape("😀\u001b😀\u202E報"));

    [Fact]
    public void ShortTextIsNotCapped() => Assert.Same("plain", DisplayText.Escape("plain", 5));

    [Fact]
    public void LongTextIsCappedWithAnEllipsis()
    {
        Assert.Equal("abcd…", DisplayText.Escape("abcdefgh", 5));
        Assert.Equal(DisplayText.MetadataMax, DisplayText.Escape(new string('x', 10_000_000), DisplayText.MetadataMax).Length);
    }

    [Theory]
    [InlineData("ab\u202Ecdefghijkl", 12, "ab<U+202E>c…")]
    [InlineData("ab\u202Ecdefghijkl", 11, "ab<U+202E>…")]
    [InlineData("ab\u202Ecdefghijkl", 10, "ab…")]                       // the marker would be cut: it goes whole
    [InlineData("ab\u001bcdefgh", 8, "ab…")]
    [InlineData("ab\U0001F600cdefgh", 4, "ab…")]                        // never half of a surrogate pair
    [InlineData("ab\U0001F600cdefgh", 5, "ab\U0001F600…")]
    public void TheEllipsisNeverCutsAMarker(string input, int max, string expected) =>
        Assert.Equal(expected, DisplayText.Escape(input, max));

    [Fact]
    public void TextThatFitsExactlyIsNotCapped() =>
        Assert.Equal("ab<U+202E>", DisplayText.Escape("ab\u202E", 10));

    public static TheoryData<string> Names => new()
    {
        "a\u001b[31mred", "invoice\u202Efdp.exe", "pay\u200Bpal.exe", "a\\u001bb", "a<U+202E>b", "\\\u001b", "a\uD800b",
        "\u0301abc", "a\u202E\u0301b", "\u2764\uFE0F.png", "a\uFE0Fb", "\U0001F3F3\uFE0F\u200D\U0001F308", "<\uFE0F", "\\\uFE0F",
        "\u0915\u094D\u200D\u0937", "x\U000E0041", "line\u2028break", "C:\\Users\\me", "\U0001F469\u200D\U0001F469\u200D\U0001F467",
        "\u263A\uFE0F\uFE0F", "1\uFE0F\uFE0F\u20E3",
    };

    [Theory]
    [MemberData(nameof(Names))]
    public void AMessageThatHoldsAnEscapedNameKeepsIt(string name)
    {
        string escaped = DisplayText.Escape(name);
        Assert.Equal(escaped, DisplayText.Message(escaped));
        Assert.Equal("error: " + escaped + ": damaged", DisplayText.Message("error: " + escaped + ": damaged"));
    }

    [Theory]
    [InlineData("C:\\Users\\me\\a.txt: access denied", "C:\\Users\\me\\a.txt: access denied")]
    [InlineData("<U+202E> stays", "<U+202E> stays")]
    [InlineData("raw \u202E and \u001b", "raw <U+202E> and \\u001b")]
    public void AMessageMakesTheSameCharactersVisibleAndLeavesEscapesAlone(string input, string expected) =>
        Assert.Equal(expected, DisplayText.Message(input));

    [Fact]
    public void AJoinerBesideASymbolThatIsNotAnEmojiBecomesVisible() =>
        Assert.Equal("<<U+200D>\U0001F600", DisplayText.Escape("<\u200D\U0001F600"));

    [Theory]
    [InlineData("short", 10, "short")]
    [InlineData("abcdefghij", 5, "abcd…")]
    [InlineData("abc😀def", 5, "abc…")]              // the pair is kept whole or not at all
    [InlineData("ab<U+202E>cdef", 8, "ab…")]          // a marker is kept whole or not at all
    [InlineData("ab<U+E0001>cdef", 10, "ab…")]       // a marker for a character outside the BMP too
    [InlineData("ab<U+10FFFF>cd", 11, "ab…")]
    [InlineData("ab\\u001bcdef", 6, "ab…")]
    [InlineData("ab\\u001bcdef", 9, "ab\\u001b…")]
    [InlineData("abcdef", 0, "")]
    [InlineData("abcdef", 1, "…")]
    public void TruncatingNeverCutsAPairOrAMarker(string input, int max, string expected)
    {
        string cut = DisplayText.Truncate(input, max);
        Assert.Equal(expected, cut);
        Assert.True(cut.Length <= max);
    }
}
