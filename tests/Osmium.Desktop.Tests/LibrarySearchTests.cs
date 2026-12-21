using System.Reflection;
using System.Runtime.InteropServices;

namespace Osmium.Desktop.Tests;

/// <summary>System libraries the app logic imports are looked for in System32 only.</summary>
public class LibrarySearchTests
{
    [Fact]
    public void EveryImportOfTheAppLogicIsLookedForInSystem32Only()
    {
        var attribute = typeof(Link.ProgramStarter).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
        Assert.NotNull(attribute);
        Assert.Equal(DllImportSearchPath.System32, attribute.Paths);
    }
}
