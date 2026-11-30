#if ENABLE_LIGHTING
using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Devices;

/// <summary>Rasterizes the 400×400 gauge using Windows GDI+ and encodes JPEG in memory.</summary>
internal static class WindowsLcdGaugeRenderer {
    private const int Size = WirelessLcdProtocol.ScreenSize;
    private const int Black = unchecked((int)0xFF000000);
    private const int Blue = unchecked((int)0xFFBCE4FF);
    private const int Text = unchecked((int)0xFFD5EBFF);
    private static readonly Guid Jpeg = new Guid("557cf401-1a04-11d3-9a73-0000f81ef32e");
    private static readonly Guid JpegQuality = new Guid("1d5be4b5-fa4a-452d-9cdd-5db35105e7eb");

    /// <summary>Render a fresh frame for a rounded temperature or for an unavailable sensor.</summary>
    public static byte[] Render(int? temperature, int? color = null, float? sweepOverride = null) {
        return RenderAppearance(temperature, color, sweepOverride, WirelessLcdAppearance.Default);
    }

    /// <summary>Render the configured design with its orientation and artwork brightness.</summary>
    public static byte[] RenderAppearance(int? temperature, int? color, float? sweepOverride, WirelessLcdAppearance appearance, DateTime? displayTime = null,
        WirelessLcdMetric metric = WirelessLcdMetric.Temperature, int? second = null, WirelessLcdMetric secondMetric = WirelessLcdMetric.Temperature, string secondLabel = "", string[]? privateFonts = null) {
        var startup = new StartupInput { Version = 1 };
        Check(Native.GdiplusStartup(out IntPtr token, ref startup, IntPtr.Zero));
        IntPtr bitmap = IntPtr.Zero;
        IntPtr graphics = IntPtr.Zero;
        IntPtr pen = IntPtr.Zero;
        IntPtr brush = IntPtr.Zero;
        IntPtr family = IntPtr.Zero;
        IntPtr fonts = IntPtr.Zero;
        IntPtr regular = IntPtr.Zero;
        IntPtr bold = IntPtr.Zero;
        IntPtr format = IntPtr.Zero;
        try {
            const int pixelFormat24BppRgb = 0x21808;
            const int pixelUnit = 2;
            const int center = 1;
            const int roundCap = 2;
            Check(Native.GdipCreateBitmapFromScan0(Size, Size, 0, pixelFormat24BppRgb, IntPtr.Zero, out bitmap));
            // The USB protocol uses pixels; keep JPEG density independent of the host window's DPI.
            Check(Native.GdipBitmapSetResolution(bitmap, 96, 96));
            Check(Native.GdipGetImageGraphicsContext(bitmap, out graphics));
            Check(Native.GdipSetSmoothingMode(graphics, 4)); // AntiAlias
            Check(Native.GdipSetTextRenderingHint(graphics, 3)); // AntiAliasGridFit
            Check(Native.GdipGraphicsClear(graphics, Black));
            if (appearance.Rotation != 0) {
                Check(Native.GdipTranslateWorldTransform(graphics, Size / 2, Size / 2, 0));
                Check(Native.GdipRotateWorldTransform(graphics, appearance.Rotation, 0));
                Check(Native.GdipTranslateWorldTransform(graphics, -Size / 2, -Size / 2, 0));
            }

            float sweep = sweepOverride ?? WirelessLcdGauge.Sweep(temperature);
            if (appearance.Design == WirelessLcdDesign.Gauge && sweep > 0) {
                Check(Native.GdipCreatePen1(appearance.Scale(color ?? Blue), 47, pixelUnit, out pen));
                Check(Native.GdipSetPenStartCap(pen, roundCap));
                Check(Native.GdipSetPenEndCap(pen, roundCap));
                Check(Native.GdipDrawArc(graphics, pen, 45, 45, 310, 310, -90, sweep));
            } else {
                DrawPreset(graphics, appearance, color ?? Blue, sweep);
            }

            bool hasDesignFont = TryOpenDesignFont(privateFonts, out fonts, out family);
            if (!hasDesignFont) {
                Check(Native.GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out family));
            }

            Check(Native.GdipCreateFont(family, 31, hasDesignFont ? 0 : 1, pixelUnit, out regular));
            bool clock = appearance.Design == WirelessLcdDesign.Clock;
            bool pair = appearance.Design == WirelessLcdDesign.Pair;
            string value = clock ? displayTime?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "—" : WirelessLcdReading.Label(temperature, metric);
            string secondValue = pair ? WirelessLcdReading.Label(second, secondMetric) : string.Empty;
            float valueSize = pair ? 57 : clock ? 82 : temperature >= 100 ? 69 : appearance.ShowGauge ? 82 : 100;
            if (metric != WirelessLcdMetric.Temperature || pair) {
                valueSize = Math.Min(valueSize, 440f / Math.Max(value.Length, secondValue.Length));
            }
            Check(Native.GdipCreateFont(family, valueSize, 1, pixelUnit, out bold));
            Check(Native.GdipCreateSolidFill(appearance.Scale(color ?? Text), out brush));
            Check(Native.GdipCreateStringFormat(0, 0, out format));
            Check(Native.GdipSetStringFormatAlign(format, center));
            Check(Native.GdipSetStringFormatLineAlign(format, center));
            if (pair) {
                Draw(graphics, regular, brush, format, appearance.Label, 77, 37);
                Draw(graphics, bold, brush, format, value, 107, 77);
                Draw(graphics, regular, brush, format, secondLabel, 201, 37);
                Draw(graphics, bold, brush, format, secondValue, 233, 77);
            } else {
                string footer = clock ? displayTime?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "DATE"
                    : metric == WirelessLcdMetric.Temperature ? "TEMP" : string.Empty;
                Draw(graphics, regular, brush, format, appearance.Label, 110, 37);
                Draw(graphics, bold, brush, format, value, 145, 105);
                if (footer.Length > 0) {
                    Draw(graphics, regular, brush, format, footer, 253, 37);
                }
            }
            return EncodeJpeg(bitmap);
        } finally {
            if (format != IntPtr.Zero) { _ = Native.GdipDeleteStringFormat(format); }
            if (bold != IntPtr.Zero) { _ = Native.GdipDeleteFont(bold); }
            if (regular != IntPtr.Zero) { _ = Native.GdipDeleteFont(regular); }
            if (family != IntPtr.Zero) { _ = Native.GdipDeleteFontFamily(family); }
            if (fonts != IntPtr.Zero) { _ = Native.GdipDeletePrivateFontCollection(ref fonts); }
            if (brush != IntPtr.Zero) { _ = Native.GdipDeleteBrush(brush); }
            if (pen != IntPtr.Zero) { _ = Native.GdipDeletePen(pen); }
            if (graphics != IntPtr.Zero) { _ = Native.GdipDeleteGraphics(graphics); }
            if (bitmap != IntPtr.Zero) { _ = Native.GdipDisposeImage(bitmap); }
            Native.GdiplusShutdown(token);
        }
    }

    // Decode once when importing or applying an image. The worker caches the resulting panel-sized JPEG.
    internal static byte[] RenderPicture(byte[] source, WirelessLcdAppearance appearance) {
        WirelessLcdPicture.CheckInput(source);
        var startup = new StartupInput { Version = 1, SuppressExternalCodecs = 1 };
        Check(Native.GdiplusStartup(out IntPtr token, ref startup, IntPtr.Zero));
        IStream? stream = null;
        IntPtr image = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr graphics = IntPtr.Zero;
        IntPtr overlay = IntPtr.Zero;
        try {
            stream = Native.CreatePictureStream(source, (uint)source.Length);
            Check(Native.GdipLoadImageFromStream(stream, out image));
            Check(Native.GdipGetImageWidth(image, out uint width));
            Check(Native.GdipGetImageHeight(image, out uint height));
            WirelessLcdPicture.CheckDimensions(width, height);
            Check(Native.GdipCreateBitmapFromScan0(Size, Size, 0, 0x21808, IntPtr.Zero, out bitmap));
            Check(Native.GdipBitmapSetResolution(bitmap, 96, 96));
            Check(Native.GdipGetImageGraphicsContext(bitmap, out graphics));
            Check(Native.GdipGraphicsClear(graphics, Black));
            Check(Native.GdipSetInterpolationMode(graphics, 7)); // HighQualityBicubic
            if (appearance.Rotation != 0) {
                Check(Native.GdipTranslateWorldTransform(graphics, Size / 2, Size / 2, 0));
                Check(Native.GdipRotateWorldTransform(graphics, appearance.Rotation, 0));
                Check(Native.GdipTranslateWorldTransform(graphics, -Size / 2, -Size / 2, 0));
            }
            double scale = (double)Size / Math.Max(width, height);
            int w = Math.Max(1, (int)Math.Round(width * scale));
            int h = Math.Max(1, (int)Math.Round(height * scale));
            Check(Native.GdipDrawImageRectI(graphics, image, (Size - w) / 2, (Size - h) / 2, w, h));
            if (appearance.Brightness < 100) {
                Check(Native.GdipCreateSolidFill(((100 - appearance.Brightness) * 255 / 100) << 24, out overlay));
                Check(Native.GdipFillRectangleI(graphics, overlay, 0, 0, Size, Size));
            }
            return EncodeJpeg(bitmap, fitArtwork: true);
        } finally {
            if (overlay != IntPtr.Zero) { _ = Native.GdipDeleteBrush(overlay); }
            if (graphics != IntPtr.Zero) { _ = Native.GdipDeleteGraphics(graphics); }
            if (bitmap != IntPtr.Zero) { _ = Native.GdipDisposeImage(bitmap); }
            if (image != IntPtr.Zero) { _ = Native.GdipDisposeImage(image); }
            if (stream != null) { _ = Marshal.ReleaseComObject(stream); }
            Native.GdiplusShutdown(token);
        }
    }

    private static bool TryOpenDesignFont(string[]? files, out IntPtr collection, out IntPtr family) {
        collection = IntPtr.Zero;
        family = IntPtr.Zero;
        if (files is null || files.Length == 0 || Native.GdipNewPrivateFontCollection(out collection) != 0) {
            return false;
        }

        foreach (string file in files) {
            if (Native.GdipPrivateAddFontFile(collection, file) != 0) {
                return false;
            }
        }

        return Native.GdipCreateFontFamilyFromName("Noto Sans", collection, out family) == 0;
    }

    private static void Draw(IntPtr graphics, IntPtr font, IntPtr brush, IntPtr format, string label, float y, float height) {
        var rectangle = new Rectangle { X = 0, Y = y, Width = Size, Height = height };
        Check(Native.GdipDrawString(graphics, label, label.Length, font, ref rectangle, format, brush));
    }

    private static void DrawPreset(IntPtr graphics, WirelessLcdAppearance appearance, int color, float sweep) {
        int dim = (color & Black) | ((color & 0xFCFCFC) >> 2);
        float width = appearance.Design == WirelessLcdDesign.Halo ? 6 : 17;
        IntPtr track = IntPtr.Zero;
        IntPtr active = IntPtr.Zero;
        try {
            switch (appearance.Design) {
                case WirelessLcdDesign.DualRing:
                    Arc(false, 347, -90, 360);
                    Arc(false, 294, -90, 360);
                    Arc(true, 347, -90, sweep);
                    Arc(true, 294, -90 - sweep, sweep);
                    break;
                case WirelessLcdDesign.Dial:
                    for (int tick = 0; tick < 30; tick++) {
                        Arc(tick * 9 <= sweep * 0.75f && sweep > 0, 338, 135 + tick * 9, 2.5f);
                    }
                    break;
                case WirelessLcdDesign.Halo:
                    Arc(false, 356, -90, 360);
                    Arc(false, 327, -90, 360);
                    Arc(true, 356, -90, sweep);
                    break;
                case WirelessLcdDesign.Segments:
                    for (int segment = 0; segment < 12; segment++) {
                        float offset = segment * 30;
                        Arc(false, 337, offset - 90, 22);
                        Arc(true, 337, offset - 90, Math.Min(22, sweep - offset));
                    }
                    break;
            }
        } finally {
            if (active != IntPtr.Zero) { _ = Native.GdipDeletePen(active); }
            if (track != IntPtr.Zero) { _ = Native.GdipDeletePen(track); }
        }

        void Arc(bool lit, float diameter, float start, float length) {
            if (length > 0) {
                // Create a native pen only for visible geometry. Numeric faces and clocks allocate neither pen.
                ref IntPtr pen = ref (lit ? ref active : ref track);
                if (pen == IntPtr.Zero) {
                    Check(Native.GdipCreatePen1(appearance.Scale(lit ? color : dim), width, 2, out pen));
                }
                float edge = (Size - diameter) / 2;
                Check(Native.GdipDrawArc(graphics, pen, edge, edge, diameter, diameter, start, length));
            }
        }
    }

    private static byte[] EncodeJpeg(IntPtr bitmap, bool fitArtwork = false) {
        IStream stream = Native.CreateMemoryStream(IntPtr.Zero, 0);
        try {
            Guid codec = Jpeg;
            Check(Native.GdipSaveImageToStream(bitmap, stream, ref codec, IntPtr.Zero));
            if (fitArtwork) {
                FitArtwork(bitmap, stream, ref codec);
            }
            return ReadEncodedJpeg(stream);
        } finally {
            _ = Marshal.ReleaseComObject(stream);
        }
    }

    private static void FitArtwork(IntPtr bitmap, IStream stream, ref Guid codec) {
        stream.Stat(out STATSTG size, 1);
        if (size.cbSize <= WirelessLcdProtocol.FrameLength - WirelessLcdProtocol.HeaderLength) {
            return;
        }
        // Retain all 400x400 pixels. Only dense user artwork needs a second encoding at lower JPEG quality.
        IntPtr value = Marshal.AllocHGlobal(sizeof(int));
        try {
            var options = new EncoderOptions {
                Count = 1,
                Option = new EncoderOption { Id = JpegQuality, Count = 1, Type = 4, Value = value }, // EncoderParameterValueTypeLong
            };
            Marshal.WriteInt32(value, 40);
            stream.SetSize(0);
            stream.Seek(0, 0, IntPtr.Zero);
            Check(Native.GdipSaveJpegToStream(bitmap, stream, ref codec, ref options));
        } finally {
            Marshal.FreeHGlobal(value);
        }
    }

    internal static byte[] ReadEncodedJpeg(IStream stream) {
        stream.Stat(out STATSTG statistics, 1); // STATFLAG_NONAME
        if (statistics.cbSize <= 0 || statistics.cbSize > WirelessLcdProtocol.FrameLength - WirelessLcdProtocol.HeaderLength) {
            throw new IOException("Windows returned an invalid LCD JPEG size.");
        }
        var jpeg = new byte[(int)statistics.cbSize];
        stream.Seek(0, 0, IntPtr.Zero);
        IntPtr count = Marshal.AllocHGlobal(sizeof(int));
        try {
            Marshal.WriteInt32(count, 0);
            stream.Read(jpeg, jpeg.Length, count);
            if (Marshal.ReadInt32(count) != jpeg.Length) {
                throw new EndOfStreamException("Windows returned an incomplete LCD JPEG.");
            }
            return jpeg;
        } finally {
            Marshal.FreeHGlobal(count);
        }
    }

    private static void Check(int status) {
        if (status != 0) {
            throw new IOException("GDI+ could not render the LCD frame (status " + status + ").");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInput {
        public uint Version;
        public IntPtr Callback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderOption {
        public Guid Id;
        public uint Count;
        public uint Type;
        public IntPtr Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderOptions {
        public uint Count;
        public EncoderOption Option;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle {
        public float X;
        public float Y;
        public float Width;
        public float Height;
    }

    [ExcludeFromCodeCoverage] // Thin interop declarations, exercised by the Windows renderer test.
    private static class Native {
        private const string Gdi = "gdiplus.dll";

        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdiplusStartup(out IntPtr token, ref StartupInput input, IntPtr output);
        [DllImport(Gdi, ExactSpelling = true)] public static extern void GdiplusShutdown(IntPtr token);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int pixelFormat, IntPtr pixels, out IntPtr bitmap);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipBitmapSetResolution(IntPtr bitmap, float horizontal, float vertical);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipGetImageGraphicsContext(IntPtr bitmap, out IntPtr graphics);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipSetSmoothingMode(IntPtr graphics, int mode);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipSetTextRenderingHint(IntPtr graphics, int hint);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipGraphicsClear(IntPtr graphics, int color);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipTranslateWorldTransform(IntPtr graphics, float dx, float dy, int order);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipRotateWorldTransform(IntPtr graphics, float degrees, int order);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipCreatePen1(int color, float width, int unit, out IntPtr pen);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipSetPenStartCap(IntPtr pen, int cap);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipSetPenEndCap(IntPtr pen, int cap);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDrawArc(IntPtr graphics, IntPtr pen, float x, float y, float width, float height, float start, float sweep);
        [DllImport(Gdi, ExactSpelling = true, CharSet = CharSet.Unicode)] public static extern int GdipCreateFontFamilyFromName(string name, IntPtr collection, out IntPtr family);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipNewPrivateFontCollection(out IntPtr collection);
        [DllImport(Gdi, ExactSpelling = true, CharSet = CharSet.Unicode)] public static extern int GdipPrivateAddFontFile(IntPtr collection, string path);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDeletePrivateFontCollection(ref IntPtr collection);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipCreateFont(IntPtr family, float size, int style, int unit, out IntPtr font);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipCreateSolidFill(int color, out IntPtr brush);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipCreateStringFormat(int flags, int language, out IntPtr format);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipSetStringFormatAlign(IntPtr format, int alignment);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipSetStringFormatLineAlign(IntPtr format, int alignment);
        [DllImport(Gdi, ExactSpelling = true, CharSet = CharSet.Unicode)] public static extern int GdipDrawString(IntPtr graphics, string text, int length, IntPtr font, ref Rectangle bounds, IntPtr format, IntPtr brush);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipSaveImageToStream(IntPtr bitmap, IStream stream, ref Guid encoder, IntPtr parameters);
        [DllImport(Gdi, EntryPoint = "GdipSaveImageToStream", ExactSpelling = true)] public static extern int GdipSaveJpegToStream(IntPtr bitmap, IStream stream, ref Guid encoder, ref EncoderOptions parameters);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDeleteStringFormat(IntPtr format);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDeleteFont(IntPtr font);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDeleteFontFamily(IntPtr family);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDeleteBrush(IntPtr brush);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDeletePen(IntPtr pen);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDeleteGraphics(IntPtr graphics);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDisposeImage(IntPtr bitmap);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipLoadImageFromStream(IStream stream, out IntPtr image);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipGetImageWidth(IntPtr image, out uint width);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipGetImageHeight(IntPtr image, out uint height);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipSetInterpolationMode(IntPtr graphics, int mode);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipDrawImageRectI(IntPtr graphics, IntPtr image, int x, int y, int width, int height);
        [DllImport(Gdi, ExactSpelling = true)] public static extern int GdipFillRectangleI(IntPtr graphics, IntPtr brush, int x, int y, int width, int height);
        [DllImport("shlwapi.dll", EntryPoint = "SHCreateMemStream", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Interface)]
        public static extern IStream CreatePictureStream([In] byte[] buffer, uint length);

        [DllImport("shlwapi.dll", EntryPoint = "SHCreateMemStream", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Interface)]
        public static extern IStream CreateMemoryStream(IntPtr buffer, uint length);
    }
}
#endif
