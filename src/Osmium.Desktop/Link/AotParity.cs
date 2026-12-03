using System.Text.Json;
using Osmium.Desktop.Serialization;

namespace Osmium.Desktop.Link;

/// <summary>
/// <c>--selftest-aot-parity &lt;file&gt; [archives…]</c> in both executables: writes one JSON document with Core's and
/// Desktop's parts (and the link's sample messages), so the native build's document can be compared byte for byte with
/// the same machine's JIT build. Reads and writes nothing of the user's: its work folder is a new temporary folder,
/// removed afterwards.
/// </summary>
public static class AotParity
{
    /// <summary>Writes the document to <paramref name="output"/>; returns the exit code (0, or 1 with the reason on the
    /// error stream).</summary>
    /// <param name="corePart">Writes Core's part into the document, given the work folder (the executables pass
    /// <c>CoreParity.WriteAsync</c>, which only they and Core's tests can reach).</param>
    /// <param name="more">The executable's own part, if any.</param>
    public static async Task<int> RunAsync(string output, Func<Utf8JsonWriter, string, Task> corePart, Action<Utf8JsonWriter>? more = null)
    {
        string work = Path.Combine(Path.GetTempPath(), "osmium-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            using var fs = File.Create(output);
            using var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });
            w.WriteStartObject();
            await corePart(w, work);
            DesktopParity.Write(w);
            WriteLink(w);
            more?.Invoke(w);
            w.WriteEndObject();
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("The parity document could not be written: " + e.Message);
            return 1;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>One sample of each link message kind, as the link encodes it.</summary>
    private static void WriteLink(Utf8JsonWriter w)
    {
        w.WriteStartArray("link");
        foreach (var m in LinkSamples.All())
            w.WriteStringValue(System.Text.Encoding.UTF8.GetString(LinkCodec.Encode(m)));
        w.WriteEndArray();
    }
}
