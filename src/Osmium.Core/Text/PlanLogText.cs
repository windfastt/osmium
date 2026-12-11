using System.Globalization;
using System.Text.Json;

namespace Osmium.Core.Text;

/// <summary>The plan log an .osa stores (a JSON list of lines, FORMAT metadata "plan"), made safe to show.</summary>
public static class PlanLogText
{
    /// <summary>How many characters of one line are shown. A real line is at most a few hundred.</summary>
    public const int LineMax = 2_000;

    /// <summary>How many lines are shown. A real log has a handful per group of files, and a few dozen groups.</summary>
    public const int LinesMax = 5_000;

    /// <summary>
    /// The lines of a stored plan log, each escaped with <see cref="DisplayText.Escape(string, int)"/> and shown in at
    /// most <see cref="LineMax"/> characters. After <see cref="LinesMax"/> lines the rest is counted, not read, and
    /// shown as "… N more lines"; a log that is not a list of strings shows what came before the fault and a note.
    /// </summary>
    public static IReadOnlyList<string> Lines(ReadOnlySpan<byte> json)
    {
        var lines = new List<string>();
        long more = 0;
        try
        {
            var reader = new Utf8JsonReader(json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw new JsonException();
            while (true)
            {
                if (!reader.Read()) throw new JsonException();
                if (reader.TokenType == JsonTokenType.EndArray) break;
                if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null)) throw new JsonException();
                if (lines.Count < LinesMax)
                    lines.Add(reader.TokenType == JsonTokenType.Null ? "" : DisplayText.Escape(reader.GetString()!, LineMax));
                else more++;
            }
            if (reader.Read()) throw new JsonException();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            AddMore(lines, more);
            lines.Add("(the rest of the plan log cannot be read)");
            return lines;
        }
        AddMore(lines, more);
        return lines;
    }

    private static void AddMore(List<string> lines, long more)
    {
        if (more > 0)
            lines.Add("… " + more.ToString("N0", CultureInfo.InvariantCulture) + (more == 1 ? " more line" : " more lines"));
    }
}
