using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Osmium.Desktop.Settings;

/// <summary>
/// Makes settings read from a file safe to use: a missing or null section or list becomes its default, a number outside
/// its setting's range is clamped into it, and an enum value this version does not know (a newer version's choice, or a
/// typo) takes the setting's default and is reported. Used by <see cref="SettingsStore.Load"/> and
/// <see cref="OsmiumSettings.Clone"/>, so nothing else ever sees a null section.
/// </summary>
public static class SettingsNormalizer
{
    /// <summary>Repairs <paramref name="s"/> in place; one line per repair the user should hear about.</summary>
    public static List<string> Normalize(OsmiumSettings s)
    {
        var warnings = new List<string>();
        s.General ??= new();
        s.Compression ??= new();
        s.Codecs ??= new();
        s.Filters ??= new();
        s.Analysis ??= new();
        s.Performance ??= new();
        s.Security ??= new();
        s.Integration ??= new();
        s.Watch ??= new();
        s.Cluster ??= new();
        s.Experimental ??= new();
        s.Watch.Folders ??= [];
        s.Watch.Folders.RemoveAll(f => f is null || string.IsNullOrWhiteSpace(f.Path));
        var folderDefaults = new WatchFolderConfig();
        foreach (var f in s.Watch.Folders)
        {
            if (!Enum.IsDefined(f.Profile))
            {
                warnings.Add($"Watch folder {f.Path}: a profile this version does not know was replaced by {folderDefaults.Profile}.");
                f.Profile = folderDefaults.Profile;
            }
            f.Include ??= folderDefaults.Include;
            f.Exclude ??= folderDefaults.Exclude;
            f.OutputSubfolder ??= folderDefaults.OutputSubfolder;
            f.SettleSeconds = Math.Clamp(f.SettleSeconds, 0, 86_400);
            f.MinSize = Math.Max(0, f.MinSize);
        }

        foreach (var d in SettingReflector.Describe(s))
        {
            object? value = d.Get();
            if (value is null)
            {
                d.Set(d.ValueType == typeof(List<string>) && d.Default is null ? new List<string>()
                    : d.Default is List<string> list ? new List<string>(list) : d.Default);
                continue;
            }
            if (d.ValueType.IsEnum && !Enum.IsDefined(d.ValueType, value))
            {
                warnings.Add($"{d.Label}: a value this version does not know was replaced by the default, {d.Default}.");
                d.Set(d.Default);
                continue;
            }
            if (double.IsNaN(d.Min) && double.IsNaN(d.Max)) continue;
            double lo = double.IsNaN(d.Min) ? double.MinValue : d.Min, hi = double.IsNaN(d.Max) ? double.MaxValue : d.Max;
            switch (value)
            {
                case int i when i < lo || i > hi: d.Set((int)Math.Clamp(i, lo, hi)); break;
                case long l when l < lo || l > hi: d.Set((long)Math.Clamp(l, lo, hi)); break;
                case double x when !double.IsFinite(x): d.Set(d.Default); break;
                case double x when x < lo || x > hi: d.Set(Math.Clamp(x, lo, hi)); break;
            }
        }
        return warnings;
    }
}

/// <summary>
/// Reads an enum by name (any case) or number and writes its name, as the settings file always has. A name this version
/// does not know reads as a value outside the enum, which <see cref="SettingsNormalizer"/> replaces by the setting's
/// default and reports, instead of failing the whole file.
/// </summary>
internal sealed class LenientEnumConverter<T> : JsonConverter<T> where T : struct, Enum
{
    /// <summary>The value an unknown name reads as (never a defined value of Osmium's setting enums).</summary>
    internal static T Unknown
    {
        get
        {
            int v = int.MinValue;
            return Unsafe.As<int, T>(ref v);
        }
    }

    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return Unknown;
        if (reader.TokenType == JsonTokenType.Number)
            return reader.TryGetInt32(out int n) && Enum.IsDefined(Unsafe.As<int, T>(ref n)) ? Unsafe.As<int, T>(ref n) : Unknown;
        if (reader.TokenType == JsonTokenType.String)
            return Enum.TryParse<T>(reader.GetString(), ignoreCase: true, out var v) && Enum.IsDefined(v) ? v : Unknown;
        throw new JsonException($"Expected a name or a number for {typeof(T).Name}.");
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
