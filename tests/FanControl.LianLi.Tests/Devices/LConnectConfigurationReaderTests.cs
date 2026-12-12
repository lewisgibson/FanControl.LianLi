#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

public sealed class LConnectConfigReaderTests : IDisposable {
    // A real SL-Infinity DeviceID: the instance token (71d6ab5) and pid (a102) are parsed out.
    private const string DeviceId = @"\\?\hid#vid_0cf2&pid_a102&mi_01#d&71d6ab5&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    private readonly string _root;
    private readonly List<string> _skipped = new List<string>();
    private readonly List<Exception> _reasons = new List<Exception>();
    private readonly List<string> _stopped = new List<string>();

    public LConnectConfigReaderTests() {
        _root = Path.Combine(Path.GetTempPath(), "lianli-lconnect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => TempDirectory.Delete(_root);

    [Fact]
    public void Read_MissingDirectory_ReturnsEmpty() {
        Assert.Empty(LConnectConfigurationReader.Read(Path.Combine(_root, "does-not-exist"), new FakeClock(), (file, ex) => _skipped.Add(file), _stopped.Add));
    }

    [Fact]
    public void Read_GroupsPortsAndQuantityByInstanceToken() {
        string folder = CreateFolder("controller0");
        WriteGzip(folder, "p2", PortJson(2, mode: 46, speed: 1, direction: 0, brightness: 0, "{\"R\":0,\"G\":215,\"B\":255}", "{\"R\":0,\"G\":8,\"B\":255}"));
        WriteGzip(folder, "p0", PortJson(0, mode: 46, speed: 1, direction: 0, brightness: 0, "{\"R\":255,\"G\":0,\"B\":0}"));
        WriteGzip(folder, "quantity", Setting("FanQuantity", "[4,4,4,4]"));
        WriteGzip(folder, "speed", Setting("FanGroupSpeed1", "{\"MaxSpeed\":2100}")); // unrelated setting, ignored

        IReadOnlyList<LConnectControllerConfiguration> configurations = Read();

        LConnectControllerConfiguration configuration = Assert.Single(configurations);
        Assert.Equal("71d6ab5", configuration.InstanceToken);
        Assert.Equal(new[] { 4, 4, 4, 4 }, configuration.Quantity);
        Assert.Equal(2, configuration.Ports.Count);

        LightingPortState port2 = configuration.Ports.Single(p => p.Port == 2);
        Assert.Equal(46, port2.Mode);
        Assert.Equal(1, port2.Speed);
        Assert.Equal(2, port2.Colors.Count);
        Assert.Equal(0, port2.Colors[0].R);
        Assert.Equal(215, port2.Colors[0].G);
        Assert.Equal(255, port2.Colors[0].B);
    }

    [Fact]
    public void Read_SkipsControllersWithNoLightingPorts() {
        string folder = CreateFolder("controller0");
        WriteGzip(folder, "quantity", Setting("FanQuantity", "[4,4,4,4]"));

        Assert.Empty(Read());
    }

    // L-Connect's DeviceSettingManager.LoadAll skips a file it cannot read, and an interrupted save
    // (it writes in place) leaves exactly that, so one bad file must not cost every other look.
    [Fact]
    public void Read_ACorruptFile_IsSkippedAndReported_AndTheOtherLooksAreKept() {
        string folder = CreateFolder("controller0");
        File.WriteAllBytes(Path.Combine(folder, "bad.0"), new byte[] { 0x01, 0x02, 0x03, 0x04 }); // not gzip
        WriteGzip(folder, "p0", PortJson(0, 46, 2, 0, 4));

        Assert.Single(Read());
        Assert.EndsWith("bad.0", Assert.Single(_skipped));
    }

    [Fact]
    public void Read_ATruncatedJsonFile_IsSkipped() {
        WriteGzip(CreateFolder("controller0"), "cut", "{\"DeviceID\":\"x\",\"Ty");

        Assert.Empty(Read());
        Assert.Single(_skipped);
    }

    [Fact]
    public void Read_RequiresAClockAndBothCallbacks() {
        Assert.Throws<ArgumentNullException>(() => LConnectConfigurationReader.Read(_root, null!, (file, ex) => { }, reason => { }));
        Assert.Throws<ArgumentNullException>(() => LConnectConfigurationReader.Read(_root, new FakeClock(), null!, reason => { }));
        Assert.Throws<ArgumentNullException>(() => LConnectConfigurationReader.Read(_root, new FakeClock(), (file, ex) => { }, null!));
    }

    // A DeviceID with no interface segment is searched only up to the interface class GUID, which
    // every HID path carries, so a short instance hash cannot fall through to a token that matches all.
    [Fact]
    public void Read_ADeviceIdWithNoTokenBeforeItsClassGuid_IsSkipped() {
        WriteGzip(CreateFolder("short"), "p0",
            "{\"DeviceID\":\"\\\\?\\\\hid#vid_0cf2&pid_a102#1&2&0#{4d1e55b2-f16f-11cf-88cb-001111000030}\",\"Type\":\"LightingPort0\",\"Data\":{\"Port\":0,\"Mode\":46}}");

        Assert.Empty(Read());
    }

    // A DeviceID with no interface segment, as a device with a single HID interface has, takes the
    // instance hash before its class GUID. Whether the SL-Infinity N's path has one is not known.
    [Fact]
    public void Read_ADeviceIdWithNoInterfaceSegment_TakesTheInstanceHashBeforeItsClassGuid() {
        WriteGzip(CreateFolder("single"), "p0",
            "{\"DeviceID\":\"\\\\?\\\\hid#vid_0cf2&pid_5254#7&3d4e5f6&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}\",\"Type\":\"LightingPort0\",\"Data\":{\"Port\":0,\"Mode\":46}}");

        Assert.Equal("3d4e5f6", Assert.Single(Read()).InstanceToken);
    }

    [Fact]
    public void Read_DecompressionBomb_IsSkippedRatherThanExhaustMemory() {
        string folder = CreateFolder("controller0");
        // A tiny gzip on disk that expands well past the decompressed-size cap.
        byte[] huge = Encoding.UTF8.GetBytes(new string('a', 2 * 1024 * 1024));
        using (FileStream file = File.Create(Path.Combine(folder, "bomb.0")))
        using (var gzip = new GZipStream(file, CompressionMode.Compress)) {
            gzip.Write(huge, 0, huge.Length);
        }

        Assert.Empty(Read());
        Assert.Single(_skipped);
    }

    [Fact]
    public void Read_ParsesGalahadFanAndPumpLighting() {
        string folder = CreateFolder("galahad0");
        WriteGzip(folder, "fan", Setting("FanLEDLighting",
            "{\"Mode\":3,\"Brightness\":2,\"Speed\":4,\"Colors\":[{\"R\":255,\"G\":0,\"B\":0}],\"Direction\":1,\"SyncToPump\":true,\"NumberOfLED\":24}"));
        WriteGzip(folder, "pump", Setting("PumpLEDLighting",
            "[{\"Scope\":2,\"Mode\":2001,\"Brightness\":2,\"Speed\":3,\"Colors\":[{\"R\":0,\"G\":0,\"B\":255}],\"Direction\":5}]"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.NotNull(configuration.GalahadFan);
        Assert.Equal(3, configuration.GalahadFan!.Mode);
        Assert.Equal(24, configuration.GalahadFan.NumberOfLed);
        Assert.True(configuration.GalahadFan.SyncToPump);
        Assert.Equal(255, Assert.Single(configuration.GalahadFan.Colors).R);

        Galahad2PumpLightingState pump = Assert.Single(configuration.GalahadPumps!);
        Assert.Equal(2, pump.Scope);  // all
        Assert.Equal(2001, pump.Mode); // raw; encoder applies %1000
        Assert.Equal(255, pump.Colors[0].B);
    }

    // Galahad2TrinityController.SendPumpLEDLightingSettingRequest saves two settings in the app's
    // individual mode, Inner (0) then Outer (1), and the service writes every one: both are kept.
    [Fact]
    public void Read_KeepsEverySavedPumpScope_InOrder() {
        string folder = CreateFolder("galahad0");
        WriteGzip(folder, "pump", Setting("PumpLEDLighting", "[{\"Scope\":0,\"Mode\":1},{\"Scope\":1,\"Mode\":1002}]"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal(new[] { 0, 1 }, configuration.GalahadPumps!.Select(p => p.Scope));
        Assert.Equal(new[] { 1, 1002 }, configuration.GalahadPumps!.Select(p => p.Mode));
    }

    [Fact]
    public void Read_AnEmptyPumpArray_IsNoPumpLook() {
        string folder = CreateFolder("galahad0");
        WriteGzip(folder, "pump", Setting("PumpLEDLighting", "[]"));

        Assert.Empty(Read());
    }

    [Fact]
    public void Read_ParsesAVisionFanLookWithNamedColoursAndItsScreenRing() {
        string folder = CreateFolder("vision0");
        // Galahad2Vision.FanLightingSetting has Color1..Color4, not a Colors array, and its
        // ScreenLEDLightingSetting carries the static look under Static beside the dynamic ones.
        WriteGzip(folder, "fan", Setting("FanLEDLighting",
            "{\"Mode\":5,\"Brightness\":3,\"Speed\":2,\"Color1\":{\"A\":255,\"R\":1,\"G\":2,\"B\":3},\"Color2\":{\"R\":4,\"G\":5,\"B\":6},"
            + "\"Color3\":{\"R\":7,\"G\":8,\"B\":9},\"Color4\":{\"R\":10,\"G\":11,\"B\":12},\"Direction\":1,\"Disabled\":false,\"Source\":0,\"SyncToPump\":false,\"NumberOfLED\":24}"));
        WriteGzip(folder, "screen", Setting("ScreenLEDLighting",
            "{\"Mode\":12,\"IsDynamicMode\":false,\"SensorType\":1,\"Range\":{\"HighValue\":80,\"LowValue\":40,\"MaxValue\":100,\"MinValue\":0},"
            + "\"Static\":{\"Colors\":[{\"R\":255,\"G\":0,\"B\":0},{\"R\":0,\"G\":255,\"B\":0}],\"Speed\":50,\"Brightness\":100,\"Direction\":1},"
            + "\"DynamicHigh\":{\"Colors\":[{\"R\":255,\"G\":0,\"B\":0}],\"Speed\":-2147483648,\"Brightness\":-2147483648,\"Direction\":0},"
            + "\"DynamicLow\":{\"Colors\":[{\"R\":0,\"G\":0,\"B\":255}],\"Speed\":-2147483648,\"Brightness\":-2147483648,\"Direction\":0}}"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal(5, configuration.GalahadFan!.Mode);
        Assert.Equal(4, configuration.GalahadFan.Colors.Count);
        Assert.Equal(new RgbColor(1, 2, 3), configuration.GalahadFan.Colors[0]);
        Assert.Equal(new RgbColor(10, 11, 12), configuration.GalahadFan.Colors[3]);

        Galahad2ScreenLightingState screen = configuration.GalahadScreen!;
        Assert.Equal(12, screen.Mode);
        Assert.False(screen.IsDynamicMode);
        Assert.Equal((50, 100, 1), (screen.Speed, screen.Brightness, screen.Direction));
        Assert.Equal(2, screen.Colors.Count);
        Assert.Equal(255, screen.Colors[1].G);
    }

    // Galahad2VisionController and HydroShiftLCDController in L-Connect's service save every setting
    // under DeviceKey, the ControllerTypeID name, so the folder is md5("galahad2lcdv2") and the
    // DeviceID carries no device path to take an instance token from.
    [Theory]
    [InlineData("Galahad2LCD", 0x7391)]
    [InlineData("Galahad2LCDV2", 0x7395)]
    [InlineData("HydroShiftLCD", 0x7398)]
    [InlineData("HydroShiftLCDRGB", 0x7399)]
    [InlineData("HydroShiftLCDTL", 0x739A)]
    public void Read_AnLcdCoolerSavedUnderItsModelName_IsKeyedByItsProductId(string deviceKey, int productId) {
        string folder = CreateFolder("lcd");
        WriteGzip(folder, "fan", "{\"DeviceID\":\"" + deviceKey + "\",\"Type\":\"FanLEDLighting\",\"Data\":"
            + "{\"Mode\":1,\"Brightness\":4,\"Speed\":4,\"Color1\":{\"R\":9,\"G\":8,\"B\":7}}}");
        WriteGzip(folder, "screen", "{\"DeviceID\":\"" + deviceKey + "\",\"Type\":\"ScreenLEDLighting\",\"Data\":"
            + "{\"Mode\":1,\"IsDynamicMode\":false}}");
        WriteGzip(folder, "rotation", "{\"DeviceID\":\"" + deviceKey + "\",\"Type\":\"ScreenRotation\",\"Data\":0}");

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal(deviceKey, configuration.InstanceToken);
        Assert.Equal(productId, configuration.ProductId);
        Assert.Equal(1, configuration.GalahadFan!.Mode);
        Assert.Equal(new RgbColor(9, 8, 7), Assert.Single(configuration.GalahadFan.Colors));
        Assert.NotNull(configuration.GalahadScreen);
    }

    [Fact]
    public void Read_ALookSavedUnderADevicePath_HasNoProductId() {
        WriteGzip(CreateFolder("sli"), "p0", PortJson(0, 46, 2, 0, 4));

        Assert.Null(Assert.Single(Read()).ProductId);
    }

    [Fact]
    public void Read_ADynamicScreenRing_KeepsTheFlag_AndAMissingStaticLookReadsAsUnset() {
        string folder = CreateFolder("vision1");
        WriteGzip(folder, "screen", Setting("ScreenLEDLighting", "{\"Mode\":3,\"IsDynamicMode\":true}"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Galahad2ScreenLightingState screen = configuration.GalahadScreen!;
        Assert.True(screen.IsDynamicMode);
        Assert.Equal((int.MinValue, int.MinValue, 0), (screen.Speed, screen.Brightness, screen.Direction));
        Assert.Empty(screen.Colors);
        Assert.Null(configuration.GalahadFan); // the ring alone is a look
    }

    [Fact]
    public void Read_AScreenRingWithNothingButItsShape_DefaultsEveryMember() {
        string folder = CreateFolder("vision3");
        WriteGzip(folder, "screen", Setting("ScreenLEDLighting", "{\"Static\":{}}"));

        Galahad2ScreenLightingState screen = Assert.Single(Read()).GalahadScreen!;

        Assert.Equal(0, screen.Mode);
        Assert.False(screen.IsDynamicMode);
        Assert.Equal((int.MinValue, int.MinValue, 0), (screen.Speed, screen.Brightness, screen.Direction));
        Assert.Empty(screen.Colors);
    }

    [Fact]
    public void Read_NamedFanColours_StopAtTheFirstMissingOne() {
        string folder = CreateFolder("vision2");
        WriteGzip(folder, "fan", Setting("FanLEDLighting", "{\"Mode\":1,\"Color1\":{\"R\":1,\"G\":1,\"B\":1},\"Color3\":{\"R\":3,\"G\":3,\"B\":3}}"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal(new RgbColor(1, 1, 1), Assert.Single(configuration.GalahadFan!.Colors));
    }

    [Fact]
    public void Read_ParsesTheMergeOrderBesideTheLook() {
        string folder = CreateFolder("merged");
        WriteGzip(folder, "p0", PortJson(0, mode: 107, speed: 0, direction: 0, brightness: 0, "{\"R\":255,\"G\":0,\"B\":0}"));
        WriteGzip(folder, "order", Setting("MergeOrder", "[3,2,1,0]"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal(new[] { 3, 2, 1, 0 }, configuration.MergeOrder);
    }

    [Fact]
    public void Read_ParsesTlPerFanLighting() {
        string folder = CreateFolder("tl0");
        // LightingConfigs[port]{ PortType -> GroupElement[] }; "LED" is the LED port, one ungrouped
        // group of two fans.
        string collection =
            "{\"IsMerged\":false,\"LightingConfigs\":[{\"LED\":[{\"IsGrouping\":false,\"Configs\":["
            + "{\"Mode\":3,\"Speed\":2,\"Direction\":0,\"Brightness\":2,\"Colors\":[{\"R\":255,\"G\":0,\"B\":0}]},"
            + "{\"Mode\":1003,\"Speed\":2,\"Direction\":1,\"Brightness\":2,\"Colors\":[{\"R\":0,\"G\":255,\"B\":0}]}"
            + "]}]}]}";
        WriteGzip(folder, "lighting", Setting("Lighting", collection));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.NotNull(configuration.TlFans);
        Assert.Equal(2, configuration.TlFans!.Count);
        Assert.Equal((0, 0), (configuration.TlFans[0].Port, configuration.TlFans[0].FanIndex));
        Assert.Equal(255, configuration.TlFans[0].Colors[0].R);
        Assert.Equal((0, 1), (configuration.TlFans[1].Port, configuration.TlFans[1].FanIndex));
        Assert.Equal(1003, configuration.TlFans[1].Mode); // raw mode; encoder applies %1000
        Assert.Equal(255, configuration.TlFans[1].Colors[0].G);
    }

    [Fact]
    public void Read_TlGroupedOnlyLook_ProducesNothing() {
        string folder = CreateFolder("tlgrouped");
        // A grouped element carries a single whole-group look with no per-fan count, so the reader
        // produces no per-fan looks and the controller (having no other look) is skipped.
        string collection =
            "{\"IsMerged\":false,\"LightingConfigs\":[{\"LED\":[{\"IsGrouping\":true,\"Configs\":["
            + "{\"Mode\":3,\"Speed\":2,\"Direction\":0,\"Brightness\":2,\"Colors\":[{\"R\":255,\"G\":0,\"B\":0}]}"
            + "]}]}]}";
        WriteGzip(folder, "lighting", Setting("Lighting", collection));

        Assert.Empty(Read());
    }

    [Fact]
    public void Read_SkipsIncompleteSettings_AndKeepsTheRest() {
        string folder = CreateFolder("partial");
        // A port with no Mode, a pump saved as an empty list and a TL collection with no configurations
        // each contribute nothing; the one complete port still makes a look.
        WriteGzip(folder, "p0", Setting("LightingPort0", "{\"Port\":0}"));
        WriteGzip(folder, "pump", Setting("PumpLEDLighting", "[]"));
        WriteGzip(folder, "tl", Setting("Lighting", "{\"IsMerged\":false}"));
        WriteGzip(folder, "p1", PortJson(1, mode: 46, speed: 1, direction: 0, brightness: 0));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        LightingPortState port = Assert.Single(configuration.Ports);
        Assert.Equal(1, port.Port);
        Assert.Null(configuration.GalahadPumps);
        Assert.Null(configuration.TlFans);
    }

    [Fact]
    public void ControllerConfig_RequiresAnInstanceTokenAndPorts() {
        Assert.Throws<ArgumentException>(() => new LConnectControllerConfiguration("", new List<LightingPortState>(), null));
        Assert.Throws<ArgumentException>(() => new LConnectControllerConfiguration(null!, new List<LightingPortState>(), null));
        Assert.Throws<ArgumentNullException>(() => new LConnectControllerConfiguration("71d6ab5", null!, null));
    }

    // Settings exactly as L-Connect 2.1.29 writes them: each was produced by serialising L-Connect.Core's
    // own setting types through DeviceSetting<T> with System.Text.Json's default options, which is what
    // DeviceSettingManager.Save does. Hand-written fixtures hid a wrong TL key before, so every family's
    // look is also checked against L-Connect's real output.
    [Fact]
    public void Read_TheUniSettingsLConnectWrites() {
        string folder = CreateFolder("uni");
        WriteGzip(folder, "port", GoldenUniPort);
        WriteGzip(folder, "quantity", GoldenUniQuantity);
        WriteGzip(folder, "merge", GoldenUniMerge);
        WriteGzip(folder, "sync", GoldenUniSync);

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal("71d6ab5", configuration.InstanceToken);
        LightingPortState port = Assert.Single(configuration.Ports);
        Assert.Equal((2, 26, 3, 1, 4), (port.Port, port.Mode, port.Speed, port.Direction, port.Brightness));
        Assert.Equal(new[] { new RgbColor(255, 0, 0), new RgbColor(0, 0, 255) }, port.Colors);
        Assert.Equal(new[] { 4, 3, 2, 1 }, configuration.Quantity);
        Assert.Equal(new[] { 3, 2, 1, 0 }, configuration.MergeOrder);
        Assert.True(configuration.MotherboardArgbSync);
        Assert.Empty(_skipped);
    }

    [Fact]
    public void Read_TheStrimerPlusPortLConnectWrites() {
        WriteGzip(CreateFolder("strimer"), "port", GoldenStrimerPort);

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal("5e6f7a8", configuration.InstanceToken);
        LightingPortState port = Assert.Single(configuration.Ports);
        Assert.Equal((5, 7, 1, 1, 2), (port.Port, port.Mode, port.Speed, port.Direction, port.Brightness));
        Assert.Equal(new RgbColor(0, 0, 255), Assert.Single(port.Colors));
    }

    [Fact]
    public void Read_TheGalahadTrinityLookLConnectWrites() {
        string folder = CreateFolder("trinity");
        WriteGzip(folder, "fan", GoldenTrinityFan);
        WriteGzip(folder, "pump", GoldenTrinityPump);

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal("1a2b3c4", configuration.InstanceToken);
        Galahad2FanLightingState fan = configuration.GalahadFan!;
        Assert.Equal((3, 4, 1, 2, 24, true), (fan.Mode, fan.Speed, fan.Direction, fan.Brightness, fan.NumberOfLed, fan.SyncToPump));
        Assert.Equal(new RgbColor(255, 0, 0), Assert.Single(fan.Colors));
        Assert.Equal(new[] { (0, 1, 3, 1, 2), (1, 1002, 1, 0, 4) },
            configuration.GalahadPumps!.Select(p => (p.Scope, p.Mode, p.Speed, p.Direction, p.Brightness)));
        Assert.Equal(new RgbColor(0, 0, 255), Assert.Single(configuration.GalahadPumps![1].Colors));
    }

    [Fact]
    public void Read_TheGalahadVisionLookLConnectWrites() {
        string folder = CreateFolder("vision");
        WriteGzip(folder, "fan", GoldenVisionFan);
        WriteGzip(folder, "screen", GoldenVisionScreen);

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal(0x7395, configuration.ProductId);
        Galahad2FanLightingState fan = configuration.GalahadFan!;
        Assert.Equal((5, 2, 1, 3, 24, false), (fan.Mode, fan.Speed, fan.Direction, fan.Brightness, fan.NumberOfLed, fan.SyncToPump));
        Assert.Equal(new[] { new RgbColor(1, 2, 3), new RgbColor(4, 5, 6), new RgbColor(7, 8, 9), new RgbColor(10, 11, 12) }, fan.Colors);
        Galahad2ScreenLightingState screen = configuration.GalahadScreen!;
        Assert.Equal((12, false, 50, 100, 1), (screen.Mode, screen.IsDynamicMode, screen.Speed, screen.Brightness, screen.Direction));
        Assert.Equal(new[] { new RgbColor(255, 0, 0), new RgbColor(0, 255, 0) }, screen.Colors);
    }

    [Fact]
    public void Read_TheHydroShiftLcdLookLConnectWrites() {
        WriteGzip(CreateFolder("hydroshift"), "fan", GoldenHydroshiftFan);

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal(0x7399, configuration.ProductId);
        Galahad2FanLightingState fan = configuration.GalahadFan!;
        Assert.Equal((16, 1, 2, 4, 36), (fan.Mode, fan.Speed, fan.Direction, fan.Brightness, fan.NumberOfLed));
        Assert.Equal(new RgbColor(9, 8, 7), Assert.Single(fan.Colors));
    }

    [Fact]
    public void Read_TheTlLookLConnectWrites() {
        WriteGzip(CreateFolder("tl"), "lighting", GoldenTl);

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal("2b3c4d5e", configuration.InstanceToken);
        TlFanLightingState fan = Assert.Single(configuration.TlFans!);
        Assert.Equal((0, 0, 3, 2, 0, 2), (fan.Port, fan.FanIndex, fan.Mode, fan.Speed, fan.Direction, fan.Brightness));
        Assert.Equal(new RgbColor(255, 0, 0), Assert.Single(fan.Colors));
    }

    private const string GoldenUniPort = """
        {"DeviceID":"\\\\?\\hid#vid_0cf2\u0026pid_a102\u0026mi_01#d\u002671d6ab5\u00260\u00260000#{4d1e55b2-f16f-11cf-88cb-001111000030}","Type":"LightingPort2","Data":{"Port":2,"Mode":26,"Speed":3,"Direction":1,"Brightness":4,"Colors":[{"ColorContext":null,"A":255,"R":255,"G":0,"B":0,"ScA":1,"ScR":1,"ScG":0,"ScB":0},{"ColorContext":null,"A":255,"R":0,"G":0,"B":255,"ScA":1,"ScR":0,"ScG":0,"ScB":1}]}}
        """;

    private const string GoldenUniQuantity = """
        {"DeviceID":"\\\\?\\hid#vid_0cf2\u0026pid_a102\u0026mi_01#d\u002671d6ab5\u00260\u00260000#{4d1e55b2-f16f-11cf-88cb-001111000030}","Type":"FanQuantity","Data":[4,3,2,1]}
        """;

    private const string GoldenUniMerge = """
        {"DeviceID":"\\\\?\\hid#vid_0cf2\u0026pid_a102\u0026mi_01#d\u002671d6ab5\u00260\u00260000#{4d1e55b2-f16f-11cf-88cb-001111000030}","Type":"MergeOrder","Data":[3,2,1,0]}
        """;

    private const string GoldenUniSync = """
        {"DeviceID":"\\\\?\\hid#vid_0cf2\u0026pid_a102\u0026mi_01#d\u002671d6ab5\u00260\u00260000#{4d1e55b2-f16f-11cf-88cb-001111000030}","Type":"MotherboardARGBSync","Data":true}
        """;

    private const string GoldenStrimerPort = """
        {"DeviceID":"\\\\?\\hid#vid_0cf2\u0026pid_a200\u0026mi_01#d\u00265e6f7a8\u00260\u00260000#{4d1e55b2-f16f-11cf-88cb-001111000030}","Type":"Port5","Data":{"Port":5,"Mode":7,"Speed":1,"Direction":1,"Brightness":2,"Colors":[{"ColorContext":null,"A":255,"R":0,"G":0,"B":255,"ScA":1,"ScR":0,"ScG":0,"ScB":1}]}}
        """;

    private const string GoldenTrinityFan = """
        {"DeviceID":"\\\\?\\hid#vid_0416\u0026pid_7371\u0026mi_02#8\u00261a2b3c4\u00260\u00260000#{4d1e55b2-f16f-11cf-88cb-001111000030}","Type":"FanLEDLighting","Data":{"Mode":3,"Brightness":2,"Speed":4,"Colors":[{"ColorContext":null,"A":255,"R":255,"G":0,"B":0,"ScA":1,"ScR":1,"ScG":0,"ScB":0}],"Direction":1,"Disabled":false,"Source":0,"SyncToPump":true,"NumberOfLED":24}}
        """;

    private const string GoldenTrinityPump = """
        {"DeviceID":"\\\\?\\hid#vid_0416\u0026pid_7371\u0026mi_02#8\u00261a2b3c4\u00260\u00260000#{4d1e55b2-f16f-11cf-88cb-001111000030}","Type":"PumpLEDLighting","Data":[{"Scope":0,"Mode":1,"Brightness":2,"Speed":3,"Colors":[{"ColorContext":null,"A":255,"R":255,"G":0,"B":0,"ScA":1,"ScR":1,"ScG":0,"ScB":0}],"Direction":1,"Disabled":false,"Source":0},{"Scope":1,"Mode":1002,"Brightness":4,"Speed":1,"Colors":[{"ColorContext":null,"A":255,"R":0,"G":0,"B":255,"ScA":1,"ScR":0,"ScG":0,"ScB":1}],"Direction":0,"Disabled":false,"Source":0}]}
        """;

    private const string GoldenVisionFan = """
        {"DeviceID":"Galahad2LCDV2","Type":"FanLEDLighting","Data":{"Mode":5,"Brightness":3,"Speed":2,"Color1":{"ColorContext":null,"A":255,"R":1,"G":2,"B":3,"ScA":1,"ScR":0.000303527,"ScG":0.000607054,"ScB":0.000910581},"Color2":{"ColorContext":null,"A":255,"R":4,"G":5,"B":6,"ScA":1,"ScR":0.001214108,"ScG":0.001517635,"ScB":0.001821162},"Color3":{"ColorContext":null,"A":255,"R":7,"G":8,"B":9,"ScA":1,"ScR":0.0021246888,"ScG":0.002428216,"ScB":0.002731743},"Color4":{"ColorContext":null,"A":255,"R":10,"G":11,"B":12,"ScA":1,"ScR":0.00303527,"ScG":0.0033465358,"ScB":0.0036765074},"Direction":1,"Disabled":false,"Source":0,"SyncToPump":false,"NumberOfLED":24}}
        """;

    private const string GoldenVisionScreen = """
        {"DeviceID":"Galahad2LCDV2","Type":"ScreenLEDLighting","Data":{"Mode":12,"IsDynamicMode":false,"SensorType":1,"Range":{"HighValue":0,"LowValue":0,"MaxValue":0,"MinValue":0},"Static":{"Colors":[{"ColorContext":null,"A":255,"R":255,"G":0,"B":0,"ScA":1,"ScR":1,"ScG":0,"ScB":0},{"ColorContext":null,"A":255,"R":0,"G":255,"B":0,"ScA":1,"ScR":0,"ScG":1,"ScB":0}],"Speed":50,"Brightness":100,"Direction":1},"DynamicHigh":{"Colors":null,"Speed":0,"Brightness":0,"Direction":0},"DynamicLow":{"Colors":null,"Speed":0,"Brightness":0,"Direction":0}}}
        """;

    private const string GoldenHydroshiftFan = """
        {"DeviceID":"HydroShiftLCDRGB","Type":"FanLEDLighting","Data":{"Mode":16,"Brightness":4,"Speed":1,"Colors":[{"ColorContext":null,"A":255,"R":9,"G":8,"B":7,"ScA":1,"ScR":0.002731743,"ScG":0.002428216,"ScB":0.0021246888}],"Direction":2,"Disabled":false,"Source":0,"SyncToPump":false,"NumberOfLED":36}}
        """;

    private const string GoldenTl = """
        {"DeviceID":"\\\\?\\hid#vid_0416&pid_7372&mi_01#7&2b3c4d5e&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}","Type":"Lighting","Data":{"IsMerged":false,"MergedLightingConfigs":null,"LightingConfigs":[{"LED":[{"IsGrouping":false,"IsSyncSideMode":false,"IsSyncBottomSide":false,"IsSingleSideMode":false,"Configs":[{"Mode":3,"Speed":2,"Direction":0,"Brightness":2,"Colors":[{"ColorContext":null,"A":255,"R":255,"G":0,"B":0,"ScA":1,"ScR":1,"ScG":0,"ScB":0}]}]}]}]}}
        """;

    private IReadOnlyList<LConnectControllerConfiguration> Read()
        => Read(new FakeClock());

    private IReadOnlyList<LConnectControllerConfiguration> Read(IClock clock)
        => LConnectConfigurationReader.Read(
            _root,
            clock,
            (file, ex) => {
                _skipped.Add(file);
                _reasons.Add(ex);
            },
            _stopped.Add);

    private string CreateFolder(string name) {
        string folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string PortJson(int port, int mode, int speed, int direction, int brightness, params string[] colors)
        => Setting(
            "LightingPort" + port,
            "{\"Port\":" + port + ",\"Mode\":" + mode + ",\"Speed\":" + speed + ",\"Direction\":" + direction
            + ",\"Brightness\":" + brightness + ",\"Colors\":[" + string.Join(",", colors) + "]}");

    private static string Setting(string type, string dataJson)
        => "{\"DeviceID\":\"" + DeviceId.Replace("\\", "\\\\") + "\",\"Type\":\"" + type + "\",\"Data\":" + dataJson + "}";

    private static void WriteGzip(string folder, string name, string json) => LConnectDirectory.WriteGzip(folder, name, json);

    [Fact]
    public void Read_AnEmptyDirectoryName_ReturnsEmpty()
        => Assert.Empty(LConnectConfigurationReader.Read(string.Empty, new FakeClock(), (file, ex) => _skipped.Add(file), _stopped.Add));

    [Fact]
    public void Read_SkipsSettingsWithoutAnIdentity_OrAnInstanceToken() {
        string folder = CreateFolder("odd");
        WriteGzip(folder, "no-id", "{\"Type\":\"LightingPort0\",\"Data\":{\"Port\":0,\"Mode\":46}}");
        WriteGzip(folder, "no-type", "{\"DeviceID\":\"x\",\"Data\":{\"Port\":0,\"Mode\":46}}");
        WriteGzip(folder, "no-token", "{\"DeviceID\":\"zz\",\"Type\":\"LightingPort0\",\"Data\":{\"Port\":0,\"Mode\":46}}");
        WriteGzip(folder, "no-data", Setting("LightingPort0", "null").Replace(",\"Data\":null", string.Empty));

        Assert.Empty(Read());
    }

    [Fact]
    public void Read_ADeviceIdWithoutAnInterfaceSegment_UsesItsFirstHexRun() {
        string folder = CreateFolder("bare");
        WriteGzip(folder, "p0", "{\"DeviceID\":\"usb-9c2f7a3-x\",\"Type\":\"LightingPort0\",\"Data\":{\"Port\":0,\"Mode\":46}}");

        Assert.Equal("9c2f7a3", Assert.Single(Read()).InstanceToken);
    }

    [Fact]
    public void Read_MissingOptionalMembers_DefaultToZero() {
        string folder = CreateFolder("sparse");
        // A port with only its identity and mode; colours with no channels; a Galahad fan and pump
        // and a TL fan with nothing but their shape; a quantity list holding a non-number.
        WriteGzip(folder, "p0", Setting("LightingPort0", "{\"Port\":0,\"Mode\":46,\"Colors\":[{}]}"));
        WriteGzip(folder, "fan", Setting("FanLEDLighting", "{}"));
        WriteGzip(folder, "pump", Setting("PumpLEDLighting", "[{}]"));
        WriteGzip(folder, "tl", Setting("Lighting", "{\"LightingConfigs\":[{\"LED\":[{\"Configs\":[{}]}]},{}]}"));
        WriteGzip(folder, "quantity", Setting("FanQuantity", "[4,\"x\"]"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        LightingPortState port = Assert.Single(configuration.Ports);
        Assert.Equal((0, 0, 0), (port.Speed, port.Direction, port.Brightness));
        Assert.Equal(new RgbColor(0, 0, 0), Assert.Single(port.Colors));
        Assert.Equal(0, configuration.GalahadFan!.Mode);
        Assert.Equal(24, configuration.GalahadFan.NumberOfLed);
        Assert.False(configuration.GalahadFan.SyncToPump);
        Assert.Equal(0, Assert.Single(configuration.GalahadPumps!).Scope);
        Assert.Null(configuration.MergeOrder);
        Assert.Null(configuration.GalahadScreen);
        TlFanLightingState fan = Assert.Single(configuration.TlFans!);
        Assert.Equal((0, 0, 0, 0), (fan.Mode, fan.Speed, fan.Direction, fan.Brightness));
        Assert.Equal(new[] { 4, 0 }, configuration.Quantity);
    }

    [Fact]
    public void Read_MotherboardArgbSync_IsReadBesideTheLook() {
        string folder = CreateFolder("synced");
        WriteGzip(folder, "p0", PortJson(0, mode: 26, speed: 0, direction: 0, brightness: 0, "{\"R\":255,\"G\":0,\"B\":0}"));
        WriteGzip(folder, "sync", Setting("MotherboardARGBSync", "true"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.True(configuration.MotherboardArgbSync);
        Assert.Single(configuration.Ports); // the look is still read, for when the switch is turned off again
    }

    [Fact]
    public void Read_MotherboardArgbSyncAlone_IsAConfiguration() {
        // L-Connect hands a controller's LEDs to the motherboard whether or not a look was ever
        // saved for it, so the switch on its own is a configuration to act on.
        string folder = CreateFolder("synconly");
        WriteGzip(folder, "sync", Setting("MotherboardARGBSync", "true"));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.True(configuration.MotherboardArgbSync);
        Assert.Empty(configuration.Ports);
        Assert.Equal("71d6ab5", configuration.InstanceToken);
    }

    [Theory]
    [InlineData("false")]  // switched off again
    [InlineData("1")]      // not a bool: L-Connect's own parse fails and it reads the switch as off
    [InlineData("\"on\"")]
    public void Read_MotherboardArgbSyncThatIsOffOrMalformed_ReadsAsOff(string data) {
        string folder = CreateFolder("unsynced");
        WriteGzip(folder, "p0", PortJson(0, mode: 26, speed: 0, direction: 0, brightness: 0));
        WriteGzip(folder, "sync", Setting("MotherboardARGBSync", data));

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.False(configuration.MotherboardArgbSync);
    }

    [Fact]
    public void Read_MotherboardArgbSyncOffAlone_IsNotAConfiguration() {
        string folder = CreateFolder("offonly");
        WriteGzip(folder, "sync", Setting("MotherboardARGBSync", "false"));

        Assert.Empty(Read());
    }

    [Fact]
    public void Read_SkipsAPortSettingWithoutItsPortNumber() {
        string folder = CreateFolder("noport");
        WriteGzip(folder, "p", Setting("LightingPort0", "{\"Mode\":46}"));

        Assert.Empty(Read());
    }

    // L-Connect's folder is writable by every local account. A DeviceID of "mi_a#" repeated, with no
    // "#{" in it, made the instance-segment regex scan to the end from every start: 8 seconds for 64
    // KiB, 145 for 256 KiB, on FanControl's Initialize thread. Now it is refused before any regex.
    [Fact]
    public void Read_ADeviceIdLongerThanAnyDevicePath_IsSkippedBeforeAnyRegexSeesIt() {
        string folder = CreateFolder("hostile");
        string id = string.Concat(Enumerable.Repeat("mi_a#", 64 * 1024 / 5));
        WriteGzip(folder, "a", "{\"DeviceID\":\"" + id + "\",\"Type\":\"LightingPort0\",\"Data\":{\"Port\":0,\"Mode\":46}}");
        WriteGzip(folder, "p0", PortJson(0, 46, 2, 0, 4));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<LConnectControllerConfiguration> configurations = Read();
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds < 2000, "the hostile DeviceID took " + watch.ElapsedMilliseconds + " ms");
        Assert.Single(configurations);
        Assert.EndsWith("a.0", Assert.Single(_skipped));
        Assert.Contains("is 65535 characters, longer than any device path (1024 at most)", Assert.IsType<FormatException>(Assert.Single(_reasons)).Message);
    }

    [Fact]
    public void Read_ADeviceIdAtTheCap_IsRead() {
        string id = DeviceId + new string('0', LConnectConfigurationReader.MaximumDeviceIdLength - DeviceId.Length);
        WriteGzip(
            CreateFolder("long"),
            "p0",
            "{\"DeviceID\":\"" + id.Replace("\\", "\\\\") + "\",\"Type\":\"LightingPort0\",\"Data\":{\"Port\":0,\"Mode\":46}}");

        Assert.Equal("71d6ab5", Assert.Single(Read()).InstanceToken);
        Assert.Empty(_skipped);
    }

    // A regex that times out is an unusable setting like any other, skipped with the reason.
    [Fact]
    public void IsUnreadable_IsASettingsFault_OrARegexThatTimedOut() {
        Assert.True(LConnectConfigurationReader.IsUnreadable(new FormatException()));
        Assert.True(LConnectConfigurationReader.IsUnreadable(new System.Text.RegularExpressions.RegexMatchTimeoutException()));
        Assert.False(LConnectConfigurationReader.IsUnreadable(new InvalidOperationException()));
    }

    // Repeated port settings piled up: 500 files saying LightingPort0 for one controller gave a look
    // of 500 ports, every one written to the device. One look per port, the last read winning.
    [Fact]
    public void Read_APortSavedTwice_IsOneLook_TheLastReadWinning() {
        string first = CreateFolder("first");
        string second = CreateFolder("second");
        WriteGzip(first, "p0", PortJson(0, mode: 1, speed: 0, direction: 0, brightness: 0));
        WriteGzip(first, "p1", PortJson(1, mode: 2, speed: 0, direction: 0, brightness: 0));
        WriteGzip(second, "p0", PortJson(0, mode: 3, speed: 0, direction: 0, brightness: 0));
        int lastMode = Directory.EnumerateDirectories(_root).Last() == second ? 3 : 1;

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal(2, configuration.Ports.Count);
        Assert.Equal(lastMode, Assert.Single(configuration.Ports, p => p.Port == 0).Mode);
        Assert.Equal(2, Assert.Single(configuration.Ports, p => p.Port == 1).Mode);
    }

    [Fact]
    public void Read_TakesAtMostTheFolderCap_AndSaysSoOnce() {
        for (int i = 0; i <= LConnectConfigurationReader.MaximumFolders; i++) {
            string token = (0x1000000 + i).ToString("x7", System.Globalization.CultureInfo.InvariantCulture);
            WriteGzip(CreateFolder("f" + i.ToString("d3", System.Globalization.CultureInfo.InvariantCulture)), "p0", Setting("LightingPort0", "{\"Port\":0,\"Mode\":46}").Replace("71d6ab5", token));
        }

        Assert.Equal(LConnectConfigurationReader.MaximumFolders, Read().Count);
        Assert.Equal(_root + " holds more than 64 folders, more than any L-Connect install; only the first 64 were read", Assert.Single(_stopped));
    }

    // A folder over the file cap is cut off, and which of its settings were read is arbitrary (real
    // names are hashes), so its device is left out whole rather than given part of its look; a device
    // whose folder was read in full keeps its look, and the bound is said once.
    [Fact]
    public void Read_AFolderOverTheFileCap_LeavesItsDeviceOutWhole_KeepsTheOthers_AndSaysSoOnce() {
        string whole = CreateFolder("a");
        WriteGzip(whole, "p0", Setting("LightingPort0", "{\"Port\":0,\"Mode\":46}").Replace("71d6ab5", "1111111"));
        WriteGzip(whole, "quantity", Setting("FanQuantity", "[4,4,4,4]").Replace("71d6ab5", "1111111"));
        foreach (string folder in new[] { CreateFolder("b"), CreateFolder("c") }) {
            for (int port = 0; port <= LConnectConfigurationReader.MaximumFilesPerFolder; port++) {
                WriteGzip(folder, "p" + port.ToString("d3", System.Globalization.CultureInfo.InvariantCulture), PortJson(port, 46, 0, 0, 0));
            }
        }

        LConnectControllerConfiguration configuration = Assert.Single(Read());

        Assert.Equal("1111111", configuration.InstanceToken);
        Assert.Equal(new[] { 4, 4, 4, 4 }, configuration.Quantity);
        string line = Assert.Single(_stopped);
        Assert.EndsWith(" holds more than 64 settings, more than any L-Connect device has; the look of the device it was read for is left out", line);
    }

    // The time budget stopping the read inside a folder leaves that folder's device out whole: here
    // its ports were read but its MotherboardARGBSync, which hands the controller to the motherboard,
    // was not, and a look written to it would take the lights from the motherboard. The device read
    // in full before it keeps its look.
    [Fact]
    public void Read_StopsAtItsTimeBudget_LeavingOutTheDeviceItWasReading_AndKeepingTheOnesReadInFull() {
        string first = CreateFolder("a-whole");
        for (int port = 0; port < 2; port++) {
            WriteGzip(first, "p" + port.ToString(System.Globalization.CultureInfo.InvariantCulture), PortJson(port, 46, 0, 0, 0).Replace("71d6ab5", "1111111"));
        }

        string cut = CreateFolder("b-cut");
        for (int port = 0; port < 3; port++) {
            WriteGzip(cut, "p" + port.ToString(System.Globalization.CultureInfo.InvariantCulture), PortJson(port, 46, 0, 0, 0));
        }

        WriteGzip(cut, "z-sync", Setting("MotherboardARGBSync", "true"));

        // Each look at the clock is a second later: the read starts at 0 s and checks before each
        // file, so the files checked at 1 to 5 seconds (the first folder's two, and three ports of the
        // second) are read and the sync switch, checked at 6, is not.
        IReadOnlyList<LConnectControllerConfiguration> configurations = Read(new SteppingClock(TimeSpan.FromSeconds(1)));

        LConnectControllerConfiguration configuration = Assert.Single(configurations);
        Assert.Equal("1111111", configuration.InstanceToken);
        Assert.Equal(2, configuration.Ports.Count);
        Assert.Equal(
            "reading " + _root + " took more than 5 seconds; stopped before " + Path.Combine(cut, "z-sync.0") + ", keeping only the looks of the devices read in full",
            Assert.Single(_stopped));
    }

    [Fact]
    public void Read_AClockSteppedBack_DoesNotStopTheRead() {
        string folder = CreateFolder("back");
        for (int port = 0; port < 3; port++) {
            WriteGzip(folder, "p" + port.ToString(System.Globalization.CultureInfo.InvariantCulture), PortJson(port, 46, 0, 0, 0));
        }

        Assert.Equal(3, Assert.Single(Read(new SteppingClock(TimeSpan.FromHours(-1)))).Ports.Count);
        Assert.Empty(_stopped);
    }

    // Twenty settings each exactly at the decompression cap, so every one is decompressed in full and
    // reaches the parser, which refuses it at its value cap: read and skipped in a bounded time. Each
    // takes tens of milliseconds, a few times that under the coverage run; at the old 8 MiB cap each
    // took 0.8 s. The bound is generous so a loaded runner cannot fail it with the code correct.
    [Fact]
    public void Read_ManySettingsAtTheDecompressionCap_AreSkippedQuickly() {
        string folder = CreateFolder("big");
        const string Head = "{\"DeviceID\":\"x\",\"Type\":\"y\",\"Data\":[";
        const string Tail = "0]}";
        int zeros = (LConnectFile.MaxDecompressedBytes - Head.Length - Tail.Length) / 2;
        string body = Head + string.Concat(Enumerable.Repeat("0,", zeros)) + Tail;
        Assert.Equal(LConnectFile.MaxDecompressedBytes, Encoding.UTF8.GetByteCount(body));
        WriteGzip(folder, "0", body);
        for (int i = 1; i < 20; i++) {
            File.Copy(Path.Combine(folder, "0.0"), Path.Combine(folder, i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".0"));
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(Read());
        watch.Stop();

        Assert.Equal(20, _skipped.Count);
        Assert.All(_reasons, reason => Assert.Contains("more than " + JsonValue.MaxValues.ToString(System.Globalization.CultureInfo.InvariantCulture) + " values", reason.Message, StringComparison.Ordinal));
        Assert.True(watch.ElapsedMilliseconds < 15000, "20 settings took " + watch.ElapsedMilliseconds + " ms");
    }

    // A clock that moves on by a fixed step each time it is read.
    private sealed class SteppingClock : IClock {
        private readonly TimeSpan _step;
        private DateTime _now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private bool _started;

        public SteppingClock(TimeSpan step) {
            _step = step;
        }

        public DateTime UtcNow {
            get {
                if (_started) {
                    _now += _step;
                }

                _started = true;
                return _now;
            }
        }
    }
}
#endif
