using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// Reading what L-Connect saved for the wireless devices - the master's channel, the rendered effect
/// per device, every water block's screen - and what a bad file costs: only its own feature, with a
/// log line naming the file and the reason.
/// </summary>
public sealed class LConnectWirelessConfigurationTests : IDisposable {
    // The shape System.Text.Json gives L-Connect's saved RgbEffect (RfDevice.rgbEffect's setter).
    private const string SavedEffect = "{\"total_frame\":40,\"interval\":33.5,\"rgb_data\":null,\"data\":\"AQIDBA==\","
        + "\"RgbEffectType\":0,\"effect_index\":\"ChQeKA==\",\"total_sub_frame\":2,\"sub_interval\":11,\"led_num\":96}";

    // One LWirelessPumpConfig as DeviceSettingManager saves it.
    private const string FullBlock = "{\"WirelessTemplateIndex\":6,\"AioParams\":{"
        + "\"LoopInterval\":4,\"PumpEnable\":false,\"FanSpeed\":1800,\"FanSpeedEnable\":true,\"LcdBrightness\":55,\"Rotation\":2,"
        + "\"StrColor\":{\"A\":255,\"R\":1,\"G\":2,\"B\":3,\"ScA\":1.0},"
        + "\"ValColor\":{\"A\":254,\"R\":4,\"G\":5,\"B\":6},"
        + "\"UintColor\":{\"A\":253,\"R\":7,\"G\":8,\"B\":9}}}";

    private readonly string _root;
    private readonly string _wireless;
    private readonly string _device;
    private readonly string _pumpFile;
    private readonly string _screenFile;
    private readonly FakeLogger _log = new FakeLogger();

    public LConnectWirelessConfigurationTests() {
        _root = Path.Combine(Path.GetTempPath(), "lianli-wireless-config-" + Guid.NewGuid().ToString("N"));
        _wireless = Path.Combine(_root, "slv3", "config");
        Directory.CreateDirectory(_wireless);
        _device = Path.Combine(_root, "device");
        _pumpFile = Path.Combine(_root, "pump.0");
        _screenFile = Path.Combine(_root, "wirelesslcd.0");
    }

    public void Dispose() {
        TempDirectory.Delete(_root);
    }

    private void WritePumpSettings(string json) => WriteGzip(_pumpFile, Encoding.UTF8.GetBytes(json));

    private void WriteScreenSettings(string json) => WriteGzip(_screenFile, Encoding.UTF8.GetBytes(json));

    private void WriteGzip(byte[] bytes) => WriteGzip(_pumpFile, bytes);

    private static void WriteGzip(string path, byte[] bytes) {
        using FileStream file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionMode.Compress);
        gzip.Write(bytes, 0, bytes.Length);
    }

    private LConnectWirelessConfiguration Configuration(bool readsEffects = true)
        => new LConnectWirelessConfiguration(_wireless, _device, _pumpFile, _screenFile, readsEffects, _log);

    [Fact]
    public void ParseEffect_ReadsEveryMemberOfASavedEffect() {
        WirelessSavedEffect effect = LConnectWirelessConfiguration.ParseEffect(SavedEffect);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, effect.Data);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, effect.EffectIndex);
        Assert.Equal(40, effect.TotalFrame);
        Assert.Equal(2, effect.TotalSubFrame);
        Assert.Equal(96, effect.LedNum);
        Assert.Equal(33.5, effect.Interval);
        Assert.Equal(11.0, effect.SubInterval);
    }

    [Fact]
    public void ParseEffect_TheOptionalMembersDefaultToZero() {
        WirelessSavedEffect effect = LConnectWirelessConfiguration.ParseEffect(
            "{\"data\":\"AQID\",\"effect_index\":\"ChQeKA==\",\"total_frame\":1,\"interval\":2,\"led_num\":1}");

        Assert.Equal(0, effect.TotalSubFrame);
        Assert.Equal(0.0, effect.SubInterval);
    }

    [Theory]
    [InlineData("not json", "invalid")]
    [InlineData("{\"total_frame\":40,\"interval\":33.5,\"led_num\":96}", "\"data\" is missing")]
    [InlineData("{\"data\":\"\",\"effect_index\":\"ChQeKA==\",\"total_frame\":1,\"interval\":1,\"led_num\":1}", "\"data\" is 0 bytes")]
    [InlineData("{\"data\":\"AQID\",\"effect_index\":\"AQI=\",\"total_frame\":1,\"interval\":1,\"led_num\":1}", "\"effect_index\" is not 4 bytes")]
    [InlineData("{\"data\":\"AQID\",\"effect_index\":\"ChQeKA==\",\"total_frame\":0,\"interval\":1,\"led_num\":1}", "\"total_frame\" is not positive")]
    [InlineData("{\"data\":\"AQID\",\"effect_index\":\"ChQeKA==\",\"total_frame\":1,\"interval\":1,\"led_num\":256}", "\"led_num\" is not a byte")]
    [InlineData("{\"data\":\"AQID\",\"effect_index\":\"ChQeKA==\",\"total_frame\":1,\"interval\":1,\"led_num\":-1}", "\"led_num\" is not a byte")]
    [InlineData("{\"data\":\"AQID\",\"effect_index\":\"ChQeKA==\",\"total_frame\":1,\"led_num\":1}", "\"interval\" is missing")]
    [InlineData("{\"data\":\"AQID\",\"effect_index\":\"ChQeKA==\",\"interval\":1,\"led_num\":1}", "\"total_frame\" is missing")]
    public void ParseEffect_NamesWhatIsWrongWithAMalformedDocument(string json, string reason)
        => Assert.Contains(reason, Assert.Throws<FormatException>(() => LConnectWirelessConfiguration.ParseEffect(json)).Message);

    [Fact]
    public void ParseEffect_RejectsBadBase64AndAnOversizedEffect() {
        Assert.Throws<FormatException>(() => LConnectWirelessConfiguration.ParseEffect(
            "{\"data\":\"***\",\"effect_index\":\"ChQeKA==\",\"total_frame\":1,\"interval\":1,\"led_num\":1}"));
        // The stream counts its chunks, header included, in one byte: 254 chunks of 220 bytes at most.
        string oversized = "{\"data\":\"" + Convert.ToBase64String(new byte[55881])
            + "\",\"effect_index\":\"ChQeKA==\",\"total_frame\":1,\"interval\":1,\"led_num\":1}";
        Assert.Contains("55881 bytes", Assert.Throws<FormatException>(() => LConnectWirelessConfiguration.ParseEffect(oversized)).Message);
        string largest = "{\"data\":\"" + Convert.ToBase64String(new byte[55880])
            + "\",\"effect_index\":\"ChQeKA==\",\"total_frame\":1,\"interval\":1,\"led_num\":1}";
        Assert.Equal(55880, LConnectWirelessConfiguration.ParseEffect(largest).Data.Length);
    }

    // RfDevice.rgbEffect: slv3\config\<address without colons>.effect.
    [Fact]
    public void FindEffect_ReadsTheDevicesFileOrReturnsNull() {
        File.WriteAllText(Path.Combine(_wireless, "a0000000000a.effect"), SavedEffect);
        LConnectWirelessConfiguration configuration = Configuration();

        Assert.NotNull(configuration.FindEffect("a0000000000a"));
        Assert.Null(configuration.FindEffect("b0000000000b"));
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void FindEffect_IsAlwaysNullWhenLightingIsNotDriven() {
        File.WriteAllText(Path.Combine(_wireless, "a0000000000a.effect"), SavedEffect);

        Assert.Null(Configuration(readsEffects: false).FindEffect("a0000000000a"));
    }

    [Fact]
    public void FindEffect_ACorruptFileIsLoggedAndCostsOnlyTheLook() {
        string path = Path.Combine(_wireless, "a0000000000a.effect");
        File.WriteAllText(path, "{\"data\":");

        Assert.Null(Configuration().FindEffect("a0000000000a"));
        Assert.Contains(_log.Messages, m => m.StartsWith("wireless: saved lighting effect for a0000000000a unusable, ignored (" + path + "): FormatException: ", StringComparison.Ordinal));
    }

    // L-Connect rewrites the file in place (StreamWriter, append: false), so it can be held open.
    [Fact]
    public void FindEffect_ALockedFileIsLoggedAndCostsOnlyTheLook() {
        string path = Path.Combine(_wireless, "a0000000000a.effect");
        File.WriteAllText(path, SavedEffect);
        LConnectWirelessConfiguration configuration = Configuration();

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            Assert.Null(configuration.FindEffect("a0000000000a"));
        }

        Assert.Contains(_log.Messages, m => m.Contains("saved lighting effect for a0000000000a unusable") && m.Contains("IOException"));
    }

    // ConfigFile.LoadText (L-Connect 2.2.1): a main file that is empty, blank, zeros, holds a NUL or
    // does not parse is set aside and its .bak mirror read instead; the plugin reads the mirror and
    // says so, and moves nothing.
    [Theory]
    [InlineData("")]
    [InlineData("  \r\n")]
    [InlineData("\0\0\0\0")]
    [InlineData("{\"data\":\0}")]
    [InlineData("{\"data\":")]
    public void FindEffect_ADamagedFile_IsReadFromItsMirror_AndSaidSo(string damaged) {
        string path = Path.Combine(_wireless, "a0000000000a.effect");
        File.WriteAllText(path, damaged);
        File.WriteAllText(path + ".bak", SavedEffect);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Configuration().FindEffect("a0000000000a")!.Data);
        string said = Assert.Single(_log.Messages);
        Assert.StartsWith("wireless: saved lighting effect for a0000000000a unusable (" + path + "): ", said, StringComparison.Ordinal);
        Assert.EndsWith("; read from its mirror " + path + ".bak instead, as L-Connect does", said, StringComparison.Ordinal);
        Assert.Equal(damaged, File.ReadAllText(path));
    }

    // A missing main file is nothing saved, whatever mirror is beside it, as ConfigFile.LoadBytes
    // returns before it looks at the mirror.
    [Fact]
    public void FindEffect_AMissingFile_IsNothingSaved_WhateverItsMirror() {
        File.WriteAllText(Path.Combine(_wireless, "a0000000000a.effect.bak"), SavedEffect);

        Assert.Null(Configuration().FindEffect("a0000000000a"));
        Assert.Empty(_log.Messages);
    }

    // An empty or blank file with no mirror is nothing saved, as v1.1.47 read it, and is not said at
    // every build: L-Connect sets it aside and finds no mirror either.
    [Theory]
    [InlineData("")]
    [InlineData("  \r\n")]
    public void FindEffect_AnEmptyFileWithNoMirror_IsNothingSaved_AndNotSaid(string blank) {
        File.WriteAllText(Path.Combine(_wireless, "a0000000000a.effect"), blank);

        Assert.Null(Configuration().FindEffect("a0000000000a"));
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void FindEffect_AFileAndItsMirrorBothDamaged_AreBothLogged_AndCostOnlyTheLook() {
        string path = Path.Combine(_wireless, "a0000000000a.effect");
        File.WriteAllText(path, string.Empty);
        File.WriteAllText(path + ".bak", "{\"data\":");

        Assert.Null(Configuration().FindEffect("a0000000000a"));
        Assert.Contains(_log.Messages, m => m.StartsWith("wireless: saved lighting effect for a0000000000a unusable, ignored (" + path + "): InvalidDataException: ", StringComparison.Ordinal));
        Assert.Contains(_log.Messages, m => m.StartsWith("wireless: saved lighting effect for a0000000000a unusable, ignored (" + path + ".bak): FormatException: ", StringComparison.Ordinal));
    }

    [Fact]
    public void FindLockedDevices_ADamagedList_IsReadFromItsMirror() {
        string path = Path.Combine(_wireless, "savedDevices.config");
        File.WriteAllBytes(path, new byte[64]);
        File.WriteAllText(path + ".bak", "[" + LockedEntry("oAAAAAAB", MasterBase64) + "]");

        Assert.Single(Configuration().FindLockedDevices("aabbccddeeff")!);
        Assert.Contains(_log.Messages, m => m.StartsWith("wireless: saved locked device list unusable (" + path + "): InvalidDataException: ", StringComparison.Ordinal));
    }

    [Fact]
    public void FindChannel_ReadsThisMastersFile() {
        File.WriteAllText(Path.Combine(_wireless, "112233445566.config"), "21");

        Assert.Equal(21, Configuration().FindChannel("112233445566"));
        Assert.Null(Configuration().FindChannel("aabbccddeeff"));
    }

    // RFController.GetChannel catches, logs and returns 0 for a file Convert.ToByte cannot read.
    [Fact]
    public void FindChannel_ABadFileIsLoggedAndTheDefaultStands() {
        string path = Path.Combine(_wireless, "112233445566.config");
        File.WriteAllText(path, "999");

        Assert.Null(Configuration().FindChannel("112233445566"));
        Assert.Contains(_log.Messages, m => m.StartsWith("wireless: saved channel for master 112233445566 unusable, ignored (" + path + "): OverflowException: ", StringComparison.Ordinal));
    }

    [Fact]
    public void ParsePumpSettings_ReadsEveryScreenSettingAndKeysItWithoutSeparators() {
        var problems = new List<string>();

        IReadOnlyDictionary<string, WirelessAioPresentation> presentations = LConnectWirelessConfiguration.ParsePumpSettings(
            "{\"DeviceID\":\"LWireless-Controller\",\"Type\":\"Pump\",\"Data\":{\"AA:BB:CC:DD:EE:FF\":" + FullBlock + "}}", problems);

        WirelessAioPresentation presentation = Assert.Contains("aabbccddeeff", presentations);
        Assert.Empty(problems);
        Assert.Equal(4, presentation.RefreshInterval);
        Assert.False(presentation.PumpTemperatureShown);
        Assert.Equal(1800, presentation.FanSpeed);
        Assert.True(presentation.FanSpeedShown);
        Assert.Equal(55, presentation.Brightness);
        Assert.Equal(6, presentation.ThemeIndex);
        Assert.Equal(2, presentation.Rotation);
        Assert.Equal(255, presentation.Title.Alpha);
        Assert.Equal(1, presentation.Title.Red);
        Assert.Equal(2, presentation.Title.Green);
        Assert.Equal(3, presentation.Title.Blue);
        Assert.Equal(5, presentation.Value.Green);
        Assert.Equal(9, presentation.Unit.Blue);
    }

    // System.Text.Json leaves a missing WirelessTemplateIndex at 0.
    [Fact]
    public void ParsePumpSettings_AMissingThemeIsThemeZero() {
        string block = FullBlock.Replace("\"WirelessTemplateIndex\":6,", string.Empty);

        WirelessAioPresentation presentation = Assert.Contains(
            "aabbccddeeff", LConnectWirelessConfiguration.ParsePumpSettings("{\"Data\":{\"aabbccddeeff\":" + block + "}}", new List<string>()));

        Assert.Equal(0, presentation.ThemeIndex);
    }

    // A screen in advance mode plays streamed content; L-Connect never applies the wireless theme
    // to it, so its theme goes out as 0 while every other setting is kept.
    [Theory]
    [InlineData("true", 0)]
    [InlineData("false", 6)]
    public void ParsePumpSettings_AScreenInAdvanceMode_HasNoTheme(string advanceMode, int theme) {
        string block = FullBlock.Replace("{\"WirelessTemplateIndex\":6,", "{\"IsAdvanceMode\":" + advanceMode + ",\"WirelessTemplateIndex\":6,");

        WirelessAioPresentation presentation = Assert.Contains(
            "aabbccddeeff", LConnectWirelessConfiguration.ParsePumpSettings("{\"Data\":{\"aabbccddeeff\":" + block + "}}", new List<string>()));

        Assert.Equal(theme, presentation.ThemeIndex);
        Assert.Equal(advanceMode == "true", presentation.AdvanceMode);
    }

    // One LWirelessPumpConfig with one member (or one colour component, "Colour.X") left out.
    private static string BlockWithout(string omit) {
        string Colour(string name, int a, int r, int g, int b) {
            var parts = new List<string>();
            foreach ((string component, int value) in new[] { ("A", a), ("R", r), ("G", g), ("B", b) }) {
                if (omit != name + "." + component) {
                    parts.Add("\"" + component + "\":" + value);
                }
            }

            return "{" + string.Join(",", parts) + "}";
        }

        var members = new List<(string, string)> {
            ("LoopInterval", "4"),
            ("PumpEnable", "false"),
            ("FanSpeed", "1800"),
            ("FanSpeedEnable", "true"),
            ("LcdBrightness", "55"),
            ("Rotation", "2"),
            ("StrColor", Colour("StrColor", 255, 1, 2, 3)),
            ("ValColor", Colour("ValColor", 254, 4, 5, 6)),
            ("UintColor", Colour("UintColor", 253, 7, 8, 9)),
        };
        members.RemoveAll(m => m.Item1 == omit);
        return "{\"WirelessTemplateIndex\":6,\"AioParams\":{" + string.Join(",", members.ConvertAll(m => "\"" + m.Item1 + "\":" + m.Item2)) + "}}";
    }

    // One incomplete block is left out and named; the others still load.
    [Theory]
    [InlineData("LoopInterval")]
    [InlineData("PumpEnable")]
    [InlineData("FanSpeed")]
    [InlineData("FanSpeedEnable")]
    [InlineData("LcdBrightness")]
    [InlineData("Rotation")]
    [InlineData("StrColor")]
    [InlineData("ValColor.R")]
    [InlineData("UintColor.G")]
    public void ParsePumpSettings_AnIncompleteBlockIsLeftOutAndNamed(string omit) {
        var problems = new List<string>();

        IReadOnlyDictionary<string, WirelessAioPresentation> presentations = LConnectWirelessConfiguration.ParsePumpSettings(
            "{\"Data\":{\"aabbccddeeff\":" + BlockWithout(omit) + ",\"112233445566\":" + FullBlock + "}}", problems);

        Assert.DoesNotContain("aabbccddeeff", presentations.Keys);
        Assert.Contains("112233445566", presentations.Keys);
        Assert.Equal("aabbccddeeff: \"" + omit + "\" is missing or of the wrong type.", Assert.Single(problems));
    }

    [Fact]
    public void ParsePumpSettings_ABlockWithoutAioParamsIsLeftOutAndNamed() {
        var problems = new List<string>();

        LConnectWirelessConfiguration.ParsePumpSettings("{\"Data\":{\"aabbccddeeff\":{\"RPMConfig\":{}}}}", problems);

        Assert.Equal("aabbccddeeff: \"AioParams\" is missing or of the wrong type.", Assert.Single(problems));
    }

    [Fact]
    public void BlockWithout_NothingIsTheFullBlock()
        => Assert.Equal(FullBlock.Replace(",\"ScA\":1.0", string.Empty), BlockWithout("none"));

    [Theory]
    [InlineData(256)]
    [InlineData(-1)]
    public void ParsePumpSettings_AColourComponentThatIsNotAByteIsNamed(int value) {
        var problems = new List<string>();

        LConnectWirelessConfiguration.ParsePumpSettings(
            "{\"Data\":{\"aabbccddeeff\":" + FullBlock.Replace("\"B\":9", "\"B\":" + value) + "}}", problems);

        Assert.Contains("\"UintColor.B\" is not a byte", Assert.Single(problems));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"Type\":\"Pump\"}")]
    public void ParsePumpSettings_ADocumentWithoutDataThrows(string json)
        => Assert.Throws<FormatException>(() => LConnectWirelessConfiguration.ParsePumpSettings(json, new List<string>()));

    [Fact]
    public void FindPumpPresentation_ReadsTheGzippedDocument() {
        WritePumpSettings("{\"Data\":{\"aa:bb:cc:dd:ee:ff\":" + FullBlock + "}}");
        LConnectWirelessConfiguration configuration = Configuration();

        Assert.Equal(55, configuration.FindPumpPresentation("aabbccddeeff")!.Brightness);
        Assert.Null(configuration.FindPumpPresentation("000000000000"));
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void FindPumpPresentation_IsNullWhenLConnectSavedNothing()
        => Assert.Null(Configuration().FindPumpPresentation("aabbccddeeff"));

    [Fact]
    public void AnIncompleteBlock_IsLoggedAndThatBlockKeepsTheDefaultScreen() {
        WritePumpSettings("{\"Data\":{\"aabbccddeeff\":{\"RPMConfig\":{}}}}");

        Assert.Null(Configuration().FindPumpPresentation("aabbccddeeff"));
        Assert.Contains(
            "wireless: saved screen settings for aabbccddeeff: \"AioParams\" is missing or of the wrong type.; that water block keeps L-Connect's default screen",
            _log.Messages);
    }

    // The service's loadSettings catches and logs a settings file it cannot load.
    [Fact]
    public void ACorruptGzip_IsLoggedAndCostsOnlyTheScreens() {
        File.WriteAllBytes(_pumpFile, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });

        LConnectWirelessConfiguration configuration = Configuration();

        Assert.Null(configuration.FindPumpPresentation("aabbccddeeff"));
        Assert.Contains(_log.Messages, m => m.StartsWith("wireless: saved pump settings unusable, ignored (" + _pumpFile + "): InvalidDataException: ", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOversizedDocument_IsLoggedAndCostsOnlyTheScreens() {
        WriteGzip(new byte[LConnectFile.MaxDecompressedBytes + 1]);

        Assert.Null(Configuration().FindPumpPresentation("aabbccddeeff"));
        Assert.Contains(_log.Messages, m => m.Contains("saved pump settings unusable") && m.Contains("FormatException"));
    }

    [Fact]
    public void ALockedDocument_IsLoggedAndCostsOnlyTheScreens() {
        WritePumpSettings("{\"Data\":{}}");

        using (new FileStream(_pumpFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            Assert.Null(Configuration().FindPumpPresentation("aabbccddeeff"));
        }

        Assert.Contains(_log.Messages, m => m.Contains("saved pump settings unusable") && m.Contains("IOException"));
    }

    [Fact]
    public void ADocumentThatIsNotJson_IsLoggedAndCostsOnlyTheScreens() {
        WritePumpSettings("{{{");

        Assert.Null(Configuration().FindPumpPresentation("aabbccddeeff"));
        Assert.Contains(_log.Messages, m => m.Contains("saved pump settings unusable") && m.Contains("FormatException"));
    }

    [Fact]
    public void IsSettingsFault_IsEveryWayAFileCanBeUnusableAndNothingElse() {
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new IOException()));
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new FileNotFoundException()));
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new UnauthorizedAccessException()));
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new SecurityException()));
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new InvalidDataException()));
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new ArgumentException()));
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new NotSupportedException()));
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new FormatException()));
        Assert.True(LConnectWirelessConfiguration.IsSettingsFault(new OverflowException()));
        Assert.False(LConnectWirelessConfiguration.IsSettingsFault(new InvalidOperationException()));
        Assert.False(LConnectWirelessConfiguration.IsSettingsFault(new KeyNotFoundException()));
    }

    [Theory]
    [InlineData("AA:BB:CC:DD:EE:FF", "aabbccddeeff")]
    [InlineData("aa-bb-cc-dd-ee-ff", "aabbccddeeff")]
    [InlineData("aabbccddeeff", "aabbccddeeff")]
    public void NormaliseAddress_StripsSeparatorsAndCase(string address, string expected)
        => Assert.Equal(expected, LConnectWirelessConfiguration.NormaliseAddress(address));

    [Fact]
    public void NullArgumentsThrow() {
        LConnectWirelessConfiguration configuration = Configuration();
        Assert.Throws<ArgumentNullException>(() => new LConnectWirelessConfiguration(null!, _device, _pumpFile, _screenFile, true, _log));
        Assert.Throws<ArgumentNullException>(() => new LConnectWirelessConfiguration(_wireless, null!, _pumpFile, _screenFile, true, _log));
        Assert.Throws<ArgumentNullException>(() => new LConnectWirelessConfiguration(_wireless, _device, null!, _screenFile, true, _log));
        Assert.Throws<ArgumentNullException>(() => new LConnectWirelessConfiguration(_wireless, _device, _pumpFile, null!, true, _log));
        Assert.Throws<ArgumentNullException>(() => new LConnectWirelessConfiguration(_wireless, _device, _pumpFile, _screenFile, true, null!));
        Assert.Throws<ArgumentNullException>(() => configuration.FindMotherboardArgbSync(null!));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParseMotherboardArgbSync(null!));
        Assert.Throws<ArgumentNullException>(() => configuration.FindChannel(null!));
        Assert.Throws<ArgumentNullException>(() => configuration.FindEffect(null!));
        Assert.Throws<ArgumentNullException>(() => configuration.FindPumpPresentation(null!));
        Assert.Throws<ArgumentNullException>(() => configuration.FindFanScreenPresentation(null!));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParseFanScreenSettings(null!, new List<string>()));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParseFanScreenSettings("{}", null!));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParseEffect(null!));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParsePumpSettings(null!, new List<string>()));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParsePumpSettings("{}", null!));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.NormaliseAddress(null!));
    }

    // ---------- the locked device list (savedDevices.config) ----------

    // One RfDevice as System.Text.Json writes it: byte arrays as base64, the rest as numbers, and
    // the fields the plugin does not read.
    private static string LockedEntry(string mac, string master, int devType = 0, int fanNum = 2, string masterText = "aa:bb:cc:dd:ee:ff")
        => "{\"changingEffect\":false,\"MacStr\":\"x\",\"MasterMacStr\":\"" + masterText + "\",\"_target_rx_type\":4,\"_rx_type\":3,"
            + "\"bind_to_master\":true,\"mac_addr\":\"" + mac + "\",\"master_mac_addr\":\"" + master + "\",\"channel\":8,"
            + "\"dev_type\":" + devType + ",\"fan_num\":" + fanNum + ",\"effect_index\":\"AAAAAA==\",\"fans_type\":\"JCQAAA==\","
            + "\"fans_pwm\":\"MjIyMg==\",\"target_fans_pwm\":\"ZGRkZA==\",\"visual\":false}";

    // 0xAABBCCDDEEFF and 0xA00000000001 / 0xA00000000002 in base64.
    private const string MasterBase64 = "qrvM3e7/";

    private static IReadOnlyList<WirelessLockedDevice>? Locked(string json, string masterMacText = "aabbccddeeff")
        => LConnectWirelessConfiguration.ParseLockedDevices(json, masterMacText, new List<string>());

    [Fact]
    public void ParseLockedDevices_ReadsTheList_InItsOrder() {
        string json = "[" + LockedEntry("oAAAAAAC", MasterBase64) + "," + LockedEntry("oAAAAAAB", MasterBase64, devType: 10, fanNum: 1) + "]";

        IReadOnlyList<WirelessLockedDevice> locked = Locked(json)!;

        Assert.Equal(new[] { "a00000000002", "a00000000001" }, locked.Select(d => d.Record.MacText));
        WirelessLockedDevice first = locked[0];
        Assert.Equal(3, first.Record.ReceiverType);
        Assert.Equal(4, first.TargetReceiverType);
        Assert.Equal(8, first.Record.Channel);
        Assert.Equal(2, first.Record.FanCount);
        Assert.Equal(new byte[] { 36, 36, 0, 0 }, first.Record.FanTypes);
        Assert.Equal(new byte[] { 50, 50, 50, 50 }, first.Record.Pwm);
        Assert.Equal(new byte[] { 100, 100, 100, 100 }, first.TargetPwm);
        Assert.True(first.Record.IsBoundTo(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }));
        Assert.Equal(10, locked[1].Record.DeviceType);
    }

    // RFController.LockDevice writes with ReferenceHandler.Preserve: the root is an object whose
    // $values is the list, and every object carries an $id; byte arrays stay base64.
    [Fact]
    public void ParseLockedDevices_ReadsTheReferencePreservingShape() {
        string json = "{\"$id\":\"1\",\"$values\":[" + LockedEntry("oAAAAAAC", MasterBase64).Replace("{\"changingEffect\"", "{\"$id\":\"2\",\"changingEffect\"")
            + "," + LockedEntry("oAAAAAAB", MasterBase64).Replace("{\"changingEffect\"", "{\"$id\":\"3\",\"isINFRightAttach\":true,\"changingEffect\"") + "]}";

        IReadOnlyList<WirelessLockedDevice> locked = Locked(json)!;

        Assert.Equal(new[] { "a00000000002", "a00000000001" }, locked.Select(d => d.Record.MacText));
        Assert.Equal(4, locked[0].TargetReceiverType);
        Assert.False(locked[0].Record.RightAttached);
        Assert.True(locked[1].Record.RightAttached);
    }

    // A 1.36 MB list of 5,000 entries, the first saved in sync mode, locked the table to 5,000
    // devices for as long as they went unheard. L-Connect binds at most twelve to a master.
    [Fact]
    public void ParseLockedDevices_AListLongerThanAnyLConnectWrites_IsNoLock() {
        string entry = LockedEntry("oAAAAAAB", MasterBase64);
        string atTheCap = "[" + string.Join(",", Enumerable.Repeat(entry, LConnectWirelessConfiguration.MaximumLockedDevices)) + "]";
        string overTheCap = "[" + string.Join(",", Enumerable.Repeat(entry, LConnectWirelessConfiguration.MaximumLockedDevices + 1)) + "]";

        Assert.Equal(LConnectWirelessConfiguration.MaximumLockedDevices, Locked(atTheCap)!.Count);
        Assert.Equal(
            "The locked list holds 65 devices; L-Connect binds at most twelve to a master, and a list of more than 64 is not one it wrote.",
            Assert.Throws<FormatException>(() => Locked(overTheCap)).Message);
    }

    [Fact]
    public void FindLockedDevices_AListLongerThanAnyLConnectWrites_IsLoggedOnce_AndIsNoLock() {
        File.WriteAllText(
            Path.Combine(_wireless, "savedDevices.config"),
            "[" + string.Join(",", Enumerable.Repeat(LockedEntry("oAAAAAAB", MasterBase64), 100)) + "]");

        Assert.Null(Configuration().FindLockedDevices("aabbccddeeff"));
        Assert.Contains("FormatException: The locked list holds 100 devices", Assert.Single(_log.Messages), StringComparison.Ordinal);
    }

    // A member name is the file's to choose. With a line break in it, it once wrote a complete,
    // correctly timestamped forged line into plugin.log; it is now shown escaped and cut short.
    [Fact]
    public void Shown_EscapesControlCharacters_AndCutsALongName() {
        Assert.Equal("aa:bb:cc:dd:ee:ff", LConnectWirelessConfiguration.Shown("aa:bb:cc:dd:ee:ff"));
        Assert.Equal("aa\\u000d\\u000a2026", LConnectWirelessConfiguration.Shown("aa\r\n2026"));
        Assert.Equal(new string('x', 64) + "...", LConnectWirelessConfiguration.Shown(new string('x', 65)));
        Assert.Equal(new string('x', 64), LConnectWirelessConfiguration.Shown(new string('x', 64)));
    }

    [Fact]
    public void PumpSettings_AMemberName_CannotForgeALogLine() {
        const string forged = "2026-12-12 03:00:00.000  FORGED: lighting applied for 1234abcd (9 writes)";
        string folder = Path.Combine(_root, "log");
        var log = new FanControl.LianLi.Logging.FileLogger(folder);
        WritePumpSettings("{\"Data\":{\"aa\\r\\n" + forged + "\\r\\nzz\":{}}}");

        _ = new LConnectWirelessConfiguration(_wireless, _device, _pumpFile, _screenFile, readsEffects: true, log);

        string[] lines = File.ReadAllLines(log.FilePath);
        Assert.DoesNotContain(forged, lines);
        Assert.Contains("wireless: saved screen settings for aa\\u000d\\u000a2026-12-12 03:00:00.000  FORGED: lighting applied for 1234ab...: ", Assert.Single(lines), StringComparison.Ordinal);
    }

    [Fact]
    public void ChannelFile_ItsText_CannotForgeALogLine_NorFillTheLog() {
        const string forged = "2026-12-12 03:00:00.000  FORGED: lighting applied for 1234abcd (9 writes)";
        var log = new FanControl.LianLi.Logging.FileLogger(Path.Combine(_root, "log"));
        var configuration = new LConnectWirelessConfiguration(_wireless, _device, _pumpFile, _screenFile, readsEffects: true, log);
        File.WriteAllText(Path.Combine(_wireless, "aabbccddeeff.config"), "x\r\n" + forged + "\r\nSECRET-" + new string('A', 900 * 1024));

        Assert.Null(configuration.FindChannel("aabbccddeeff"));

        string text = File.ReadAllText(log.FilePath);
        Assert.DoesNotContain(forged, File.ReadAllLines(log.FilePath));
        Assert.DoesNotContain("SECRET-", text, StringComparison.Ordinal);
        Assert.True(text.Length < 1024, "one read of a channel file grew the log by " + text.Length + " characters");
    }

    // A document is read at every build, and a hostile one can hold thousands of malformed devices:
    // the first sixteen get a line each, and the rest one line between them.
    [Fact]
    public void ManyUnusableBlocks_AreLoggedSixteenInFull_AndTheRestCounted() {
        IEnumerable<string> blocks = Enumerable.Range(0, 40).Select(i => "\"a0:00:00:00:00:" + i.ToString("x2", System.Globalization.CultureInfo.InvariantCulture) + "\":{}");
        WritePumpSettings("{\"Data\":{" + string.Join(",", blocks) + "}}");
        WriteScreenSettings("{\"Data\":{" + string.Join(",", blocks.Select(b => b.Replace("{}", "{\"TemplateParams\":{\"Theme1\":300}}"))) + "}}");

        _ = Configuration();

        Assert.Equal(16, _log.Messages.Count(m => m.EndsWith("; that water block keeps L-Connect's default screen", StringComparison.Ordinal)));
        Assert.Equal(16, _log.Messages.Count(m => m.EndsWith("; that group's screens get L-Connect's default entry", StringComparison.Ordinal)));
        Assert.Equal(2, _log.Messages.Count(m => m == "wireless: 24 more devices' saved screen settings were unusable and left out, without a line each"));
    }

    [Theory]
    [InlineData("{\"$id\":\"1\",\"$values\":{}}", "\"$values\" is not a list")]
    [InlineData("{\"$id\":\"1\"}", "is not a list")]
    public void ParseLockedDevices_AnObjectRootWithoutAList_Throws(string json, string reason)
        => Assert.Contains(reason, Assert.Throws<FormatException>(() => Locked(json)).Message);

    // CheckLockAndInitData: nothing, an empty list, or a list saved for another master is no lock.
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("[]")]
    [InlineData("{\"$id\":\"1\",\"$values\":[]}")]
    public void ParseLockedDevices_NothingSaved_IsNoLock(string json)
        => Assert.Null(Locked(json));

    [Fact]
    public void ParseLockedDevices_AnotherMastersList_IsNoLock()
        => Assert.Null(Locked("[" + LockedEntry("oAAAAAAB", MasterBase64, masterText: "11:22:33:44:55:66") + "]"));

    // L-Connect 2.2.1's CheckLockAndInitData also takes a list whose first device was saved in sync
    // mode (IsSync, serialised since 2.2.1 beside _rx_type, which can then be 0xF0), whatever master
    // it names.
    [Fact]
    public void ParseLockedDevices_AListWhoseFirstDeviceWasInSyncMode_IsALock_WhateverItsMaster() {
        string synced = LockedEntry("oAAAAAAB", MasterBase64, masterText: "11:22:33:44:55:66")
            .Replace("\"_rx_type\":3,", "\"_rx_type\":240,\"IsSync\":true,");

        IReadOnlyList<WirelessLockedDevice> locked = Locked("[" + synced + "," + LockedEntry("oAAAAAAC", MasterBase64) + "]")!;
        Assert.Equal(0xF0, locked[0].Record.ReceiverType);
        Assert.True(locked[0].IsSync);
        Assert.False(locked[1].IsSync);
        Assert.Null(Locked("[" + synced.Replace("\"IsSync\":true", "\"IsSync\":false") + "]"));
    }

    // fan_num is a byte, saved as RefreshList left it, and the FanNum getter takes ten off a value of
    // ten or more; L-Connect keeps any byte, so the list is kept, and the count is clamped to the
    // four slots a record carries, as the list read clamps it.
    [Theory]
    [InlineData(4, 4)]
    [InlineData(5, 4)]
    [InlineData(9, 4)]
    [InlineData(10, 0)]
    [InlineData(12, 2)]
    [InlineData(15, 4)]
    [InlineData(255, 4)]
    public void ParseLockedDevices_AnyFanNumByte_KeepsTheList_WithTheCountClamped(int fanNum, int fanCount)
        => Assert.Equal(fanCount, Assert.Single(Locked("[" + LockedEntry("oAAAAAAB", MasterBase64, fanNum: fanNum) + "]")!).Record.FanCount);

    // CheckLockAndInitData drops a device whose mac_addr or master_mac_addr is missing or not six
    // bytes, and is no lock once none is left; it gives one saved without four target speeds 100
    // in each.
    [Fact]
    public void ParseLockedDevices_LeavesOutADeviceWithABadAddress_AndRepairsMissingTargetSpeeds() {
        var problems = new List<string>();
        string noAddress = LockedEntry("oAAAAAAC", MasterBase64).Replace("\"mac_addr\":\"oAAAAAAC\",", string.Empty);
        string shortMaster = LockedEntry("oAAAAAAD", "qrvM3e4=");
        string noTargets = LockedEntry("oAAAAAAB", MasterBase64).Replace(",\"target_fans_pwm\":\"ZGRkZA==\"", string.Empty);
        string shortTargets = LockedEntry("oAAAAAAE", MasterBase64).Replace("\"target_fans_pwm\":\"ZGRkZA==\"", "\"target_fans_pwm\":\"MjI=\"");
        string savedTargets = LockedEntry("oAAAAAAF", MasterBase64).Replace("\"target_fans_pwm\":\"ZGRkZA==\"", "\"target_fans_pwm\":\"MjIyMg==\"");

        IReadOnlyList<WirelessLockedDevice> locked = LConnectWirelessConfiguration.ParseLockedDevices(
            "[" + noAddress + "," + shortMaster + "," + noTargets + "," + shortTargets + "," + savedTargets + ",null]", "aabbccddeeff", problems)!;

        Assert.Equal(new[] { "a00000000001", "a00000000004", "a00000000005" }, locked.Select(d => d.Record.MacText));
        Assert.Equal(new byte[] { 100, 100, 100, 100 }, locked[0].TargetPwm);
        Assert.Equal(new byte[] { 100, 100, 100, 100 }, locked[1].TargetPwm);
        Assert.Equal(new byte[] { 50, 50, 50, 50 }, locked[2].TargetPwm);
        Assert.Equal(
            new[] { "device 0: \"mac_addr\" is missing", "device 1: \"master_mac_addr\" is not 6 bytes", "device 5: \"mac_addr\" is missing" },
            problems);
        Assert.Null(Locked("[" + noAddress + "]"));
    }

    [Fact]
    public void FindLockedDevices_LogsEachDeviceLeftOut() {
        File.WriteAllText(
            Path.Combine(_wireless, "savedDevices.config"),
            "[" + LockedEntry("oAAAAAAB", MasterBase64) + "," + LockedEntry("oAAAAA==", MasterBase64) + "]");

        Assert.Single(Configuration().FindLockedDevices("aabbccddeeff")!);
        Assert.Contains(
            "wireless: locked device list: device 1: \"mac_addr\" is not 6 bytes; that device is left out of the list, as L-Connect leaves it out",
            _log.Messages);
    }

    // A device with good addresses but a member that is not what L-Connect writes fails the whole
    // list, as it fails L-Connect's deserialiser; so does an address that is not base64.
    [Theory]
    [InlineData("{}")]
    [InlineData("[{\"mac_addr\":\"oAAAAAAB\",\"master_mac_addr\":\"qrvM3e7/\"}]")]
    [InlineData("[{\"mac_addr\":\"oAAAAAAB\",\"master_mac_addr\":\"qrvM3e7/\",\"fan_num\":256}]")]
    [InlineData("[{\"mac_addr\":\"oAAAAAAB\",\"master_mac_addr\":\"qrvM3e7/\",\"fan_num\":-1}]")]
    [InlineData("[{\"mac_addr\":\"***\"}]")]
    public void ParseLockedDevices_ThatIsNotWhatLConnectWrites_Throws(string json)
        => Assert.Throws<FormatException>(() => Locked(json));

    [Fact]
    public void ParseLockedDevices_AByteOutOfRange_OrAFirstEntryWithNoMaster_Throws() {
        string badChannel = LockedEntry("oAAAAAAB", MasterBase64).Replace("\"channel\":8", "\"channel\":300");
        string negativeChannel = LockedEntry("oAAAAAAB", MasterBase64).Replace("\"channel\":8", "\"channel\":-1");
        Assert.Throws<FormatException>(() => Locked("[" + negativeChannel + "]"));
        string noMaster = LockedEntry("oAAAAAAB", MasterBase64).Replace("\"MasterMacStr\":\"aa:bb:cc:dd:ee:ff\",", string.Empty);

        Assert.Throws<FormatException>(() => Locked("[" + badChannel + "]"));
        Assert.Throws<FormatException>(() => Locked("[" + noMaster + "]"));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParseLockedDevices(null!, "aabbccddeeff", new List<string>()));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParseLockedDevices("[]", null!, new List<string>()));
        Assert.Throws<ArgumentNullException>(() => LConnectWirelessConfiguration.ParseLockedDevices("[]", "aabbccddeeff", null!));
    }

    // ---------- the LCD FLEX fan screen settings (the WirelessLCD document) ----------

    // One LWirelessLCDConfig as DeviceSettingManager saves it, with a per-fan setting saved under the
    // template key "index:theme" and one under the fan index alone.
    private const string ScreenConfig = "{\"MacStr\":\"AA:BB:CC:DD:EE:FF\",\"IsAdvanceMode\":false,\"DevType\":51,"
        + "\"TemplateParams\":{\"Theme1\":5,\"Theme2\":6,\"Theme3\":7,\"Theme4\":8,\"DataType1\":1,\"DataType2\":2,\"DataType3\":3,\"DataType4\":4,"
        + "\"CpuTemp\":0,\"CpuUse\":0,\"GpuTemp\":0,\"GpuUse\":0,\"Fps\":0,\"Brightness\":80,\"Rotation\":1},"
        + "\"FanSettings\":{\"1\":{\"MacStr\":\"x\",\"RxType\":3,\"FanIndex\":1,\"FanDirection\":4,\"FanThemeIndex\":6,\"FanDataSourceIndex\":12,\"FanBrightness\":80,\"GraphColor1\":4294901760},"
        + "\"2\":{\"FanIndex\":2,\"FanThemeIndex\":9,\"FanDataSourceIndex\":13}},"
        + "\"TemplateFanSettings\":{\"0:5\":{\"FanIndex\":0,\"FanThemeIndex\":5,\"FanDataSourceIndex\":11},\"0:9\":{\"FanIndex\":0,\"FanThemeIndex\":9,\"FanDataSourceIndex\":19}}}";

    // applyWirelessLCDMode: theme n = TemplateParams.Theme(n+1); the data source is the setting
    // saved for that fan under that theme (TemplateFanSettings["n:theme"], else FanSettings["n"]
    // when its theme matches), else DataType(n+1); brightness and rotation are the template's.
    [Fact]
    public void ParseFanScreenSettings_ReadsEveryFansThemeAndSource_TheBrightnessAndTheDirection() {
        var problems = new List<string>();

        IReadOnlyDictionary<string, WirelessFanScreenPresentation> screens = LConnectWirelessConfiguration.ParseFanScreenSettings(
            "{\"DeviceID\":\"LWireless-Controller\",\"Type\":\"WirelessLCD\",\"Data\":{\"AA:BB:CC:DD:EE:FF\":" + ScreenConfig + "}}", problems);

        WirelessFanScreenPresentation presentation = Assert.Contains("aabbccddeeff", screens);
        Assert.Empty(problems);
        Assert.Equal(new byte[] { 5, 6, 7, 8 }, Enumerable.Range(0, 4).Select(presentation.ThemeOf));

        // Fan 0's source by template key, 1's by fan, 2's saved under another theme, 3's not saved.
        Assert.Equal(new byte[] { 11, 12, 3, 4 }, Enumerable.Range(0, 4).Select(presentation.DataSourceOf));
        Assert.Equal(80, presentation.Brightness);
        Assert.Equal(4, presentation.Direction); // rotation 1
        Assert.False(presentation.AdvanceMode);

        // The colours come from the same saved setting (WirelessFanInfoDto's packed uints, 0 when
        // absent), or from L-Connect's own table for a fan with none saved.
        Assert.Equal(new uint[] { 0, 0, 0, 0, 0, 0 }, presentation.ColoursOf(0).Colours); // saved under the template key, without colours
        Assert.Equal(new uint[] { 4294901760, 0, 0, 0, 0, 0 }, presentation.ColoursOf(1).Colours); // theme 6 uses four: its saved graph colour and three unsaved
        Assert.Equal(WirelessThemeColours.ForTheme(7).Colours, presentation.ColoursOf(2).Colours);
        Assert.Equal(WirelessThemeColours.ForTheme(8).Colours, presentation.ColoursOf(3).Colours);
    }

    // IsAdvanceMode: the group's screens play PC-streamed content, and L-Connect neither applies
    // its template nor switches the screens onto their themes (applyConfiguredWirelessLCDModes).
    [Fact]
    public void ParseFanScreenSettings_ReadsAdvanceMode() {
        IReadOnlyDictionary<string, WirelessFanScreenPresentation> screens = LConnectWirelessConfiguration.ParseFanScreenSettings(
            "{\"Data\":{\"aabbccddeeff\":" + ScreenConfig.Replace("\"IsAdvanceMode\":false", "\"IsAdvanceMode\":true") + "}}", new List<string>());

        Assert.True(screens["aabbccddeeff"].AdvanceMode);
    }

    // MainService.handleSetMotherboardARGBSyncRequest saves a wireless device's switch as
    // DeviceSetting<bool> { DeviceID = "aa:bb:cc:dd:ee:ff", Type = "MotherboardARGBSync", Data = true }
    // under device\md5(deviceid)\md5("motherboardargbsync").0; ResumeSuspend reads it back per bound device.
    [Theory]
    [InlineData("{\"DeviceID\":\"a0:00:00:00:00:0a\",\"Type\":\"MotherboardARGBSync\",\"Data\":true}", true)]
    [InlineData("{\"DeviceID\":\"a0:00:00:00:00:0a\",\"Type\":\"MotherboardARGBSync\",\"Data\":false}", false)]
    [InlineData("{\"DeviceID\":\"a0:00:00:00:00:0a\",\"Type\":\"MotherboardARGBSync\",\"Data\":1}", false)]
    [InlineData("{\"DeviceID\":\"a0:00:00:00:00:0a\",\"Type\":\"MotherboardARGBSync\"}", false)]
    [InlineData("{\"DeviceID\":\"a0:00:00:00:00:0a\",\"Type\":\"Pump\",\"Data\":true}", false)]
    [InlineData("{}", false)]
    public void FindMotherboardArgbSync_ReadsTheDevicesOwnDocument(string json, bool expected) {
        string path = LConnectLocations.WirelessDeviceSettingPath(_device, "a0000000000a", "MotherboardARGBSync");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteGzip(path, Encoding.UTF8.GetBytes(json));

        Assert.Equal(expected, Configuration().FindMotherboardArgbSync("a0000000000a"));
        Assert.Equal(expected, LConnectWirelessConfiguration.ParseMotherboardArgbSync(JsonValue.Parse(json)));
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void FindMotherboardArgbSync_IsFalseWhenNothingIsSaved_AndWhenLightingIsNotDriven() {
        Assert.False(Configuration().FindMotherboardArgbSync("a0000000000a"));

        string path = LConnectLocations.WirelessDeviceSettingPath(_device, "a0000000000a", "MotherboardARGBSync");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteGzip(path, Encoding.UTF8.GetBytes("{\"DeviceID\":\"a0:00:00:00:00:0a\",\"Type\":\"MotherboardARGBSync\",\"Data\":true}"));

        Assert.False(Configuration(readsEffects: false).FindMotherboardArgbSync("a0000000000a"));
        Assert.True(Configuration().FindMotherboardArgbSync("a0000000000a"));
    }

    [Fact]
    public void FindMotherboardArgbSync_ACorruptDocumentIsLoggedAndReadsAsOff() {
        string path = LConnectLocations.WirelessDeviceSettingPath(_device, "a0000000000a", "MotherboardARGBSync");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not gzip");

        Assert.False(Configuration().FindMotherboardArgbSync("a0000000000a"));
        Assert.Contains(_log.Messages, m => m.StartsWith("wireless: saved sync switch for a0000000000a unusable, ignored (" + path + "): ", StringComparison.Ordinal));
    }

    // addWirelessLCDConfigIfApplicable creates a config with a fresh TemplateParams (themes 0,
    // brightness 100 since L-Connect 2.2.1, rotation 3), which is what a document without one
    // reads as.
    [Fact]
    public void ParseFanScreenSettings_AConfigWithoutATemplate_IsAFreshOne() {
        WirelessFanScreenPresentation presentation = Assert.Contains(
            "aabbccddeeff",
            LConnectWirelessConfiguration.ParseFanScreenSettings("{\"Data\":{\"aabbccddeeff\":{\"MacStr\":\"x\"}}}", new List<string>()));

        Assert.Equal(new byte[4], Enumerable.Range(0, 4).Select(presentation.ThemeOf));
        Assert.Equal(new byte[4], Enumerable.Range(0, 4).Select(presentation.DataSourceOf));
        Assert.Equal(100, presentation.Brightness);
        Assert.Equal(2, presentation.Direction); // rotation 3
    }

    // L-Connect 2.2.1: migrateWirelessLCDBrightness turns a brightness of 0 the user never set
    // (IsBrightnessConfigured false or absent) into 100 on load; once configured, applyWirelessLCDMode
    // sends the saved value, 0 included. A template saved without a brightness has the default 100.
    [Theory]
    [InlineData("\"Brightness\":0,\"IsBrightnessConfigured\":true", 0)]
    [InlineData("\"Brightness\":0,\"IsBrightnessConfigured\":false", 100)]
    [InlineData("\"Brightness\":0", 100)]
    [InlineData("\"Brightness\":40", 40)]
    [InlineData("\"Brightness\":40,\"IsBrightnessConfigured\":true", 40)]
    [InlineData("\"Rotation\":3", 100)]
    public void ParseFanScreenSettings_ReadsTheBrightnessAsLConnect221Sends(string template, int expected) {
        WirelessFanScreenPresentation presentation = Assert.Contains(
            "aabbccddeeff",
            LConnectWirelessConfiguration.ParseFanScreenSettings("{\"Data\":{\"aabbccddeeff\":{\"TemplateParams\":{" + template + "}}}}", new List<string>()));

        Assert.Equal(expected, presentation.Brightness);
    }

    [Theory]
    [InlineData("\"Theme2\":6", "\"Theme2\":256", "\"Theme2\" is not a byte.")]
    [InlineData("\"Brightness\":80", "\"Brightness\":-1", "\"Brightness\" is not a byte.")]
    [InlineData("\"Brightness\":80", "\"Brightness\":80,\"IsBrightnessConfigured\":1", "\"IsBrightnessConfigured\" is missing or of the wrong type.")]
    [InlineData("\"Rotation\":1", "\"Rotation\":\"3\"", "\"Rotation\" is missing or of the wrong type.")]
    [InlineData("\"FanDataSourceIndex\":11", "\"FanDataSourceIndex\":300", "\"FanDataSourceIndex\" is not a byte.")]
    [InlineData("\"FanThemeIndex\":6,", "\"FanThemeIndex\":true,", "\"FanThemeIndex\" is missing or of the wrong type.")]
    [InlineData("\"GraphColor1\":4294901760", "\"GraphColor1\":4294967296", "\"GraphColor1\" is not an unsigned integer.")]
    [InlineData("\"GraphColor1\":4294901760", "\"GraphColor1\":-1", "\"GraphColor1\" is not an unsigned integer.")]
    [InlineData("\"GraphColor1\":4294901760", "\"GraphColor1\":1.5", "\"GraphColor1\" is not an unsigned integer.")]
    [InlineData("\"GraphColor1\":4294901760", "\"GraphColor1\":\"red\"", "\"GraphColor1\" is missing or of the wrong type.")]
    public void ParseFanScreenSettings_AMalformedConfig_IsLeftOutAndNamed(string member, string replacement, string reason) {
        var problems = new List<string>();

        IReadOnlyDictionary<string, WirelessFanScreenPresentation> screens = LConnectWirelessConfiguration.ParseFanScreenSettings(
            "{\"Data\":{\"aabbccddeeff\":" + ScreenConfig.Replace(member, replacement) + ",\"112233445566\":" + ScreenConfig + "}}", problems);

        Assert.DoesNotContain("aabbccddeeff", screens.Keys);
        Assert.Contains("112233445566", screens.Keys);
        Assert.Equal("aabbccddeeff: " + reason, Assert.Single(problems));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"Type\":\"WirelessLCD\"}")]
    public void ParseFanScreenSettings_ADocumentWithoutDataThrows(string json)
        => Assert.Throws<FormatException>(() => LConnectWirelessConfiguration.ParseFanScreenSettings(json, new List<string>()));

    [Fact]
    public void FindFanScreenPresentation_ReadsTheGzippedDocument() {
        WriteScreenSettings("{\"Data\":{\"aa:bb:cc:dd:ee:ff\":" + ScreenConfig + "}}");
        LConnectWirelessConfiguration configuration = Configuration();

        Assert.Equal(80, configuration.FindFanScreenPresentation("aabbccddeeff")!.Brightness);
        Assert.Null(configuration.FindFanScreenPresentation("000000000000"));
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void FindFanScreenPresentation_IsNullWhenLConnectSavedNothing()
        => Assert.Null(Configuration().FindFanScreenPresentation("aabbccddeeff"));

    [Fact]
    public void AMalformedScreenConfig_IsLoggedAndThatGroupGetsTheDefaultEntry() {
        WriteScreenSettings("{\"Data\":{\"aabbccddeeff\":{\"TemplateParams\":{\"Theme1\":-1}}}}");

        Assert.Null(Configuration().FindFanScreenPresentation("aabbccddeeff"));
        Assert.Contains(
            "wireless: saved screen settings for aabbccddeeff: \"Theme1\" is not a byte.; that group's screens get L-Connect's default entry",
            _log.Messages);
    }

    [Fact]
    public void ACorruptScreenDocument_IsLoggedAndCostsOnlyTheScreens() {
        File.WriteAllBytes(_screenFile, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });

        Assert.Null(Configuration().FindFanScreenPresentation("aabbccddeeff"));
        Assert.Contains(_log.Messages, m => m.StartsWith("wireless: saved fan screen settings unusable, ignored (" + _screenFile + "): InvalidDataException: ", StringComparison.Ordinal));
    }

    [Fact]
    public void FindLockedDevices_ReadsTheFile_AndABadOneIsLoggedAsNoLock() {
        Assert.Null(Configuration().FindLockedDevices("aabbccddeeff"));

        File.WriteAllText(Path.Combine(_wireless, "savedDevices.config"), "[" + LockedEntry("oAAAAAAB", MasterBase64) + "]");
        Assert.Single(Configuration().FindLockedDevices("aabbccddeeff")!);

        File.WriteAllText(Path.Combine(_wireless, "savedDevices.config"), "[{{");
        Assert.Null(Configuration().FindLockedDevices("aabbccddeeff"));
        Assert.Contains(_log.Messages, m => m.Contains("saved locked device list unusable"));
        Assert.Throws<ArgumentNullException>(() => Configuration().FindLockedDevices(null!));
    }
}
