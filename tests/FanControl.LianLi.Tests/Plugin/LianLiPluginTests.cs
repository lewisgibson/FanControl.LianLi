using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Protocol;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Tests.Protocol;
using FanControl.LianLi.Transport;
using FanControl.Plugins;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public class LianLiPluginTests {
    // The ARGB build advertises a distinct plugin name; assert against the variant in play.
#if ENABLE_ARGB
    private const string ExpectedName = "Lian Li Uni (ARGB)";
#elif ENABLE_LIGHTING
    private const string ExpectedName = "Lian Li Uni (Lighting)";
#else
    private const string ExpectedName = "Lian Li Uni";
#endif

    private static LianLiPlugin NewPlugin(FakeEnumerator enumerator)
        => new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), new FakeLogger(), LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

#if ENABLE_LIGHTING
    [Fact]
    public void EditorUsesTheInitializationSnapshotWithoutOpeningUnconfiguredPanelsOrRenumberingFans() {
        var usb = new FakeEnumerator(new LocatedDevice(0x1CBE, 6, "front", null), new LocatedDevice(0x1CBE, 6, "FRONT", null), Sli(0));
        using var plugin = NewPlugin(usb);
        plugin.Initialize();
        usb.FailLocate = true;
        var snapshot = plugin.LcdPanels;
        Assert.Equal(new[] { WirelessLcdPanelId.FromPath("front") }, snapshot);
        usb.ReplaceDevices(new LocatedDevice(0x1CBE, 6, "other", null));
        Assert.Same(snapshot, plugin.LcdPanels);
        Assert.Equal(new[] { Sli(0).DevicePath }, usb.OpenedPaths);
        plugin.Close();
        Assert.Empty(plugin.LcdPanels);
    }
#endif

    private static LocatedDevice Sli(int index)
        => new LocatedDevice(0x0CF2, 0xA102, "fake/" + index, null);

    private static LocatedDevice SliAtPath(string devicePath)
        => new LocatedDevice(0x0CF2, 0xA102, devicePath, null);

    private static LocatedDevice SliInterface(string devicePath, string containerId, int maxOutput)
        => new LocatedDevice(0x0CF2, 0xA102, devicePath, null, containerId, maxOutput);

    private static LocatedDevice Galahad(int index)
        => new LocatedDevice(0x0416, 0x7371, "fake/galahad/" + index, null);

    private static LocatedDevice LcdCooler(int productId)
        => new LocatedDevice(0x0416, productId, "fake/lcd-cooler", null);

    private static LocatedDevice HydroShiftCurve()
        => new LocatedDevice(0x0416, 0x8051, "fake/hydroshift-curve", null);

    private static LocatedDevice FlexReceiver(int productId = 0x0101)
        => new LocatedDevice(0x43A8, productId, "fake/flex", null);

    // A receiver whose chain has the given address and two fans: it answers every status request
    // and takes every speed.
    private static Action<LocatedDevice, FakeDeviceTransport> FlexChain(byte[] mac)
        => (info, transport) => {
            if (info.VendorId != 0x43A8) {
                return;
            }

            byte[] status = FlexReceiverProtocolTests.StatusReply(new FakeWirelessRecord(mac, new byte[6]) {
                FanCountByte = 2,
                FanTypes = new byte[] { 51, 51, 0, 0 },
                Rpm = new[] { 1200, 1150, 0, 0 },
            });
            transport.ReplyFor = written => written[0] == 0x12 ? status : new byte[] { 0x13, 0 };
        };

    // The device path that became controller 0. Each path reports its own RPM on every channel
    // (1000 rpm for "aaa", 2000 for "zzz"), so controller 0's first fan sensor says which it is.
    private static string PathOfControllerZero(FakeEnumerator enumerator) {
        enumerator.ConfigureTransport = (info, transport) => {
            int rpm = info.DevicePath == "aaa" ? 1000 : 2000;
            var report = new byte[65];
            for (int ch = 0; ch < 4; ch++) {
                report[1 + (ch * 2)] = (byte)(rpm >> 8);
                report[2 + (ch * 2)] = (byte)(rpm & 0xFF);
            }

            transport.InputReport = report;
        };
        using LianLiPlugin plugin = NewPlugin(enumerator);
        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);
        IPluginSensor fan = container.FanSensors.Single(sensor => sensor.Id == "LianLi/0/ch0/fan");
        Assert.True(SpinWait.SpinUntil(() => { fan.Update(); return fan.Value > 0; }, TimeSpan.FromSeconds(5)));
        plugin.Close();
        return fan.Value == 1000f ? "aaa" : "zzz";
    }

    private static LocatedDevice WirelessTransmitter()
        => new LocatedDevice(0x0416, 0x8040, "fake/wireless/tx", null);

    private static LocatedDevice WirelessReceiver()
        => new LocatedDevice(0x0416, 0x8041, "fake/wireless/rx", null);

    // The transmitter's answer to the master query: its address and a clock that has started.
    private static byte[] MasterReply(byte[] masterMac) {
        var reply = new byte[64];
        reply[0] = 0x11;
        Array.Copy(masterMac, 0, reply, 1, 6);
        reply[10] = 0x40;
        return reply;
    }

    // Seed the dongle fakes: the transmitter answers the master query, the receiver lists one
    // bound group of two fans (and answers every poll the same way).
    private static void SeedWirelessDongles(LocatedDevice info, FakeDeviceTransport transport) {
        byte[] masterMac = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 };
        if (info.ProductId == 0x8040) {
            transport.ReadReplies.Enqueue(MasterReply(masterMac));
            return;
        }

        byte[] group = WirelessProtocolTests.Record(
            new byte[] { 0xA0, 0, 0, 0, 0, 1 }, masterMac, 8, 1, 0, 2, new byte[] { 36, 36, 0, 0 },
            new[] { 1000, 1100, 0, 0 }, new byte[] { 100, 100, 0, 0 }, 1);
        for (int i = 0; i < 8; i++) {
            transport.ReadReplies.Enqueue(WirelessProtocolTests.ListReply(1, group));
        }
    }

    [Fact]
    public void InitializeThenLoad_RegistersAControlPerWirelessGroupAndASpeedPerFan() {
        var enumerator = new FakeEnumerator(WirelessTransmitter(), WirelessReceiver()) { ConfigureTransport = SeedWirelessDongles };
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        IPluginControlSensor control = Assert.Single(container.ControlSensors);
        Assert.Equal("LianLi/wa00000000001/ctl", control.Id);
        Assert.Equal(2, container.FanSensors.Count);
        Assert.Equal("LianLi/wa00000000001/f1/fan", container.FanSensors[1].Id);
        container.FanSensors[1].Update();
        Assert.Equal(1100f, container.FanSensors[1].Value);

        plugin.Close();
        Assert.All(enumerator.Opened, t => Assert.True(t.IsDisposed));
    }

    [Fact]
    public void InitializeThenLoad_RegistersACoolantTemperatureForAWirelessWaterBlock() {
        byte[] masterMac = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 };
        var enumerator = new FakeEnumerator(WirelessTransmitter(), WirelessReceiver()) {
            ConfigureTransport = (info, transport) => {
                if (info.ProductId == 0x8040) {
                    transport.ReadReplies.Enqueue(MasterReply(masterMac));
                    return;
                }

                byte[] block = WirelessProtocolTests.Record(
                    new byte[] { 0xD0, 0, 0, 0, 0, 1 }, masterMac, 8, 1, 10, 1, new byte[] { 0, 0, 0, 30 },
                    new[] { 800, 0, 0, 2000 }, new byte[] { 90, 0, 0, 0 }, 1);
                for (int i = 0; i < 8; i++) {
                    transport.ReadReplies.Enqueue(WirelessProtocolTests.ListReply(1, block));
                }
            },
        };
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(2, container.ControlSensors.Count); // one fan, the pump
        Assert.Equal("LianLi/wd00000000001/pump/ctl", container.ControlSensors[1].Id);
        IPluginSensor coolant = Assert.Single(container.TempSensors);
        Assert.Equal("LianLi/wd00000000001/coolant/temp", coolant.Id);
        coolant.Update();
        Assert.Equal(30f, coolant.Value);
    }

    [Fact]
    public void AWirelessControllerThatThrowsWhileBeingMade_ClosesBothDongles() {
        var enumerator = new FakeEnumerator(WirelessTransmitter(), WirelessReceiver()) { ConfigureTransport = SeedWirelessDongles };
        var delay = new FakeDelay { OnWait = () => throw new InvalidOperationException("startup wait broke") };
        var logger = new FakeLogger();
        using var plugin = new LianLiPlugin(
            enumerator, new DeviceCatalog(), new FakeClock(), delay, logger, LConnectDirectory.Absent,
            new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Empty(container.ControlSensors);
        Assert.True(enumerator.TransportFor("fake/wireless/tx").IsDisposed);
        Assert.True(enumerator.TransportFor("fake/wireless/rx").IsDisposed);
        Assert.Contains(logger.Messages, m => m.Contains("open failed for fake/wireless/tx: startup wait broke"));
    }

    [Fact]
    public void Initialize_SkipsAWirelessDongleWithoutItsPartner() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(WirelessTransmitter()) { ConfigureTransport = SeedWirelessDongles };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Empty(container.ControlSensors);
        Assert.Empty(enumerator.Opened);
        Assert.Contains(logger.Messages, m => m.Contains("wireless transmitter without a receiver"));
    }

    [Fact]
    public void Name_MatchesBuildVariant()
        => Assert.Equal(ExpectedName, NewPlugin(new FakeEnumerator()).Name);

    [Fact]
    public void PublicConstructor_ComposesWithHostLogger() {
        // Exercises the production composition root (real enumerator/clock/loggers)
        // without enumerating hardware, since Initialize is not called.
        var host = new FakePluginLogger();
        using var plugin = new LianLiPlugin(host);
        Assert.Equal(ExpectedName, plugin.Name);

        // FanControl's log is told only where the plugin's own log is.
        Assert.True(SpinWait.SpinUntil(() => host.Messages.Count > 0, TimeSpan.FromSeconds(5)));
        string line = Assert.Single(host.Messages);
        Assert.StartsWith("Lian Li plugin log: ", line, StringComparison.Ordinal);
        Assert.EndsWith("plugin.log", line, StringComparison.Ordinal);
    }

    [Fact]
    public void InitializeThenLoad_RegistersFourControlAndFourFanSensorsPerController() {
        var enumerator = new FakeEnumerator(Sli(0), Sli(1));
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(8, container.ControlSensors.Count);
        Assert.Equal(8, container.FanSensors.Count);

        var ids = container.ControlSensors.Select(s => s.Id)
            .Concat(container.FanSensors.Select(s => s.Id))
            .ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count()); // every id is unique

        plugin.Close();
    }

    [Fact]
    public void InitializeThenLoad_SkipsChannelsWithNoFanAttached() {
        // The controller's startup probe reads a spinning fan on ch0 and ch2 only; the two empty
        // channels are not shown, so a controller with two fans registers two controls and two
        // rpm sensors , not four. FanControl greys out (and later re-links) any saved binding
        // to a hidden channel instead of rejecting the whole config, so hiding an empty slot never
        // orphans the user's other curves.
        var rpm = new byte[65];
        rpm[1] = 0x05; rpm[2] = 0xDC; // ch0 -> 1500 rpm
        rpm[5] = 0x05; rpm[6] = 0xDC; // ch2 -> 1500 rpm
        var enumerator = new FakeEnumerator(Sli(0)) { ConfigureTransport = (_, t) => t.InputReport = rpm };
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(2, container.ControlSensors.Count);
        Assert.Equal(2, container.FanSensors.Count);

        plugin.Close();
    }

    [Fact]
    public void InitializeThenLoad_RegistersFanAndPumpSensorsForAGalahad() {
        // A 0x0416 Galahad classifies to the command-packet builder and exposes two channels: a fan
        // and a pump, each with its own control and rpm sensor.
        var enumerator = new FakeEnumerator(Galahad(0)) {
            ConfigureTransport = (_, transport) => transport.ReplyFor = _ => CommandPacket.Build(0x81, 0x04, 0xB0, 0x0A, 0xF0),
        };
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(2, container.ControlSensors.Count);
        Assert.Equal(2, container.FanSensors.Count);
        Assert.Contains(container.ControlSensors, s => s.Name.Contains("Fan"));
        Assert.Contains(container.ControlSensors, s => s.Name.Contains("Pump"));
        Assert.Empty(container.TempSensors); // the Trinity gets no coolant temperature

        plugin.Close();
    }

    [Theory]
    [InlineData(0x7391)]
    [InlineData(0x7395)]
    [InlineData(0x7398)]
    [InlineData(0x7399)]
    [InlineData(0x739A)]
    public void InitializeThenLoad_RegistersTheCoolantTemperatureForAnLcdCooler(int productId) {
        // A Galahad II Vision or HydroShift LCD is built as a Galahad, and its handshake reply also
        // carries the coolant temperature, registered as a curve source beside the fan and pump.
        var enumerator = new FakeEnumerator(LcdCooler(productId)) {
            ConfigureTransport = (_, transport) => transport.ReplyFor = _ => CommandPacket.Build(0x81, 0x00, 0x00, 0x0B, 0x5E, 0x01, 0x15, 0x06),
        };
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(2, container.ControlSensors.Count);
        Assert.Equal(2, container.FanSensors.Count);
        IPluginSensor coolant = Assert.Single(container.TempSensors);
        Assert.Equal("LianLi/0/coolant/temp", coolant.Id);
        Assert.Equal("Lian Li Galahad #1 Coolant", coolant.Name);

        plugin.Close();
    }

    [Fact]
    public void InitializeThenLoad_RegistersThePumpAndCoolantTemperatureForAHydroShiftCurve() {
        // The 0x8051 pump MCU is a WinUSB device the plugin builds as a pump controller: one control
        // with its rpm, and the liquid temperature as a curve source. Its first write takes the
        // pump off the motherboard header.
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(HydroShiftCurve());
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        IPluginControlSensor pump = Assert.Single(container.ControlSensors);
        Assert.Equal("LianLi/0/ch0/ctl", pump.Id);
        Assert.Contains("Pump", pump.Name, StringComparison.Ordinal);
        Assert.Equal("LianLi/0/ch0/fan", Assert.Single(container.FanSensors).Id);
        Assert.Equal("LianLi/0/coolant/temp", Assert.Single(container.TempSensors).Id);

        // Close before reading the transport: the worker polls it until the plugin stops.
        plugin.Close();
        Assert.Equal(new byte[] { 0x64, 1, 0, 0, 0, 0, 0, 0 }, enumerator.Opened[0].Writes[0]);
        Assert.Contains(logger.Messages, m => m.Contains("kind=HydroShiftCurve pump and liquid temperature path=fake/hydroshift-curve"));
    }

    [Fact]
    public void InitializeThenLoad_RegistersAFlexChainOnItsUsbReceiver_UnderTheWirelessIds() {
        // A TL FLEX receiver (0x43A8:0x0101) is a WinUSB device built as one controller: one control
        // for the chain and a reading per fan, keyed on the receiver's RF address exactly as the
        // wireless controller would key the same chain on the dongles.
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(FlexReceiver()) { ConfigureTransport = FlexChain(new byte[] { 0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6 }) };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        IPluginControlSensor control = Assert.Single(container.ControlSensors);
        Assert.Equal("LianLi/wa1b2c3d4e5f6/ctl", control.Id);
        Assert.Equal("Lian Li UNI FAN TL FLEX USB d4e5f6", control.Name);
        Assert.Equal(new[] { "LianLi/wa1b2c3d4e5f6/f0/fan", "LianLi/wa1b2c3d4e5f6/f1/fan" }, container.FanSensors.Select(s => s.Id));
        container.FanSensors[1].Update();
        Assert.Equal(1150f, container.FanSensors[1].Value);
        Assert.Empty(container.TempSensors);

        control.Set(50);
        FakeDeviceTransport transport = enumerator.Opened[0];
        Assert.True(SpinWait.SpinUntil(() => transport.SnapshotTransfers().Any(t => t.Value[0] == 0x13), TimeSpan.FromSeconds(5)));
        plugin.Close();
        Assert.Equal(new byte[] { 0x13, 128, 128, 0 }, transport.Writes.First(w => w[0] == 0x13).Take(4));
        Assert.Contains(logger.Messages, m => m.Contains("kind=FlexReceiver address=a1b2c3d4e5f6 fans=2 path=fake/flex"));
        Assert.True(transport.IsDisposed);
    }

    [Fact]
    public void AFlexChainTheWirelessPairHasBound_IsLeftToTheRadio_EvenWhenThePairOpensSlowly() {
        // The dongles list the chain at a0:00:00:00:00:01 bound to their master; the same chain
        // answers on a USB receiver. The receiver opens and identifies itself while the pair is
        // still held on its first read, and decides whose the chain is only once the pair's build
        // has ended, so it sees the chain as the radio's and registers nothing: one control for
        // the chain, the pair's.
        byte[] chain = { 0xA0, 0, 0, 0, 0, 1 };
        using var slowMaster = new ManualResetEventSlim(false);
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(FlexReceiver(0x0104), WirelessTransmitter(), WirelessReceiver()) {
            ConfigureTransport = (info, transport) => {
                if (info.VendorId == 0x0416) {
                    SeedWirelessDongles(info, transport);
                }

                FlexChain(chain)(info, transport);
                if (info.ProductId == 0x8040) {
                    transport.BlockReadsUntil = slowMaster;
                }
            },
        };
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, runtime, CopyGuardFixture.Alone());
        bool masterHeld = false;
        bool identifiedWhileHeld = false;
        bool settledWhileHeld = true;
        var release = new Thread(() => {
            // The master is held: the receiver has been asked its status by now, but has not
            // decided whose its chain is.
            masterHeld = SpinWait.SpinUntil(() => enumerator.OpenedPaths.Contains("fake/wireless/tx") && enumerator.TransportFor("fake/wireless/tx").InterruptReadCount >= 1, TimeSpan.FromSeconds(5));
            identifiedWhileHeld = SpinWait.SpinUntil(() => enumerator.OpenedPaths.Contains("fake/flex") && enumerator.TransportFor("fake/flex").InterruptReadCount >= 1, TimeSpan.FromSeconds(5));
            Thread.Sleep(100);
            settledWhileHeld = logger.Messages.Any(m => m.Contains("left to the radio"));
            slowMaster.Set();
        });
        release.Start();

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);
        release.Join();

        Assert.True(masterHeld);
        Assert.True(identifiedWhileHeld);
        Assert.False(settledWhileHeld);
        Assert.Equal("LianLi/wa00000000001/ctl", Assert.Single(container.ControlSensors).Id);
        Assert.Contains("Wireless", Assert.Single(container.ControlSensors).Name, StringComparison.Ordinal);
        Assert.Equal(2, container.FanSensors.Count);
        Assert.Contains(logger.Messages, m => m.Contains("kind=FlexReceiver address=a00000000001 fans=2 path=fake/flex"));
        Assert.Contains(logger.Messages, m => m.Contains("F0:a00000000001 is bound to the L-Wireless controller's master, which drives it; left to the radio"));
        Assert.Empty(runtime.Recall("fake/flex")!.Ids);

        plugin.Close();
        Assert.DoesNotContain(enumerator.TransportFor("fake/flex").Writes, w => w[0] == 0x13);
    }

    // The pair's build throws (its transmitter will not open): the receiver's wait ends with it,
    // and the chain, which no radio has, is the receiver's.
    [Fact]
    public void AFlexReceiver_StillRegistersItsChain_WhenThePairsBuildFails() {
        byte[] chain = { 0xA0, 0, 0, 0, 0, 1 };
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(FlexReceiver(), WirelessTransmitter(), WirelessReceiver()) {
            FailOpenWhen = info => info.ProductId == 0x8040,
            ConfigureTransport = (info, transport) => FlexChain(chain)(info, transport),
        };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal("LianLi/wa00000000001/ctl", Assert.Single(container.ControlSensors).Id);
        Assert.Contains("USB", Assert.Single(container.ControlSensors).Name, StringComparison.Ordinal);
        Assert.Contains(logger.Messages, m => m.Contains("open failed for fake/wireless/tx"));
        plugin.Close();
    }

    [Fact]
    public void AFlexReceiverThatDoesNotAnswer_IsSkipped_AndItsTransportClosed() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(FlexReceiver());
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Empty(container.ControlSensors);
        Assert.Contains(logger.Messages, m => m.Contains("open failed for fake/flex: the receiver answered the status request with 00, not its status"));
        Assert.True(Assert.Single(enumerator.Opened).IsDisposed);
    }

    [Fact]
    public void AHydroShiftCurveWhoseSetupWriteIsRejected_StaysRegistered_AndLogsIt() {
        // The MCU opens but rejects the software-control write. The pump must stay registered - the
        // worker re-asserts it after a reconnect and when the pump reports it follows the header.
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(HydroShiftCurve()) { FailWrites = true };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Single(container.ControlSensors);
        Assert.Single(container.TempSensors);

        plugin.Close();
        Assert.Contains(logger.Messages, m => m.Contains("software-control assert failed for fake/hydroshift-curve"));
        Assert.All(enumerator.Opened, transport => Assert.True(transport.IsDisposed));
    }

    [Fact]
    public void Lifecycle_IsRepeatableAndDisposesTransports() {
        var enumerator = new FakeEnumerator(Sli(0));
        var plugin = NewPlugin(enumerator);

        for (int cycle = 0; cycle < 2; cycle++) {
            plugin.Initialize();
            plugin.Load(new FakeSensorsContainer());
            plugin.Close();
        }

        Assert.NotEmpty(enumerator.Opened);
        Assert.All(enumerator.Opened, transport => Assert.True(transport.IsDisposed));

        plugin.Dispose();
    }

    [Fact]
    public void InitializeThenLoad_CollapsesDuplicateInterfacesOfOnePhysicalController() {
        // One controller surfacing two matching HID interfaces (same physical device, so the same
        // ContainerId) must register a single Ch1-4 set, not two.
        var enumerator = new FakeEnumerator(
            SliInterface("controller/mi_00", "CID-1", 0),
            SliInterface("controller/mi_01", "CID-1", 65));
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(4, container.ControlSensors.Count);
        Assert.Equal(4, container.FanSensors.Count);
    }

    [Fact]
    public void InitializeThenLoad_KeepsPhysicallyDistinctControllersSeparate() {
        // Two distinct controllers (different ContainerIds) each register a full Ch1-4 set.
        var enumerator = new FakeEnumerator(
            SliInterface("controllerA", "CID-A", 65),
            SliInterface("controllerB", "CID-B", 65));
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(8, container.ControlSensors.Count);
        Assert.Equal(8, container.FanSensors.Count);
    }

    [Fact]
    public void InitializeThenLoad_KeepsAllControllersThatReportTheSameFirmwareSerial() {
        // Regression for the real hardware: every Lian Li Uni controller reports the same fixed USB
        // serial, so three physically distinct controllers (distinct ContainerIds and device paths)
        // must register three full Ch1-4 sets - not collapse to one. The serial is never the key.
        var enumerator = new FakeEnumerator(
            SliInterface("hid/ctrlA", "CID-A", 353),
            SliInterface("hid/ctrlB", "CID-B", 353),
            SliInterface("hid/ctrlC", "CID-C", 353));
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(12, container.ControlSensors.Count);
        Assert.Equal(12, container.FanSensors.Count);

        var ids = container.ControlSensors.Select(s => s.Id)
            .Concat(container.FanSensors.Select(s => s.Id))
            .ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count()); // every id is unique across the three
    }

    [Fact]
    public void Initialize_OrdersControllersByDevicePath_IndependentOfEnumerationOrder() {
        // The lexicographically-first device path always becomes controller index 0, so a saved
        // binding keeps pointing at the same physical channel regardless of OS enumeration order.
        Assert.Equal("aaa", PathOfControllerZero(new FakeEnumerator(SliAtPath("aaa"), SliAtPath("zzz"))));
        Assert.Equal("aaa", PathOfControllerZero(new FakeEnumerator(SliAtPath("zzz"), SliAtPath("aaa"))));
    }

    [Fact]
    public void Initialize_WhenEnumerationThrows_IsLoggedAndRegistersNothing() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(Sli(0)) { FailLocate = true };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize(); // enumeration throws; it must be caught, logged, and degrade to no controllers
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Empty(container.ControlSensors);
        Assert.Empty(container.FanSensors);
        Assert.Contains(logger.Messages, m => m.Contains("scan failed"));
    }

    [Fact]
    public void Initialize_WhenAScanCannotComplete_KeepsThePreviousScansSensors() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(Sli(0));
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        // A first scan finds the controller and registers its four channels.
        plugin.Initialize();
        var first = new FakeSensorsContainer();
        plugin.Load(first);
        Assert.Equal(4, first.ControlSensors.Count);

        // FanControl refreshes a few seconds after a resume, and this time the scan cannot finish
        // because a device has stopped answering Windows. The sensors must not vanish with it.
        plugin.Close();
        enumerator.FailLocate = true;
        plugin.Initialize();
        var second = new FakeSensorsContainer();
        plugin.Load(second);

        Assert.Equal(4, second.ControlSensors.Count);
        for (int ch = 0; ch < 4; ch++) {
            Assert.Equal(first.ControlSensors[ch].Id, second.ControlSensors[ch].Id);
            Assert.Equal(first.FanSensors[ch].Id, second.FanSensors[ch].Id);
        }

        Assert.Contains(logger.Messages, m => m.Contains("standing in for the 1 controller(s) remembered"));
        Assert.Contains(logger.Messages, m => m.Contains("reconnecting in the background"));
    }

    [Fact]
    public void Initialize_WhenADeviceWillNotOpenAgain_KeepsItsSensorsAndRebuildsInTheBackground() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(Sli(0));
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var first = new FakeSensorsContainer();
        plugin.Load(first);

        // The device is still listed but will not open this time.
        plugin.Close();
        enumerator.FailOpen = true;
        plugin.Initialize();
        var second = new FakeSensorsContainer();
        plugin.Load(second);

        Assert.Equal(first.ControlSensors.Count, second.ControlSensors.Count);
        Assert.Equal(first.ControlSensors[0].Id, second.ControlSensors[0].Id);
        Assert.Contains(logger.Messages, m => m.Contains("open failed"));
        Assert.Contains(logger.Messages, m => m.Contains("reconnecting in the background"));

        // What the stand-in then does with that registration - rebuilding on the backoff, matching
        // the channels back up - is ReconnectingFanDeviceTests' business, and is asserted there
        // against a clock the test drives , not the live keepalive loop.
    }

    [Fact]
    public void Initialize_WhenAScanFailsWithNothingRemembered_RegistersNothing() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(Sli(0)) { FailLocate = true };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Empty(container.ControlSensors);
        Assert.Contains(logger.Messages, m => m.Contains("standing in for the 0 controller(s) remembered"));
    }

    [Fact]
    public void Initialize_SkipsDevicesThatFailToOpen() {
        var enumerator = new FakeEnumerator(Sli(0)) { FailOpen = true };
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize(); // the open throws; the device is logged and skipped, not fatal
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Empty(container.ControlSensors);
        Assert.Empty(container.FanSensors);
    }

    [Fact]
    public void Initialize_KeepsControllerWhenSetupWritesAreRejected() {
        // The transport opens but the device rejects every feature write, so the manual-mode assert
        // and the population probe both fail. The controller must stay registered with all four
        // channels shown - losing the whole controller over a rejected setup write is the failure
        // mode this guards - and the worker re-asserts manual mode before each speed write, so
        // control recovers if the device accepts writes later.
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(Sli(0)) { FailFeatures = true };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal(4, container.ControlSensors.Count);
        Assert.Equal(4, container.FanSensors.Count);

        // Close BEFORE reading the log: the keepalive worker's background thread keeps logging its
        // (equally rejected) polls until the plugin stops, and FakeLogger's list is not synchronized.
        plugin.Close();
        Assert.Contains(logger.Messages, m => m.Contains("manual-mode assert failed"));
        Assert.All(enumerator.Opened, transport => Assert.True(transport.IsDisposed)); // no leaked handle
    }

    [Fact]
    public void Close_BeforeInitialize_DoesNotThrow() {
        using LianLiPlugin plugin = NewPlugin(new FakeEnumerator());
        plugin.Close(); // fixes the original unconditional-dispose NRE
    }

    [Fact]
    public void InitializeLoadClose_WithNoDevices_DoesNotThrow() {
        using LianLiPlugin plugin = NewPlugin(new FakeEnumerator());
        var container = new FakeSensorsContainer();

        plugin.Initialize();
        plugin.Load(container);
        plugin.Close();

        Assert.Empty(container.ControlSensors);
        Assert.Empty(container.FanSensors);
    }

    [Fact]
    public void Load_WithNullContainer_Throws() {
        using LianLiPlugin plugin = NewPlugin(new FakeEnumerator());
        plugin.Initialize();
        Assert.Throws<ArgumentNullException>(() => plugin.Load(null!));
    }

    private static LocatedDevice TlHub()
        => new LocatedDevice(0x0416, 0x7372, "fake/tl/0", null);

    // One TL fan on port 0, fan 0, at 1000 rpm: what the hub answers every handshake with, the
    // discovery handshake and each poll's.
    private static void SeedTlHandshake(LocatedDevice info, FakeDeviceTransport transport)
        => transport.ReplyFor = _ => CommandPacket.Build(0xA1, 0x80, 0x03, 0xE8);

    [Fact]
    public void InitializeThenLoad_RegistersAFanPerDiscoveredTlFan() {
        var enumerator = new FakeEnumerator(TlHub()) { ConfigureTransport = SeedTlHandshake };
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Equal("LianLi/0/p0f0/ctl", Assert.Single(container.ControlSensors).Id);
        plugin.Close();
    }

#if ENABLE_LIGHTING
    [Fact]
    public void WirelessRegistrationAppliesLocalNameAndLeavesTheRpmPairingIntact() {
        using var directory = new LConnectDirectory();
        string storage = directory.Locations.DataDirectory;
        var enumerator = new FakeEnumerator(WirelessTransmitter(), WirelessReceiver()) { ConfigureTransport = SeedWirelessDongles };
        var clock = new FakeClock();
        var log = new FakeLogger();
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), clock, new FakeDelay(), log, directory.Locations,
            new PluginRuntime(clock, new FakeRememberedControllerStore()), CopyGuardFixture.Alone(), storage);
        plugin.Initialize();
        var original = new FakeSensorsContainer();
        plugin.Load(original);
        var initial = Assert.Single(original.ControlSensors);
        string address = Assert.IsType<string>(WirelessSensorIds.TryChainAddress(initial.Id));
        new LightingEditorStore(storage).SaveDeviceLabel(address, "Front top", "", null);
        var current = new FakeSensorsContainer();
        plugin.Load(current);
        var named = Assert.IsAssignableFrom<FanControl.Plugins.IPluginControlSensor2>(Assert.Single(current.ControlSensors));
        Assert.Equal(initial.Id, named.Id);
        Assert.Equal("Front top", named.Name);
        Assert.All(current.FanSensors, sensor => Assert.StartsWith("Front top · ", sensor.Name, StringComparison.Ordinal));
        Assert.Contains(current.FanSensors, sensor => plugin.Name + "/" + sensor.Id == named.PairedFanSensorId);
        System.IO.File.WriteAllText(System.IO.Path.Combine(storage, "wireless-device-labels.json"), "{");
        var fallback = new FakeSensorsContainer();
        plugin.Load(fallback);
        Assert.Equal(initial.Name, Assert.Single(fallback.ControlSensors).Name);
        Assert.Contains(log.Messages, line => line.Contains("Wireless display names unavailable", StringComparison.Ordinal));
    }
#endif

    [Fact]
    public void Initialize_ATlHubWhoseHandshakeFails_IsReleasedAndSkipped() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(TlHub()) { ConfigureTransport = (_, t) => t.FailReads = true };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Empty(container.ControlSensors);
        Assert.True(Assert.Single(enumerator.Opened).IsDisposed);
    }

    [Fact]
    public void Initialize_LogsAndSkipsADeviceNoFamilyClaims() {
        // The scan matches vendor and product separately, so the TL product id under the Uni vendor
        // is found - and belongs to nothing.
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(new LocatedDevice(0x0CF2, 0x7372, "fake/odd", null));
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();

        Assert.Empty(enumerator.Opened);
        Assert.Contains(logger.Messages, m => m.Contains("skipped unrecognised device pid=0x7372 path=fake/odd"));
    }

    [Fact]
    public void Initialize_SkipsAWirelessReceiverWithoutATransmitter() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(WirelessReceiver()) { ConfigureTransport = SeedWirelessDongles };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();

        Assert.Empty(enumerator.Opened);
        Assert.Contains(logger.Messages, m => m.Contains("wireless receiver without a transmitter"));
    }

    [Fact]
    public void Initialize_AReceiverThatWillNotOpen_ReleasesTheTransmitter() {
        var enumerator = new FakeEnumerator(WirelessTransmitter(), WirelessReceiver()) {
            ConfigureTransport = SeedWirelessDongles,
            FailOpenWhen = info => info.ProductId == 0x8041,
        };
        using LianLiPlugin plugin = NewPlugin(enumerator);

        plugin.Initialize();

        FakeDeviceTransport transmitter = Assert.Single(enumerator.Opened);
        Assert.True(transmitter.IsDisposed);
    }

    [Fact]
    public void Initialize_UsesTheWirelessChannelLConnectSaved() {
        using var lConnect = new LConnectDirectory();
        Directory.CreateDirectory(lConnect.Locations.WirelessDirectory);
        File.WriteAllText(Path.Combine(lConnect.Locations.WirelessDirectory, "112233445566.config"), "21");
        var enumerator = new FakeEnumerator(WirelessTransmitter(), WirelessReceiver()) { ConfigureTransport = SeedWirelessDongles };
        var logger = new FakeLogger();
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, lConnect.Locations, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();

        // RFController.Init: the master is queried on the default channel first, then its own file is read.
        Assert.Equal(8, enumerator.TransportFor("fake/wireless/tx").Writes[0][1]);
        Assert.Contains(logger.Messages, m => m.Contains("master 112233445566, RF channel 21 (saved by L-Connect)"));
        Assert.Contains(logger.Messages, m => m.Contains("controller wireless master=112233445566 channel=21"));
        plugin.Close();
    }

    [Fact]
    public void Initialize_AnUnreadableWirelessChannel_FallsBackToTheDefault() {
        using var lConnect = new LConnectDirectory();
        Directory.CreateDirectory(lConnect.Locations.WirelessDirectory);
        string channelFile = Path.Combine(lConnect.Locations.WirelessDirectory, "112233445566.config");
        File.WriteAllText(channelFile, "21");
        var enumerator = new FakeEnumerator(WirelessTransmitter(), WirelessReceiver()) { ConfigureTransport = SeedWirelessDongles };
        var logger = new FakeLogger();
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, lConnect.Locations, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        // Held open exclusively, as L-Connect would while writing it.
        using (new FileStream(channelFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            plugin.Initialize();
        }

        Assert.Contains(logger.Messages, m => m.Contains("wireless: saved channel for master 112233445566 unusable, ignored"));
        Assert.Contains(logger.Messages, m => m.Contains("controller wireless master=112233445566 channel=8"));
        plugin.Close();
    }

    [Fact]
    public void Initialize_ReadsTheStartStopSwitchFromTheControllersProfile() {
        using var lConnect = new LConnectDirectory();
        WriteStartStopProfile(lConnect, "fake/0", "{\"SubProfiles\":[{\"GroupIndex\":0,\"RPMSetting\":{\"Mode\":0,\"Profiles\":{\"Quiet\":{\"Mode\":0,\"IsStartStop\":true}}}}]}");
        var logger = new FakeLogger();
        using var plugin = new LianLiPlugin(new FakeEnumerator(Sli(0)), new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, lConnect.Locations, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();

        Assert.Contains(logger.Messages, m => m.Contains("startStop=ch0"));
        plugin.Close();
    }

    [Fact]
    public void Initialize_ACorruptStartStopProfile_LeavesStartStopOff_AndStillRegistersTheController() {
        using var lConnect = new LConnectDirectory();
        Directory.CreateDirectory(lConnect.Locations.ProfileDirectory);
        File.WriteAllText(Path.Combine(lConnect.Locations.ProfileDirectory, StartStopConfigurationReader.ProfileFileName("fake/0")), "not gzip");
        var logger = new FakeLogger();
        using var plugin = new LianLiPlugin(new FakeEnumerator(Sli(0)), new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, lConnect.Locations, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();
        var container = new FakeSensorsContainer();
        plugin.Load(container);

        Assert.Contains(logger.Messages, m => m.Contains("start/stop profile unreadable for fake/0"));
        Assert.Equal(4, container.ControlSensors.Count);
        plugin.Close();
    }

    private static void WriteStartStopProfile(LConnectDirectory lConnect, string devicePath, string json) {
        Directory.CreateDirectory(lConnect.Locations.ProfileDirectory);
        using FileStream file = File.Create(
            Path.Combine(lConnect.Locations.ProfileDirectory, StartStopConfigurationReader.ProfileFileName(devicePath)));
        using var gzip = new GZipStream(file, CompressionMode.Compress);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        gzip.Write(bytes, 0, bytes.Length);
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies() {
        var enumerator = new FakeEnumerator();
        var catalog = new DeviceCatalog();
        var runtime = new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore());
        LConnectLocations lConnect = LConnectDirectory.Absent;

        var clock = new FakeClock();
        var delay = new FakeDelay();
        var logger = new FakeLogger();

        Assert.Throws<ArgumentNullException>(() => new LianLiPlugin(null!, catalog, clock, delay, logger, lConnect, runtime, CopyGuardFixture.Alone()));
        Assert.Throws<ArgumentNullException>(() => new LianLiPlugin(enumerator, null!, clock, delay, logger, lConnect, runtime, CopyGuardFixture.Alone()));
        Assert.Throws<ArgumentNullException>(() => new LianLiPlugin(enumerator, catalog, null!, delay, logger, lConnect, runtime, CopyGuardFixture.Alone()));
        Assert.Throws<ArgumentNullException>(() => new LianLiPlugin(enumerator, catalog, clock, null!, logger, lConnect, runtime, CopyGuardFixture.Alone()));
        Assert.Throws<ArgumentNullException>(() => new LianLiPlugin(enumerator, catalog, clock, delay, null!, lConnect, runtime, CopyGuardFixture.Alone()));
        Assert.Throws<ArgumentNullException>(() => new LianLiPlugin(enumerator, catalog, clock, delay, logger, null!, runtime, CopyGuardFixture.Alone()));
        Assert.Throws<ArgumentNullException>(() => new LianLiPlugin(enumerator, catalog, clock, delay, logger, lConnect, null!, CopyGuardFixture.Alone()));
        Assert.Throws<ArgumentNullException>(() => new LianLiPlugin(enumerator, catalog, clock, delay, logger, lConnect, runtime, null!));
    }

    [Fact]
    public void Initialize_DrivesOneDonglePair_AndLogsAnySecondPair() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(
            WirelessTransmitter(),
            WirelessReceiver(),
            new LocatedDevice(0x0416, 0x8040, "fake/wireless/tx2", null),
            new LocatedDevice(0x0416, 0x8041, "fake/wireless/rx2", null)) { ConfigureTransport = SeedWirelessDongles };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();

#if ENABLE_LIGHTING
        Assert.Empty(enumerator.OpenedPaths);
        Assert.Contains(logger.Messages, m => m.Contains("without an unambiguous partner"));
        var stale = new ControllerPlan(DeviceKind.WirelessTransmitter, WirelessTransmitter(), WirelessReceiver());
        Assert.Contains("ambiguous", Assert.Throws<InvalidOperationException>(() => plugin.Rebuild(stale, 0)).Message,
            StringComparison.Ordinal);
        Assert.Empty(enumerator.OpenedPaths);
#else
        Assert.Equal(new[] { "fake/wireless/rx", "fake/wireless/tx" }, enumerator.OpenedPaths.OrderBy(path => path, StringComparer.Ordinal));
        Assert.Contains(logger.Messages, m => m.Contains("wireless transmitter not used (one pair is driven, as L-Connect does): fake/wireless/tx2"));
        Assert.Contains(logger.Messages, m => m.Contains("wireless receiver not used (one pair is driven, as L-Connect does): fake/wireless/rx2"));
#endif
        plugin.Close();
    }

    // Two kits: the first transmitter by path is paired with its own kit's receiver, not the first.
#if ENABLE_LIGHTING
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedDongleGenerationsRegisterOnlyTheGroupsBehindTheirOwnReceiver(bool secondFirstGenerationKit) {
        LocatedDevice[] devices = {
            new LocatedDevice(0x0416, 0x8040, "tx1", null, "a"),
            new LocatedDevice(0x1a86, 0xe305, "rx2", null, "d"),
            new LocatedDevice(0x1a86, 0xe304, "tx2", null, "c"),
            new LocatedDevice(0x0416, 0x8041, "rx1", null, secondFirstGenerationKit ? "A" : "b"),
        };
        if (secondFirstGenerationKit) {
            // The two first-generation receivers appear in the opposite order to their transmitters.
            devices = new[] { new LocatedDevice(0x0416, 0x8041, "rx3", null, "e") }
                .Concat(devices).Append(new LocatedDevice(0x0416, 0x8040, "tx3", null, "E")).ToArray();
        }
        var enumerator = new FakeEnumerator(devices);
        enumerator.ConfigureTransport = (info, transport) => {
            // Each receiver reports a group bound exclusively to the matching transmitter.
            byte id = (byte)(info.DevicePath[2] - '0');
            byte[] master = { 2, 3, 4, 5, 6, id };
            if (WirelessProtocol.IsTransmitter(info.VendorId, info.ProductId)) {
                transport.ReadReplies.Enqueue(MasterReply(master));
                return;
            }
            byte[] record = WirelessProtocolTests.Record(new byte[] { 6, 5, 4, 3, 2, id }, master, 8, 1, 0, 1,
                new byte[] { 28, 0, 0, 0 }, new[] { 900, 0, 0, 0 }, new byte[] { 85, 0, 0, 0 }, 0);
            for (int pass = 0; pass < 8; pass++) { transport.ReadReplies.Enqueue(WirelessProtocolTests.ListReply(1, record)); }
        };
        using var plugin = NewPlugin(enumerator);
        plugin.Initialize();
        var sensors = new FakeSensorsContainer();
        plugin.Load(sensors);
        string[] expected = secondFirstGenerationKit
            ? new[] { "LianLi/w060504030201/ctl", "LianLi/w060504030202/ctl", "LianLi/w060504030203/ctl" }
            : new[] { "LianLi/w060504030201/ctl", "LianLi/w060504030202/ctl" };
        Assert.Equal(expected,
            sensors.ControlSensors.Select(c => c.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal(devices.Length, enumerator.Opened.Count);
        plugin.Close();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARememberedControllerCannotOpenAReceiverBelongingToAnotherKit(bool wrongGeneration) {
        var tx = new LocatedDevice(0x0416, 0x8040, "tx-a", null, "{A}");
        var rx = new LocatedDevice(0x0416, 0x8041, "rx-a", null, "{A}");
        var enumerator = new FakeEnumerator(tx, rx) { ConfigureTransport = SeedWirelessDongles };
        using var plugin = NewPlugin(enumerator);
        plugin.Initialize();
        int before = enumerator.OpenedPaths.Count;
        var staleTx = wrongGeneration ? new LocatedDevice(0x1a86, 0xe304, "old-transmitter", null)
            : new LocatedDevice(0x0416, 0x8040, "old-transmitter", null);
        var stale = new ControllerPlan(DeviceKind.WirelessTransmitter, staleTx, rx);
        Assert.Contains("ambiguous", Assert.Throws<InvalidOperationException>(() => plugin.Rebuild(stale, 20)).Message, StringComparison.Ordinal);
        Assert.Equal(before, enumerator.OpenedPaths.Count);
        plugin.Close();
    }
#endif
    [Fact]
    public void Initialize_PairsTheDonglesOfOneKit_ByTheirContainer() {
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(
            new LocatedDevice(0x0416, 0x8040, "fake/wireless/tx", null, "{kit-b}"),
            new LocatedDevice(0x0416, 0x8041, "fake/wireless/rx", null, "{kit-a}"),
            new LocatedDevice(0x0416, 0x8040, "fake/wireless/tx2", null, "{kit-a}"),
            new LocatedDevice(0x0416, 0x8041, "fake/wireless/rx2", null, "{kit-b}")) { ConfigureTransport = SeedWirelessDongles };
        using var plugin = new LianLiPlugin(enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();

#if ENABLE_LIGHTING
        Assert.Equal(new[] { "fake/wireless/rx", "fake/wireless/rx2", "fake/wireless/tx", "fake/wireless/tx2" },
            enumerator.OpenedPaths.OrderBy(path => path, StringComparer.Ordinal));
#else
        Assert.Equal(new[] { "fake/wireless/rx2", "fake/wireless/tx" }, enumerator.OpenedPaths.OrderBy(path => path, StringComparer.Ordinal));
        Assert.Contains(logger.Messages, m => m.Contains("wireless receiver not used (one pair is driven, as L-Connect does): fake/wireless/rx"));
#endif
        plugin.Close();
    }

    [Fact]
    public void Initialize_ATransmitterThatNeverAnswers_KeepsTheControllerAndLogsIt() {
        // No replies queued at all: the master query and the list read both come back empty.
        var logger = new FakeLogger();
        var enumerator = new FakeEnumerator(WirelessTransmitter(), WirelessReceiver());
        using var plugin = new LianLiPlugin(
            enumerator, new DeviceCatalog(), new FakeClock(), new FakeDelay(), logger, LConnectDirectory.Absent, new PluginRuntime(new FakeClock(), new FakeRememberedControllerStore()), CopyGuardFixture.Alone());

        plugin.Initialize();

        Assert.Contains(logger.Messages, m => m.Contains("controller wireless master=not answering yet"));
        Assert.All(enumerator.Opened, transport => Assert.False(transport.IsDisposed));
        plugin.Close();
    }
}
