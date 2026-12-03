using System.Collections;
using System.Reflection;
using Osmium.Core.Archives;

namespace Osmium.Core.Tests.Foreign;

/// <summary>ZIP and 7z sources wipe the key material they keep (the ZipCrypto password, the 7z AES keys) when they are
/// disposed, as .osa readers do with their keys.</summary>
public class KeyWipeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("zip", "zipcrypto.zip", "secret", "_zipCryptoPassword")]
    [InlineData("7z", "aes.7z", "Pässwörd ü", "_keys")]
    public void KeptKeyMaterialIsWipedOnDispose(string format, string fixture, string password, string field)
    {
        using var t = new TempDir();
        var s = ArchiveSources.Open(ForeignData.Fixture(format, fixture), new ArchiveOpenOptions { Password = () => password }, Ct);
        List<byte[]> kept;
        try
        {
            var r = s.Extract(t.Sub("out"), new ArchiveExtractRequest(), null, Ct);
            Assert.True(r.FilesOk > 0);
            kept = KeyArrays(s, field);
            Assert.NotEmpty(kept);
            Assert.All(kept, k => Assert.Contains(k, b => b != 0));
        }
        finally { s.Dispose(); }
        Assert.All(kept, k => Assert.All(k, b => Assert.Equal(0, b)));
    }

    /// <summary>The byte arrays held in <paramref name="name"/> of the source or of a source it wraps.</summary>
    private static List<byte[]> KeyArrays(object source, string name)
    {
        for (var type = source.GetType(); type is not null; type = type.BaseType)
        {
            var f = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (f is null) continue;
            return f.GetValue(source) switch
            {
                byte[] bytes => [bytes],
                IDictionary map => [.. map.Values.Cast<byte[]>()],
                _ => [],
            };
        }
        foreach (var f in source.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
            if (typeof(IArchiveSource).IsAssignableFrom(f.FieldType) && f.GetValue(source) is { } inner)
                return KeyArrays(inner, name);
        throw new InvalidOperationException($"{source.GetType().Name} keeps no {name}");
    }
}
