using System.Xml.Linq;

namespace Osmium.Desktop.Tests;

/// <summary>Both executables delay-load the same system libraries and load each from System32 first: one list.</summary>
public class NativeLoadingTests
{
    [Fact]
    public void TheStartSequenceLoadsExactlyTheLibrariesTheLinkDelayLoads()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Osmium.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var props = XDocument.Load(Path.Combine(dir, "src", "NativeImports.props"));
        string list = props.Descendants("OsmiumDelayLoad").Single().Value;
        Assert.Equal(list.Split(';'), NativeLoading.DelayLoaded);
        Assert.Equal(["bcrypt.dll", "crypt32.dll", "iphlpapi.dll", "ncrypt.dll", "secur32.dll"], NativeLoading.DelayLoaded);
        foreach (var project in new[] { "Osmium.Tray", "Osmium.Ui" })
        {
            string csproj = File.ReadAllText(Path.Combine(dir, "src", project, project + ".csproj"));
            Assert.Contains(@"<Import Project=""..\NativeImports.props"" />", csproj, StringComparison.Ordinal);
            Assert.Contains("<OsmiumDelayLoadLink>true</OsmiumDelayLoadLink>", csproj, StringComparison.Ordinal);
            Assert.DoesNotContain("/DELAYLOAD:", csproj, StringComparison.Ordinal); // only in the shared list
        }
    }
}
