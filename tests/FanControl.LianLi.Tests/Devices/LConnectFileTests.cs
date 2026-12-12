using System;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Tests.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// Reading one of L-Connect's saved documents: they are all gzipped UTF-8 JSON, and they are all
/// named by an MD5 of the key L-Connect used, so both are here, not in each reader.
/// </summary>
public sealed class LConnectFileTests : IDisposable {
    private readonly string _dir;

    public LConnectFileTests() {
        _dir = Path.Combine(Path.GetTempPath(), "lianli-file-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() {
        TempDirectory.Delete(_dir);
    }

    private string WriteGZip(string content, string name = "doc.0") {
        string path = Path.Combine(_dir, name);
        using (FileStream file = File.Create(path))
        using (var gzip = new GZipStream(file, CompressionMode.Compress)) {
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            gzip.Write(bytes, 0, bytes.Length);
        }

        return path;
    }

    [Fact]
    public void ReadText_DecompressesTheDocument()
        => Assert.Equal("{\"a\":1}", LConnectFile.ReadText(WriteGZip("{\"a\":1}")));

    [Fact]
    public void Read_ParsesTheDecompressedJson() {
        JsonValue root = LConnectFile.Read(WriteGZip("{\"Type\":\"Pump\",\"Data\":{\"x\":2}}"));

        Assert.Equal("Pump", root.Member("Type")!.AsString());
        Assert.Equal(2, root.Member("Data")!.Member("x")!.AsInt());
    }

    [Fact]
    public void ReadText_RefusesADocumentThatExpandsBeyondTheCap() {
        // A few megabytes of zeros compress to almost nothing: the shape of a zip bomb, and the
        // reason the reader caps what it will expand (the plugin runs as SYSTEM).
        string path = Path.Combine(_dir, "bomb.0");
        using (FileStream file = File.Create(path))
        using (var gzip = new GZipStream(file, CompressionMode.Compress)) {
            var chunk = new byte[1024 * 1024];
            for (int i = 0; i < 9; i++) {
                gzip.Write(chunk, 0, chunk.Length);
            }
        }

        Assert.Throws<FormatException>(() => LConnectFile.ReadText(path));
    }

    // The cap is far above any real setting (the largest on a real install is 292 bytes) and low
    // enough that a few kilobytes on disk cannot expand into hundreds of megabytes of parsed values.
    [Fact]
    public void ReadText_ReadsADocumentAtTheCap_AndRefusesOneByteMore() {
        Assert.Equal(LConnectFile.MaxDecompressedBytes, LConnectFile.ReadText(WriteGZip(new string('a', LConnectFile.MaxDecompressedBytes))).Length);

        FormatException refused = Assert.Throws<FormatException>(() => LConnectFile.ReadText(WriteGZip(new string('a', LConnectFile.MaxDecompressedBytes + 1), "over.0")));
        Assert.Equal("L-Connect file over.0 decompresses to more than 1048576 bytes.", refused.Message);
    }

    // A name in L-Connect's folder can be made to resolve to a named pipe, which .NET 8 and later
    // open like a file: a read of a gzipped document then waited for as long as the pipe's server
    // kept it open. Anything that is not a file on a disk is refused at once.
    [WindowsFact]
    public void ReadText_OnAPipe_IsRefusedAtOnce()
        => AssertRefusedAtOnce(LConnectFile.ReadText);

    [WindowsFact]
    public void ReadPlainText_OnAPipe_IsRefusedAtOnce()
        => AssertRefusedAtOnce(LConnectFile.ReadPlainText);

    private static void AssertRefusedAtOnce(Func<string, string> read) {
        string name = "lianli-file-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task<Exception?> reading = Task.Run(() => Record.Exception(() => read(@"\\.\pipe\" + name)), TestContext.Current.CancellationToken);

        bool finished = reading.Wait(3000, TestContext.Current.CancellationToken);
        server.Dispose();

        Assert.True(finished, "the read was still waiting on the pipe after 3 s");
        Assert.Equal("L-Connect file " + name + " is not a file on a disk.", Assert.IsType<IOException>(reading.Result).Message);
    }

    [Fact]
    public void ReadText_APlainFileIsNotADocument()
        => Assert.ThrowsAny<Exception>(() => LConnectFile.ReadText(WritePlain("not gzipped")));

    private string WritePlain(string content) {
        string path = Path.Combine(_dir, "plain.0");
        File.WriteAllText(path, content);
        return path;
    }

    [Theory]
    // L-Connect's own names, so the plugin finds the files it wrote.
    [InlineData("LWireless-Controller", "137b3f244d3c5d1568121556b5b076e5")]
    [InlineData("Pump", "cf82720db122ae41719df5b05503b749")]
    [InlineData("Fan", "50bd8c21bfafa6e4e962f6a948b1ef92")]
    [InlineData("Case", "cd14c323902024e72c850aa828d634a7")]
    public void HashName_MatchesLConnectsScheme(string key, string expected)
        => Assert.Equal(expected, LConnectFile.HashName(key));

    [Fact]
    public void HashName_IgnoresCase()
        => Assert.Equal(LConnectFile.HashName("PUMP"), LConnectFile.HashName("pump"));

    [Fact]
    public void DeviceSettingPath_IsTheHashedDirectoryAndFile() {
        string path = LConnectFile.DeviceSettingPath("/settings", "LWireless-Controller", "Pump");

        Assert.Equal(
            Path.Combine("/settings", "137b3f244d3c5d1568121556b5b076e5", "cf82720db122ae41719df5b05503b749.0"),
            path);
    }

    [Fact]
    public void ReadPlainText_ReadsTheWholeFile()
        => Assert.Equal("{\"data\":\"AQID\"}", LConnectFile.ReadPlainText(WritePlain("{\"data\":\"AQID\"}")));

    // A plain document is read whole, so one far larger than any L-Connect writes is refused before
    // a byte of it is read, rather than read into memory.
    [Fact]
    public void ReadPlainText_RefusesAFileLargerThanTheCap() {
        string path = Path.Combine(_dir, "big.effect");
        using (FileStream file = File.Create(path)) {
            file.SetLength((1024 * 1024) + 1);
        }

        InvalidDataException refused = Assert.Throws<InvalidDataException>(() => LConnectFile.ReadPlainText(path));
        Assert.Contains("big.effect is 1048577 bytes", refused.Message);
    }

    [Fact]
    public void ReadPlainText_AcceptsAFileAtTheCap() {
        string path = Path.Combine(_dir, "edge.effect");
        File.WriteAllText(path, new string('a', 1024 * 1024));

        Assert.Equal(1024 * 1024, LConnectFile.ReadPlainText(path).Length);
    }

    [Fact]
    public void NullArgumentsThrow() {
        Assert.Throws<ArgumentNullException>(() => LConnectFile.ReadPlainText(null!));
        Assert.Throws<ArgumentNullException>(() => LConnectFile.ReadText(null!));
        Assert.Throws<ArgumentNullException>(() => LConnectFile.HashName(null!));
        Assert.Throws<ArgumentNullException>(() => LConnectFile.DeviceSettingPath(null!, "a", "b"));
    }
}
