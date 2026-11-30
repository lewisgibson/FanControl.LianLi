#if ENABLE_LIGHTING
using System;
using System.IO;
using FanControl.LianLi.Devices;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public sealed class WirelessLcdPictureTests {
    [Theory]
    [InlineData("")]
    [InlineData("R0lGODlh")]
    [InlineData("/9j/2QAA")]
    [InlineData("/9j/2QAC")]
    [InlineData("/9n/2Q==")]
    [InlineData("/9j/2gAC")]
    [InlineData("/9j/wAAB")]
    [InlineData("/9j/wAAEAQA=")]
    [InlineData("/9j/wAAIEP////8A")]
    public void UnsupportedOrOversizePicturesAreRejectedBeforeDecoding(string value) =>
        Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.CheckInput(Convert.FromBase64String(value)));

    [Fact]
    public void BoundedReadsHandleShortChunksAndRejectAnInterruptedOrOversizeInput() {
        byte[] source = { 1, 2, 3, 4, 5, 6 };
        using var chunks = new ChunkedStream(source);
        Assert.Equal(source, WirelessLcdPicture.Read(chunks, 6));
        Assert.Throws<EndOfStreamException>(() => WirelessLcdPicture.Read(chunks, 6));
        Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.Read(chunks, 4));
        using var empty = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.Read(empty, 6));
    }

    private sealed class ChunkedStream(byte[] bytes) : MemoryStream(bytes) {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(2, count));
    }

    [Fact]
    public void ScansJpegSegmentsAndRejectsMalformedSignaturesBeforeNativeDecode() {
        byte[] jpeg = { 255, 216, 255, 255, 224, 0, 3, 7, 255, 194, 0, 8, 8, 0, 9, 0, 12, 1 };
        WirelessLcdPicture.CheckInput(jpeg);
        jpeg[9] = 193;
        WirelessLcdPicture.CheckInput(jpeg);
        jpeg[9] = 196;
        Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.CheckInput(jpeg));
        jpeg[6] = 250;
        Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.CheckInput(jpeg));
        jpeg[2] = 0;
        Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.CheckInput(jpeg));

        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAAB");
        int[] signature = { 0, 1, 2, 3, 4, 5, 6, 7, 12, 13, 14, 15 };
        foreach (int marker in signature) {
            var invalid = (byte[])png.Clone();
            invalid[marker] = 0;
            Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.CheckInput(invalid));
        }
        Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.CheckInput(new byte[WirelessLcdPicture.MaxInputBytes + 1]));
    }

    [Theory]
    [InlineData(0, 200)]
    [InlineData(200, 0)]
    [InlineData(8193, 1)]
    [InlineData(1600, 9000)]
    [InlineData(8192, 8192)]
    public void LimitsTheDecodedCanvas(int width, int height) =>
        Assert.Throws<InvalidDataException>(() => WirelessLcdPicture.CheckDimensions(width, height));
}
#endif
