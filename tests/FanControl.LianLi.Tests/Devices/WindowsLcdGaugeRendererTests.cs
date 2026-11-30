#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public sealed class WindowsLcdGaugeRendererTests {
    [WindowsFact]
    public void WindowsProducesDistinctJpegsForTemperatureAndUnavailable() {
        byte[] temperature = WindowsLcdGaugeRenderer.Render(52);
        byte[] missing = WindowsLcdGaugeRenderer.Render(null);
        byte[] white = WindowsLcdGaugeRenderer.Render(52, unchecked((int)0xFFFFFFFF));
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, temperature[..2]);
        Assert.Equal(new byte[] { 0xFF, 0xD9 }, temperature[^2..]);
        Assert.NotEqual(temperature, missing);
        Assert.NotEqual(temperature, white);
    }

    [WindowsFact]
    public void WindowsRendersEachDesignAndAppliesRotationAndBrightness() {
        var designs = new[] { WirelessLcdDesign.Gauge, WirelessLcdDesign.Numeric, WirelessLcdDesign.DualRing,
            WirelessLcdDesign.Dial, WirelessLcdDesign.Halo, WirelessLcdDesign.Segments };
        var frames = new List<byte[]>();
        foreach (WirelessLcdDesign design in designs) {
            var appearance = new WirelessLcdAppearance(100, 0, design, "CPU");
            byte[] frame = WindowsLcdGaugeRenderer.RenderAppearance(52, null, null, appearance);
            Assert.Equal(new byte[] { 0xFF, 0xD8 }, frame[..2]);
            Assert.DoesNotContain(frames, previous => previous.SequenceEqual(frame));
            frames.Add(frame);
        }
        Assert.Equal(WindowsLcdGaugeRenderer.Render(52), frames[0]);
        Assert.NotEqual(frames[0], WindowsLcdGaugeRenderer.RenderAppearance(52, null, null,
            new WirelessLcdAppearance(40, 90, WirelessLcdDesign.Gauge, "CPU")));
        Assert.NotEqual(WindowsLcdGaugeRenderer.Render(98), WindowsLcdGaugeRenderer.Render(120));
        var numeric = new WirelessLcdAppearance(100, 0, WirelessLcdDesign.Numeric, "Load");
        Assert.NotEqual(WindowsLcdGaugeRenderer.RenderAppearance(85, null, null, numeric, metric: WirelessLcdMetric.UsagePercent),
            WindowsLcdGaugeRenderer.RenderAppearance(null, null, null, numeric, metric: WirelessLcdMetric.UsagePercent));
    }

    [WindowsFact]
    public void AStillImageIsResizedRotatedAndDimmedWithWindowsBuiltInCodecs() {
        byte[] source = WindowsLcdGaugeRenderer.Render(52);
        byte[] natural = WindowsLcdGaugeRenderer.RenderPicture(source, WirelessLcdAppearance.Default);
        byte[] dim = WindowsLcdGaugeRenderer.RenderPicture(source, new WirelessLcdAppearance(35, 90, WirelessLcdDesign.Picture, "Art"));
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, natural[..2]);
        WirelessLcdPicture.CheckInput(dim);
        Assert.NotEqual(natural, dim);
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jKasAAAAASUVORK5CYII=");
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, WindowsLcdGaugeRenderer.RenderPicture(png, WirelessLcdAppearance.Default)[..2]);
        var pair = new WirelessLcdAppearance(80, 0, WirelessLcdDesign.Pair, "CPU");
        Assert.NotEqual(WindowsLcdGaugeRenderer.RenderAppearance(52, null, null, pair, null, WirelessLcdMetric.Temperature, 700, WirelessLcdMetric.RPM, "Fan"),
            WindowsLcdGaugeRenderer.RenderAppearance(52, null, null, pair, null, WirelessLcdMetric.Temperature, null, WirelessLcdMetric.RPM, "Fan"));
    }

    [WindowsFact]
    public void TruncatedUserImageFailsInTheDecoderAndLaterRenderingStillWorks() {
        byte[] jpeg = WindowsLcdGaugeRenderer.Render(65);
        int header = Array.FindIndex(jpeg, 0, jpeg.Length - 1, value => value == 0xC0);
        Assert.InRange(header, 1, jpeg.Length - 20);
        byte[] truncated = jpeg[..(header + 19)];
        WirelessLcdPicture.CheckInput(truncated);
        Assert.Throws<System.IO.IOException>(() => WindowsLcdGaugeRenderer.RenderPicture(truncated, WirelessLcdAppearance.Default));
        Assert.NotEmpty(WindowsLcdGaugeRenderer.RenderPicture(jpeg, WirelessLcdAppearance.Default));
    }

#if WINDOWS
    [WindowsFact]
    public void HighDetailArtworkFitsTheHardwarePayloadWithoutReducingItsDimensions() {
        const int size = 400;
        var pixels = new byte[size * size * 3];
        new Random(104).NextBytes(pixels);
        for (int i = 0; i < pixels.Length; i++) { pixels[i] = pixels[i] > 127 ? byte.MaxValue : byte.MinValue; }
        var source = System.Windows.Media.Imaging.BitmapSource.Create(size, size, 96, 96,
            System.Windows.Media.PixelFormats.Rgb24, null, pixels, size * 3);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        png.Save(stream);
        byte[] jpeg = WindowsLcdGaugeRenderer.RenderPicture(stream.ToArray(), WirelessLcdAppearance.Default);
        Assert.InRange(jpeg.Length, 1, FanControl.LianLi.Protocol.WirelessLcdProtocol.FrameLength - FanControl.LianLi.Protocol.WirelessLcdProtocol.HeaderLength);
        using var result = new MemoryStream(jpeg);
        var frame = new System.Windows.Media.Imaging.JpegBitmapDecoder(result, System.Windows.Media.Imaging.BitmapCreateOptions.None,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(size, frame.PixelWidth);
        Assert.Equal(size, frame.PixelHeight);
    }
#endif

    [Fact]
    public void ComEncoderSizeAndReturnedLengthAreCheckedBeforeSendingAnImage() {
        Assert.Throws<IOException>(() => WindowsLcdGaugeRenderer.ReadEncodedJpeg(new EncodedImage(0, 0)));
        Assert.Throws<IOException>(() => WindowsLcdGaugeRenderer.ReadEncodedJpeg(new EncodedImage(102400, 0)));
        Assert.Throws<EndOfStreamException>(() => WindowsLcdGaugeRenderer.ReadEncodedJpeg(new EncodedImage(4, 2)));
        Assert.Equal(new byte[] { 0xAA, 0xAA, 0xAA, 0xAA }, WindowsLcdGaugeRenderer.ReadEncodedJpeg(new EncodedImage(4, 4)));
    }

    private sealed class EncodedImage(long size, int available) : IStream {
        public void Stat(out STATSTG result, int flags) => result = new STATSTG { cbSize = size };
        public void Seek(long offset, int origin, IntPtr position) {
            Assert.Equal(0, offset);
            Assert.Equal(0, origin);
        }
        public void Read(byte[] bytes, int count, IntPtr read) {
            int length = Math.Min(available, count);
            Array.Fill(bytes, (byte)0xAA, 0, length);
            Marshal.WriteInt32(read, length);
        }
        public void Write(byte[] bytes, int count, IntPtr written) => throw new NotSupportedException();
        public void SetSize(long length) => throw new NotSupportedException();
        public void CopyTo(IStream target, long count, IntPtr read, IntPtr written) => throw new NotSupportedException();
        public void Commit(int flags) => throw new NotSupportedException();
        public void Revert() => throw new NotSupportedException();
        public void LockRegion(long offset, long length, int kind) => throw new NotSupportedException();
        public void UnlockRegion(long offset, long length, int kind) => throw new NotSupportedException();
        public void Clone(out IStream stream) => throw new NotSupportedException();
    }

    [WindowsFact]
    public void AClockFrameDependsOnTheDateAndMinute() {
        var appearance = new WirelessLcdAppearance(100, 0, WirelessLcdDesign.Clock, "Local");
        var first = new DateTime(2026, 11, 25, 23, 59, 0);
        byte[] Render(DateTime time) => WindowsLcdGaugeRenderer.RenderAppearance(null, null, null, appearance, time);
        byte[] unavailable = WindowsLcdGaugeRenderer.RenderAppearance(null, null, null, appearance);
        Assert.NotEqual(Render(first), unavailable);
        Assert.Equal(Render(first), Render(first.AddSeconds(30)));
        Assert.NotEqual(Render(first), Render(first.AddMinutes(1)));
        Assert.NotEqual(Render(first), Render(first.AddDays(1)));
    }
}
#endif
