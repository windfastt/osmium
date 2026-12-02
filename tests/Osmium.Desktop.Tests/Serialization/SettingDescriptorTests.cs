using System.Collections;
using System.Globalization;
using System.Reflection;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests.Serialization;

/// <summary>
/// The settings descriptors come from an explicit list of categories, so a native build keeps every property they
/// read; these tests hold them to what reflection over <see cref="OsmiumSettings"/> found before.
/// </summary>
public class SettingDescriptorTests
{
    /// <summary>Every category property reflection finds, in declaration order: the list must name each of them.</summary>
    [Fact]
    public void TheCategoryListNamesEveryCategoryPropertyInOrder()
    {
        var reflected = typeof(OsmiumSettings).GetProperties()
            .Where(p => p.PropertyType.GetCustomAttribute<SettingsCategoryAttribute>() is not null)
            .Select(p => (p.Name, p.PropertyType)).ToList();
        Assert.Equal(reflected, SettingReflector.CategoryList.Select(c => (c.Property, c.Type)));
        Assert.Equal(11, reflected.Count);
    }

    /// <summary>The descriptors as reflection built them before the explicit category list (the earlier code).</summary>
    private static List<(string Category, string Key, SettingAttribute A, Type ValueType, object? Default, object? Value, string[]? Choices, string? Validator)> Reflected(OsmiumSettings root)
    {
        var list = new List<(string, string, SettingAttribute, Type, object?, object?, string[]?, string?)>();
        foreach (var catProp in root.GetType().GetProperties().Where(p => p.PropertyType.GetCustomAttribute<SettingsCategoryAttribute>() is not null))
        {
            var cat = catProp.PropertyType.GetCustomAttribute<SettingsCategoryAttribute>()!;
            var section = catProp.GetValue(root)!;
            var defaults = Activator.CreateInstance(catProp.PropertyType)!;
            foreach (var p in catProp.PropertyType.GetProperties())
            {
                var a = p.GetCustomAttribute<SettingAttribute>();
                if (a is null) continue;
                list.Add((cat.Name, $"{catProp.Name}.{p.Name}", a, p.PropertyType, p.GetValue(defaults), p.GetValue(section),
                    p.PropertyType.IsEnum ? Enum.GetNames(p.PropertyType) : null, a.Validator));
            }
        }
        return list;
    }

    private static string Show(object? v) => v switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        IEnumerable e => "[" + string.Join(",", e.Cast<object?>().Select(Show)) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    [Fact]
    public void DescribeGivesTheSameDescriptorsInTheSameOrder()
    {
        var s = new OsmiumSettings();
        s.General.Theme = ThemeMode.Dark;
        s.Compression.Excludes = ["a", "<&>"];
        s.Cluster.ClusterKey = "key";
        s.Watch.Enabled = true;

        var before = Reflected(s);
        var now = SettingReflector.Describe(s);
        Assert.Equal(before.Select(b => b.Key), now.Select(d => d.Key));
        for (int i = 0; i < now.Count; i++)
        {
            var (category, key, a, type, def, value, choices, validator) = before[i];
            var d = now[i];
            Assert.Equal(
                (category, key, a.Label, a.Description, a.Group, type, a.Min, a.Max, a.Step, a.Unit, a.Experimental, a.RequiresRestart,
                    a.Advanced, a.Dangerous, a.WarningText, a.WarnWhenOff, a.VisibleWhen, a.EnabledWhen, a.Editor, a.Keywords),
                (d.Category, d.Key, d.Label, d.Description, d.Group, d.ValueType, d.Min, d.Max, d.Step, d.Unit, d.Experimental, d.RequiresRestart,
                    d.Advanced, d.Dangerous, d.WarningText, d.WarnWhenOff, d.VisibleWhen, d.EnabledWhen, d.Editor, d.Keywords));
            Assert.Equal(Show(def), Show(d.Default));
            Assert.Equal(Show(value), Show(d.Get()));
            Assert.Equal(choices, d.Choices);
            Assert.Equal(validator is null, d.TextValidator is null);
            if (d.TextValidator is null) continue;
            var section = s.GetType().GetProperty(key[..key.IndexOf('.')])!.PropertyType;
            var method = section.GetMethod(validator!, BindingFlags.Public | BindingFlags.Static, [typeof(string)])!;
            foreach (var text in new[] { "", "x", "0123456789abcdef0123456789abcdef", " " })
                Assert.Equal(method.Invoke(null, [text]), d.TextValidator(text));
        }
        Assert.True(now.Count > 60, $"only {now.Count} settings");
    }

    [Fact]
    public void SetWritesTheSectionOfTheDescribedSettings()
    {
        var s = new OsmiumSettings();
        var all = SettingReflector.Describe(s);
        all.Single(d => d.Key == "General.Theme").Set("Light");
        all.Single(d => d.Key == "Performance.Threads").Set(3L);
        all.Single(d => d.Key == "Compression.Excludes").Set("a\n b \n");
        Assert.Equal(ThemeMode.Light, s.General.Theme);
        Assert.Equal(3, s.Performance.Threads);
        Assert.Equal(["a", "b"], s.Compression.Excludes);
    }

    [Fact]
    public void CategoriesAreTheSameAsByReflection()
    {
        var s = new OsmiumSettings();
        var reflected = s.GetType().GetProperties()
            .Select(p => p.PropertyType.GetCustomAttribute<SettingsCategoryAttribute>())
            .Where(a => a is not null)
            .Select(a => (a!.Name, a.Order, a.Glyph, a.Description))
            .OrderBy(c => c.Order).ToList();
        Assert.Equal(reflected, SettingReflector.Categories(s));
    }
}
