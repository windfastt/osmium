using System.Buffers.Binary;
using System.Text;
using Osmium.Core.Analysis;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

namespace Osmium.Core.Tests;

/// <summary>File-type detection gives the class the content calls for.</summary>
public class FileClassTests
{
    private static FileAnalysis Analyze(TempDir t, string name, byte[] data)
    {
        File.WriteAllBytes(t.Sub(name), data);
        return Sniffer.Analyze(t.Sub(name));
    }

    private static byte[] Repeat(string line, int bytes)
    {
        var sb = new StringBuilder();
        for (int i = 0; sb.Length < bytes; i++) sb.Append(line.Replace("#", i.ToString()));
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    [Theory]
    [InlineData("\u001b[90m12:00:#\u001b[0m \u001b[32mPASS\u001b[0m test #\n")]
    [InlineData("page # of the report\n\f")]
    [InlineData("column\vrow # here\n")]
    public void TextWithColourCodesFormFeedsOrVerticalTabsIsText(string line)
    {
        using var t = new TempDir();
        Assert.Equal(CompatClass.Text, Analyze(t, "a.log", Repeat(line, 200_000)).Class);
    }

    private static byte[] Elf(ushort type, int bytes)
    {
        var data = Synthetic.X86(bytes, seed: 3);
        data[0] = 0x7F; data[1] = (byte)'E'; data[2] = (byte)'L'; data[3] = (byte)'F';
        data[4] = 2; data[5] = 1; data[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x10), type);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x12), 0x3E);
        return data;
    }

    [Theory]
    [InlineData(2, CpuArch.X64)]   // an executable
    [InlineData(3, CpuArch.X64)]   // a shared object
    [InlineData(1, CpuArch.None)]  // an object file: its calls are relocation placeholders
    [InlineData(4, CpuArch.None)]  // a core dump
    public void OnlyLinkedElfCodeGetsAnArchitecture(ushort type, CpuArch arch)
    {
        using var t = new TempDir();
        var a = Analyze(t, "f.elf", Elf(type, 100_000));
        Assert.Equal(FileKind.Executable, a.Kind);
        Assert.Equal(arch, a.Arch);
        if (arch == CpuArch.None) Assert.NotEqual(CompatClass.CodeX86, a.Class);
    }

    [Fact]
    public void APdfWhoseStreamsAreNotCompressedIsText()
    {
        using var t = new TempDir();
        var data = Repeat("%PDF-1.4\n# 0 obj << /Length 44 >> stream\nBT /F1 12 Tf 72 712 Td (Line #) Tj ET\nendstream endobj\n", 200_000);
        Assert.Equal(CompatClass.Text, Analyze(t, "a.pdf", data).Class);
    }

    [Fact]
    public void AWeakSignatureOnDataThatCompressesIsNotStored()
    {
        using var t = new TempDir();
        var data = Repeat("BZh a table row # with some text\n", 200_000);
        var a = Analyze(t, "a.dat", data);
        Assert.NotEqual(CompatClass.Incompressible, a.Class);
        Assert.NotEqual(FileKind.Compressed, a.Kind);
    }

    [Fact]
    public void AnEightBitImageGetsNoTwinCandidates()
    {
        var rep = new FileAnalysis(FileKind.Bmp, CompatClass.Image, "BMP", CpuArch.None, [],
            new SampleStats(1000, 4, 4, 0.5, 0, 0, 0, 0.5, 0, 0), null, new ImageInfo(1078, 100, 100, 1, 100));
        var specs = Candidates.For(CompatClass.Image, rep, Profile.Max, MethodRegistry.Default);
        Assert.DoesNotContain(specs, s => s.Filters.Any(f => f.Method.Name == "image" && f.Params.Get("green", 0) != 0));
    }
}
