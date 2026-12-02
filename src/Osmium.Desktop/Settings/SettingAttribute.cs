using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace Osmium.Desktop.Settings;

public enum SettingEditor { Auto, Slider, FolderPath, FilePath, Password, Multiline, ByteSize, Radio, StringList }

[AttributeUsage(AttributeTargets.Class)]
public sealed class SettingsCategoryAttribute(string name) : Attribute
{
    public string Name => name;
    public int Order { get; set; }
    /// <summary>Segoe Fluent Icons / MDL2 glyph code point.</summary>
    public string? Glyph { get; set; }
    public string? Description { get; set; }
}

/// <summary>Metadata that drives the generic settings renderer (no hand-built forms per setting).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SettingAttribute(string label) : Attribute
{
    public string Label => label;
    public string? Description { get; set; }
    public string? Group { get; set; }
    public int Order { get; set; }
    public double Min { get; set; } = double.NaN;
    public double Max { get; set; } = double.NaN;
    public double Step { get; set; } = 1;
    public string? Unit { get; set; }
    public bool Experimental { get; set; }
    public bool RequiresRestart { get; set; }
    public bool Advanced { get; set; }
    public bool Dangerous { get; set; }
    /// <summary>For on/off settings: a question asked before the risky change (see <see cref="WarnWhenOff"/>).</summary>
    public string? WarningText { get; set; }
    /// <summary>
    /// <see cref="WarningText"/> is asked when the box is turned off instead of on: for settings whose safe state is
    /// on, such as verifying every block.
    /// </summary>
    public bool WarnWhenOff { get; set; }
    /// <summary>"Prop", "!Prop" or "Prop=Value" referring to a sibling property.</summary>
    public string? VisibleWhen { get; set; }
    public string? EnabledWhen { get; set; }
    public SettingEditor Editor { get; set; } = SettingEditor.Auto;
    public string? Keywords { get; set; }
    /// <summary>
    /// For string settings: the name of a <c>public static string? Name(string value)</c> method on the settings
    /// class that returns an error message for an invalid value, or null for a valid one.
    /// </summary>
    public string? Validator { get; set; }
}

/// <summary>A renderable setting: either a reflected property or an engine codec parameter.</summary>
public sealed class SettingDescriptor
{
    public required string Category { get; init; }
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string? Description { get; init; }
    public string? Group { get; init; }
    public required Type ValueType { get; init; }
    public double Min { get; init; } = double.NaN;
    public double Max { get; init; } = double.NaN;
    public double Step { get; init; } = 1;
    public string? Unit { get; init; }
    public bool Experimental { get; init; }
    public bool RequiresRestart { get; init; }
    public bool Advanced { get; init; }
    public bool Dangerous { get; init; }
    public string? WarningText { get; init; }
    public bool WarnWhenOff { get; init; }
    public string? VisibleWhen { get; init; }
    public string? EnabledWhen { get; init; }
    public SettingEditor Editor { get; init; }
    public string? Keywords { get; init; }
    public object? Default { get; init; }
    public required Func<object?> Get { get; init; }
    public required Action<object?> Set { get; init; }
    public IReadOnlyList<string>? Choices { get; init; }
    /// <summary>Checks a string value: an error message, or null when it is valid (see <see cref="SettingAttribute.Validator"/>).</summary>
    public Func<string, string?>? TextValidator { get; init; }

    public bool Matches(string query) =>
        string.IsNullOrWhiteSpace(query) ||
        Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (Keywords?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
        Category.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>Validates a candidate value; returns an error message or null.</summary>
    public string? Validate(object? value)
    {
        if (value is null) return null;
        if (IsNumeric(ValueType))
        {
            double d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (!double.IsNaN(Min) && d < Min) return $"Must be at least {Min}{Unit}.";
            if (!double.IsNaN(Max) && d > Max) return $"Must be at most {Max}{Unit}.";
        }
        if (value is string s && TextValidator is not null) return TextValidator(s);
        return null;
    }

    public static bool IsNumeric(Type t) => t == typeof(int) || t == typeof(long) || t == typeof(double) || t == typeof(float);

    /// <summary>
    /// Whether turning an on/off setting to <paramref name="newValue"/> must first be confirmed with
    /// <see cref="WarningText"/>: turning it on, or turning it off for <see cref="WarnWhenOff"/> settings.
    /// </summary>
    public bool NeedsConfirmation(bool newValue) => WarningText is not null && newValue != WarnWhenOff;

    /// <summary>
    /// Whether the number box groups digits ("600,000"). Only settings whose range goes above 65 535 do (iteration
    /// counts, memory sizes); ports, levels, counts and other values up to 65 535 show plain digits ("46510").
    /// </summary>
    public bool GroupDigits => double.IsNaN(Max) || Max > 65535;
}

public static class SettingReflector
{
    /// <summary>
    /// The category properties of <see cref="OsmiumSettings"/>, in declaration order. Each entry knows its section's
    /// type at compile time, so the reflection below over that type's properties and validators stays visible to the
    /// trimming and native-build analysis. A test checks this list against the properties reflection finds.
    /// </summary>
    internal static readonly IReadOnlyList<SettingsCategoryEntry> CategoryList =
    [
        Entry(nameof(OsmiumSettings.General), s => s.General),
        Entry(nameof(OsmiumSettings.Compression), s => s.Compression),
        Entry(nameof(OsmiumSettings.Codecs), s => s.Codecs),
        Entry(nameof(OsmiumSettings.Filters), s => s.Filters),
        Entry(nameof(OsmiumSettings.Analysis), s => s.Analysis),
        Entry(nameof(OsmiumSettings.Performance), s => s.Performance),
        Entry(nameof(OsmiumSettings.Security), s => s.Security),
        Entry(nameof(OsmiumSettings.Integration), s => s.Integration),
        Entry(nameof(OsmiumSettings.Watch), s => s.Watch),
        Entry(nameof(OsmiumSettings.Cluster), s => s.Cluster),
        Entry(nameof(OsmiumSettings.Experimental), s => s.Experimental),
    ];

    private const DynamicallyAccessedMemberTypes SectionMembers = DynamicallyAccessedMemberTypes.PublicProperties
        | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicMethods;

    private static SettingsCategoryEntry Entry<[DynamicallyAccessedMembers(SectionMembers)] T>(string property, Func<OsmiumSettings, T> section)
        where T : class, new() =>
        new(property, typeof(T), (root, list) => DescribeCategory(list, property, section(root)));

    /// <summary>Builds descriptors for every [Setting] property of every [SettingsCategory] sub-object.</summary>
    public static List<SettingDescriptor> Describe(OsmiumSettings root)
    {
        var list = new List<SettingDescriptor>();
        foreach (var c in CategoryList)
            if (c.Type.GetCustomAttribute<SettingsCategoryAttribute>() is not null) c.Describe(root, list);
        return list;
    }

    private static void DescribeCategory<[DynamicallyAccessedMembers(SectionMembers)] T>(List<SettingDescriptor> list, string property, T section)
        where T : class, new()
    {
        var cat = typeof(T).GetCustomAttribute<SettingsCategoryAttribute>()!;
        var defaults = new T();
        foreach (var p in typeof(T).GetProperties())
        {
            var a = p.GetCustomAttribute<SettingAttribute>();
            if (a is null) continue;
            var pp = p;
            list.Add(new SettingDescriptor
            {
                Category = cat.Name, Key = $"{property}.{p.Name}", Label = a.Label, Description = a.Description,
                Group = a.Group, ValueType = p.PropertyType, Min = a.Min, Max = a.Max, Step = a.Step, Unit = a.Unit,
                Experimental = a.Experimental, RequiresRestart = a.RequiresRestart, Advanced = a.Advanced, Dangerous = a.Dangerous,
                WarningText = a.WarningText, WarnWhenOff = a.WarnWhenOff, VisibleWhen = a.VisibleWhen, EnabledWhen = a.EnabledWhen, Editor = a.Editor,
                Keywords = a.Keywords, Default = p.GetValue(defaults),
                Get = () => pp.GetValue(section), Set = v => pp.SetValue(section, Coerce(v, pp.PropertyType)),
                Choices = p.PropertyType.IsEnum ? Enum.GetNames(p.PropertyType) : null,
                TextValidator = a.Validator is null ? null : ValidatorOf(typeof(T), a.Validator),
            });
        }
    }

    private static Func<string, string?> ValidatorOf([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type section, string method) =>
        (section.GetMethod(method, BindingFlags.Public | BindingFlags.Static, [typeof(string)]) is { } m && m.ReturnType == typeof(string)
            ? m.CreateDelegate<Func<string, string?>>()
            : throw new InvalidOperationException($"{section.Name}.{method}: expected public static string? {method}(string)."));

    public static IReadOnlyList<(string Name, int Order, string? Glyph, string? Description)> Categories(OsmiumSettings root) =>
        CategoryList
            .Select(c => c.Type.GetCustomAttribute<SettingsCategoryAttribute>())
            .Where(a => a is not null)
            .Select(a => (a!.Name, a.Order, a.Glyph, a.Description))
            .OrderBy(c => c.Order).ToList();

    public static object? Coerce(object? v, Type t)
    {
        if (v is null) return null;
        if (t.IsInstanceOfType(v)) return v;
        if (t.IsEnum) return v is string s ? Enum.Parse(t, s) : Enum.ToObject(t, v);
        if (t == typeof(List<string>)) return v is string str ? str.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : v;
        return Convert.ChangeType(v, t, CultureInfo.InvariantCulture);
    }

    /// <summary>Evaluates "Prop", "!Prop" or "Prop=Value" against sibling settings in the same section.</summary>
    public static bool Evaluate(string? condition, IReadOnlyList<SettingDescriptor> all, string category)
    {
        if (string.IsNullOrWhiteSpace(condition)) return true;
        bool negate = condition.StartsWith('!');
        string expr = negate ? condition[1..] : condition;
        string name = expr, expected = "True";
        int eq = expr.IndexOf('=');
        if (eq > 0) { name = expr[..eq]; expected = expr[(eq + 1)..]; }
        var d = all.FirstOrDefault(x => x.Category == category && x.Key.EndsWith("." + name, StringComparison.Ordinal))
                ?? all.FirstOrDefault(x => x.Key.EndsWith("." + name, StringComparison.Ordinal));
        if (d is null) return true;
        bool result = string.Equals(Convert.ToString(d.Get(), CultureInfo.InvariantCulture), expected, StringComparison.OrdinalIgnoreCase);
        return negate ? !result : result;
    }
}

/// <summary>One category property of <see cref="OsmiumSettings"/>: its name, its section type and how to describe it.</summary>
internal sealed record SettingsCategoryEntry(string Property, Type Type, Action<OsmiumSettings, List<SettingDescriptor>> Describe);
