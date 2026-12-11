using System;
using System.IO;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>
/// The open WinUSB interface both WinUSB transports share. Its reopen, fault latch and close are
/// driven through the transports' own tests; these cover what only the connection decides: its
/// arguments, the transport's setup failing the open, and the hint a refused open carries only when
/// the transport gives one.
/// </summary>
public sealed class WinUsbConnectionTests {
    private const string Path = @"\\?\usb#vid_0416&pid_8041#6&1b2c3d4e&0&3#{guid}";

    private readonly FakeWinUsbApi _api = new FakeWinUsbApi();
    private readonly FakeLogger _log = new FakeLogger();
    private readonly DeviceCallGate _gate;

    public WinUsbConnectionTests() {
        _gate = new DeviceCallGate(new FakeDeviceCallRunner(), new FakeDeviceCallClock(), _log);
    }

    private static void NoSetup(IWinUsbApi api, System.Runtime.InteropServices.SafeHandle usbInterface, CancellationToken token) {
    }

    [Fact]
    public void Open_RejectsMissingParts() {
        Assert.Throws<ArgumentException>(() => WinUsbConnection.Open(string.Empty, _api, _gate, _log, NoSetup, null, CancellationToken.None));
        Assert.Throws<ArgumentNullException>(() => WinUsbConnection.Open(Path, null!, _gate, _log, NoSetup, null, CancellationToken.None));
        Assert.Throws<ArgumentNullException>(() => WinUsbConnection.Open(Path, _api, null!, _log, NoSetup, null, CancellationToken.None));
        Assert.Throws<ArgumentNullException>(() => WinUsbConnection.Open(Path, _api, _gate, null!, NoSetup, null, CancellationToken.None));
        Assert.Throws<ArgumentNullException>(() => WinUsbConnection.Open(Path, _api, _gate, _log, null!, null, CancellationToken.None));
        Assert.Empty(_api.Calls); // each is refused before anything is opened
    }

    [Fact]
    public void Open_ASetupThatThrows_FailsTheOpen_AndReleasesBothHandles() {
        IOException refused = Assert.Throws<IOException>(() => WinUsbConnection.Open(
            Path, _api, _gate, _log, (api, usbInterface, token) => throw new IOException("setup refused"), null, CancellationToken.None));

        Assert.Equal("setup refused", refused.Message);
        Assert.Equal(1, _api.Interfaces.Single().Releases);
        Assert.Equal(1, _api.Devices.Single().Releases);
    }

    // A CreateFile or WinUsb_Initialize the bound cancels by thread fails with 995: that is the
    // bound's own cancel, so it unwinds as the cancel rather than as a failure a retried open would
    // log again on every attempt.
    [Theory]
    [InlineData("OpenDevice")]
    [InlineData("Initialize")]
    public void Open_ANativeCallTheCancelCutShort_UnwindsAsTheCancel_AndReleasesWhatItOpened(string cut) {
        using var abandonment = new CancellationTokenSource();
        if (cut == "OpenDevice") {
            _api.OpenDeviceErrors.Enqueue(995);
        } else {
            _api.InitializeError = 995;
        }

        _api.OnCall = call => {
            if (call.StartsWith(cut, StringComparison.Ordinal)) {
                abandonment.Cancel();
            }
        };

        Assert.Throws<OperationCanceledException>(
            () => WinUsbConnection.Open(Path, _api, _gate, _log, NoSetup, null, abandonment.Token));

        Assert.StartsWith(cut, _api.Calls.Last(), StringComparison.Ordinal);
        Assert.All(_api.Devices, device => Assert.Equal(1, device.Releases));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(32)]
    public void Open_RefusedBecauseAnotherProcessHasIt_SaysNothingMore_WithoutAHint(int error) {
        _api.OpenDeviceErrors.Enqueue(error);

        IOException refused = Assert.Throws<IOException>(() => WinUsbConnection.Open(Path, _api, _gate, _log, NoSetup, null, CancellationToken.None));

        Assert.Equal("Failed to open WinUSB device at " + Path + " (error " + error + ").", refused.Message);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(32)]
    public void Open_RefusedBecauseAnotherProcessHasIt_CarriesTheHint(int error) {
        _api.OpenDeviceErrors.Enqueue(error);

        IOException refused = Assert.Throws<IOException>(() => WinUsbConnection.Open(Path, _api, _gate, _log, NoSetup, "the hint", CancellationToken.None));

        Assert.Equal("Failed to open WinUSB device at " + Path + " (error " + error + "). the hint", refused.Message);
    }

    [Fact]
    public void Open_RefusedForAnotherReason_GetsNoHint_EvenWithOne() {
        _api.OpenDeviceErrors.Enqueue(2);

        IOException refused = Assert.Throws<IOException>(() => WinUsbConnection.Open(Path, _api, _gate, _log, NoSetup, "the hint", CancellationToken.None));

        Assert.Equal("Failed to open WinUSB device at " + Path + " (error 2).", refused.Message);
    }

    [Fact]
    public void Describe_NamesTheOperationOnTheDevice_AndBuildsEachNameOnce() {
        using WinUsbConnection connection = WinUsbConnection.Open(Path, _api, _gate, _log, NoSetup, null, CancellationToken.None);

        string first = connection.Describe("close");

        Assert.Equal("close on " + Path, first);
        Assert.Same(first, connection.Describe("close"));
        Assert.Equal(Path, connection.DevicePath);
    }
}
