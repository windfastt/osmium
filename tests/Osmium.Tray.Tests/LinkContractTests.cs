using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Osmium.Desktop.Link;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>The link's message kinds and transports as frozen in the contract.</summary>
public class LinkContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<Type> Kinds() =>
        typeof(LinkMessage).GetCustomAttributes<JsonDerivedTypeAttribute>().Select(a => a.DerivedType);

    [Fact]
    public void EveryKindHasASampleAndRoundTrips()
    {
        var samples = LinkSamples.All().ToList();
        Assert.Equal(Kinds().OrderBy(t => t.Name), samples.Select(s => s.GetType()).OrderBy(t => t.Name));
        foreach (var m in samples)
        {
            var bytes = LinkCodec.Encode(m);
            var back = LinkCodec.Decode(bytes);
            Assert.Equal(m.GetType(), back.GetType());
            Assert.Equal(bytes, LinkCodec.Encode(back));
        }
    }

    [Fact]
    public void TheKindsThatCarrySecretsAreMarked()
    {
        var marked = Kinds().Where(t => t.GetCustomAttribute<LinkSecretAttribute>() is not null).Select(t => t.Name).Order().ToList();
        Assert.Equal(["ApplySettings", "CachedPasswordReply", "ClusterKeyReply", "EnqueueJob", "PasswordAnswer", "RememberPassword", "SaveClusterKey"], marked);
        foreach (var m in LinkSamples.All("marker-secret-123"))
            if (LinkCodec.IsSecret(m))
                Assert.DoesNotContain("marker-secret-123", LinkCodec.Describe(m, 10), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheInMemoryPairDeliversInOrder()
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        foreach (var m in LinkSamples.All()) await tray.SendAsync(m, Ct);
        foreach (var m in LinkSamples.All()) Assert.Equal(m.GetType(), (await window.ReceiveAsync(Ct))!.GetType());
        await tray.DisposeAsync();
        Assert.Null(await window.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task AMessageOverTheLimitIsRefusedOnBothSides()
    {
        var huge = new RulesText(new string('x', LinkProtocol.MaxMessage));
        Assert.Throws<LinkMessageTooLargeException>(() => LinkCodec.Encode(huge));
        var stream = new MemoryStream();
        stream.Write(BitConverter.GetBytes(LinkProtocol.MaxMessage + 1));
        stream.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => new StreamLinkTransport(stream).ReceiveAsync(Ct));
    }

    [Fact]
    public void AnUnknownKindIsRefused()
    {
        Assert.Throws<JsonException>(() => LinkCodec.Decode("""{"message":"no-such-kind","id":1}"""u8));
    }

    [Fact]
    public void FieldsAreCappedWithTheCountLeftOut()
    {
        string name = new('é', 5000);
        string capped = LinkProtocol.Cap(name, LinkProtocol.MaxName);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(capped) <= LinkProtocol.MaxName);
        Assert.EndsWith("bytes left out)", capped, StringComparison.Ordinal);
        Assert.Equal("short", LinkProtocol.Cap("short", 10));
    }

    [Fact]
    public void TheManifestKeepsTodaysFormat()
    {
        var shots = new[] { new SelfTestManifest.Shot("page-compress.png", 1040, 760, "light", "Compress — files ready <&> é") };
        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var before = JsonSerializer.Serialize(new
        {
            theme = "light",
            version = "0.2.0",
            engine = "abc",
            screenshots = shots.Select(s => new { file = s.File, width = s.Width, height = s.Height, theme = s.Theme, caption = s.Caption }),
        }, options) + "\n";
        Assert.Equal(before, SelfTestManifest.Format("light", "0.2.0", "abc", shots));
    }

    [Fact]
    public async Task TheRecordingWindowGivesTheSafeOutcomeWhenNothingIsScripted()
    {
        var w = new RecordingWindow();
        Assert.False(await w.AskAsync("Exit?", "Exit", "Keep running", "Osmium", false));
        Assert.Null(await w.AskPasswordAsync("Password", false, false));
        Assert.Null(await w.PickFolderAsync("Folder"));
        Assert.Empty(await w.PickFilesAsync("Files", [], true));
        w.Answers.Enqueue(true);
        Assert.True(w.AskFromWorker("Q", "Yes", "No", "T", false));
        Assert.Equal(5, w.Requests.Count);
    }
}
