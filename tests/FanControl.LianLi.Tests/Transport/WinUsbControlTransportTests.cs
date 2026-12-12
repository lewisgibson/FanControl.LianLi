using System;
using System.IO;
using System.Linq;
using System.Threading;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>
/// The vendor-control transport the original Uni Hub is driven through, over a scripted winusb.dll and
/// a rule-based bound: how it opens (no endpoint pipes, only the control pipe's timeout) and what a
/// refused open says, the setup fields of a vendor write and read, that every failure faults the
/// handle except a stall short of a run of them, how a stuck transfer is cancelled, the reopen on the
/// backoff, and a close that never throws.
/// </summary>
public class WinUsbControlTransportTests {
    private const string Path = @"\\?\usb#vid_0cf2&pid_7750&mi_00#8&59c9463&0&0000#{6987b675-8cbc-4bd3-a557-c627cea223dc}";

    private readonly FakeWinUsbApi _api = new FakeWinUsbApi();
    private readonly FakeDeviceCallRunner _calls = new FakeDeviceCallRunner();
    private readonly FakeDeviceCallClock _clock = new FakeDeviceCallClock();
    private readonly FakeLogger _log = new FakeLogger();
    private readonly DeviceCallGate _gate;

    public WinUsbControlTransportTests() {
        _gate = new DeviceCallGate(_calls, _clock, _log);
    }

    private WinUsbControlTransport Open() => WinUsbControlTransport.Open(Path, _log, _api, _gate, CancellationToken.None);

    private int OpenCount => _api.Calls.Count(call => call.StartsWith("OpenDevice", StringComparison.Ordinal));

    private void Fault(WinUsbControlTransport transport) {
        _api.ControlResults.Enqueue((null, 1167));
        Assert.Throws<IOException>(() => transport.VendorWrite(0x80, 0xE021, new byte[] { 0x31, 0xF0 }));
    }

    [Fact]
    public void Open_BindsWinUsb_AndTimesOnlyTheControlPipe() {
        using WinUsbControlTransport transport = Open();

        Assert.Equal(
            new[] { "OpenDevice " + Path, "Initialize device0", "SetPipeTransferTimeout interface0 0x00 1000" },
            _api.Calls);
        Assert.True(transport.CanWrite);
        Assert.False(transport.IsFaulted);
        Assert.Equal(0, transport.Generation);
    }

    [Fact]
    public void Open_ARefusedControlPipeTimeout_IsLogged_AndTheOpenGoesOn() {
        _api.PipePolicyErrors[0x00] = 87;

        using WinUsbControlTransport transport = Open();

        Assert.Contains("WinUsb_SetPipePolicy(control pipe) refused for " + Path + " (error 87)", Assert.Single(_log.Messages));
    }

    // A remembered hub whose stand-in opens it again and again (every refresh and every rebuild opens
    // a new transport on the process's gate) says the refusal once for the process.
    [Fact]
    public void Open_ARefusedControlPipeTimeout_IsLoggedOnceForTheProcess_HoweverOftenItIsOpened() {
        _api.PipePolicyErrors[0x00] = 87;

        for (int open = 0; open < 4; open++) {
            using WinUsbControlTransport transport = Open();
        }

        Assert.Single(_log.Messages, m => m.Contains("WinUsb_SetPipePolicy(control pipe) refused", StringComparison.Ordinal));
    }

    // The setup runs again at every reopen; a hub that keeps refusing the timeout says so once.
    [Fact]
    public void Reopen_ARefusedControlPipeTimeout_IsLoggedOnceForTheDevice() {
        _api.PipePolicyErrors[0x00] = 87;
        using WinUsbControlTransport transport = Open();

        for (int reopen = 0; reopen < 2; reopen++) {
            _api.ControlFailureFor = _ => FakeWinUsbApi.ErrorSemTimeout;
            Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
            _api.ControlFailureFor = _ => 0;
            _ = transport.VendorRead(0x81, 0xE800, 2);
        }

        Assert.Equal(3, OpenCount);
        Assert.Single(_log.Messages, line => line.Contains("WinUsb_SetPipePolicy(control pipe) refused", StringComparison.Ordinal));
    }

    [Fact]
    public void Open_Refused_Throws_AndReleasesWhatItOpened() {
        _api.OpenDeviceErrors.Enqueue(2);
        IOException refused = Assert.Throws<IOException>(Open);
        Assert.Equal("Failed to open WinUSB device at " + Path + " (error 2).", refused.Message);

        _api.InitializeError = 31;
        IOException unbound = Assert.Throws<IOException>(Open);
        Assert.Equal("WinUsb_Initialize failed for " + Path + " (error 31).", unbound.Message);
        Assert.Equal(1, _api.Devices.Last().Releases);
    }

    [Theory]
    [InlineData(5)]  // ERROR_ACCESS_DENIED
    [InlineData(32)] // ERROR_SHARING_VIOLATION
    public void Open_RefusedBecauseAnotherProcessHasTheHub_SaysWhichProcessesDo(int error) {
        _api.OpenDeviceErrors.Enqueue(error);

        IOException refused = Assert.Throws<IOException>(Open);

        Assert.Equal(
            "Failed to open WinUSB device at " + Path + " (error " + error + "). Another process has the Uni Hub open: OpenRGB, L-Connect 1, or FanControl's own app or service while they hand over to each other. Only one can drive it at a time.",
            refused.Message);
    }

    [Theory]
    [InlineData("OpenDevice", 0)]
    [InlineData("Initialize", 1)]
    [InlineData("SetPipeTransferTimeout interface0 0x00", 1)]
    public void Open_GivenUpOnDuringAStep_MakesNoFurtherCall_AndReleasesWhatItOpened(string blocked, int interfaces) {
        using var abandonment = new CancellationTokenSource();
        _api.OnCall = call => {
            if (call.StartsWith(blocked, StringComparison.Ordinal)) {
                abandonment.Cancel();
            }
        };

        Assert.Throws<OperationCanceledException>(
            () => WinUsbControlTransport.Open(Path, _log, _api, _gate, abandonment.Token));

        Assert.StartsWith(blocked, _api.Calls.Last(), StringComparison.Ordinal);
        Assert.Equal(1, _api.Devices[0].Releases);
        Assert.Equal(interfaces, _api.Interfaces.Count);
        Assert.All(_api.Interfaces, handle => Assert.Equal(1, handle.Releases));
    }

    [Fact]
    public void Open_AlreadyGivenUpOn_OpensNothing() {
        Assert.Throws<OperationCanceledException>(
            () => WinUsbControlTransport.Open(Path, _log, _api, _gate, FakeDeviceCallRunner.Cancelled));

        Assert.Empty(_api.Calls);
    }

    [Fact]
    public void Open_RejectsMissingParts() {
        CancellationToken none = CancellationToken.None;
        Assert.Throws<ArgumentException>(() => WinUsbControlTransport.Open("", _log, _api, _gate, none));
        Assert.Throws<ArgumentNullException>(() => WinUsbControlTransport.Open(Path, null!, _api, _gate, none));
        Assert.Throws<ArgumentNullException>(() => WinUsbControlTransport.Open(Path, _log, null!, _gate, none));
        Assert.Throws<ArgumentNullException>(() => WinUsbControlTransport.Open(Path, _log, _api, null!, none));
    }

    [Fact]
    public void VendorWrite_SendsAVendorOutRequest_ToTheRegister_UnderTheCallBound() {
        using WinUsbControlTransport transport = Open();

        transport.VendorWrite(0x80, 0xE8A0, new byte[] { 0x6C, 0x07 });

        Assert.Equal("ControlTransfer interface0 0x40 0x80 0x0000 0xE8A0 2", _api.Calls.Last());
        (ushort index, byte[] data) = Assert.Single(_api.ControlWritten);
        Assert.Equal(0xE8A0, index);
        Assert.Equal(new byte[] { 0x6C, 0x07 }, data);
        Assert.Equal(1500, _calls.TimeoutOf("vendor write 0xE8A0 on " + Path));
    }

    [Fact]
    public void VendorRead_SendsAVendorInRequest_AndReturnsWhatArrived() {
        using WinUsbControlTransport transport = Open();
        _api.ControlResults.Enqueue((new byte[] { 0x57, 0x03 }, 0));
        _api.ControlResults.Enqueue((new byte[] { 0xE0, 0x50 }, 0));

        Assert.Equal(new byte[] { 0x57, 0x03 }, transport.VendorRead(0x81, 0xE800, 2));
        Assert.Equal("ControlTransfer interface0 0xC0 0x81 0x0000 0xE800 2", _api.Calls.Last());

        // A reply shorter than asked is returned as it came.
        Assert.Equal(new byte[] { 0xE0, 0x50 }, transport.VendorRead(0x81, 0xB500, 5));
    }

    [Fact]
    public void VendorWrite_TheDeviceTakingFewerBytes_Fails() {
        using WinUsbControlTransport transport = Open();
        _api.ControlResults.Enqueue((new byte[1], 0));

        IOException failure = Assert.Throws<IOException>(() => transport.VendorWrite(0x80, 0xE8A0, new byte[] { 0x6C, 0x07 }));

        Assert.Equal("vendor write 0xE8A0 took 1 of 2 bytes", failure.Message);
        Assert.False(transport.IsFaulted);
    }

    [Theory]
    [InlineData(2)]    // ERROR_FILE_NOT_FOUND
    [InlineData(6)]    // ERROR_INVALID_HANDLE
    [InlineData(22)]   // ERROR_BAD_COMMAND
    [InlineData(121)]  // ERROR_SEM_TIMEOUT
    [InlineData(433)]  // ERROR_NO_SUCH_DEVICE
    [InlineData(995)]  // ERROR_OPERATION_ABORTED
    [InlineData(1167)] // ERROR_DEVICE_NOT_CONNECTED
    [InlineData(4321)] // a code nothing expects
    public void AFailedTransfer_FaultsTheHandle(int error) {
        using WinUsbControlTransport transport = Open();
        _api.ControlResults.Enqueue((null, error));

        IOException failure = Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));

        Assert.Equal($"vendor read 0xE800 failed (error {error}); handle faulted for a reopen.", failure.Message);
        Assert.True(transport.IsFaulted);
        Assert.Equal(1, transport.Generation);
    }

    [Fact]
    public void AStall_IsTheDeviceRefusingThatRequest_AndLeavesTheHandle() {
        using WinUsbControlTransport transport = Open();
        _api.ControlResults.Enqueue((null, 31)); // ERROR_GEN_FAILURE

        IOException failure = Assert.Throws<IOException>(() => transport.VendorWrite(0x80, 0xE021, new byte[] { 0x31, 0xF0 }));

        Assert.Equal("vendor write 0xE021 failed (error 31); the device refused it.", failure.Message);
        Assert.False(transport.IsFaulted);
    }

    [Fact]
    public void ThreeStallsInARow_FaultTheHandle() {
        using WinUsbControlTransport transport = Open();
        _api.ControlResults.Enqueue((null, 31));
        _api.ControlResults.Enqueue((null, 31));
        _api.ControlResults.Enqueue((null, 31));

        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE802, 2));
        Assert.False(transport.IsFaulted);
        IOException third = Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE804, 2));

        Assert.Equal("vendor read 0xE804 failed (error 31, 3 in a row); handle faulted for a reopen.", third.Message);
        Assert.True(transport.IsFaulted);
    }

    [Fact]
    public void StallsWithATransferThroughBetweenThem_NeverFaultTheHandle() {
        using WinUsbControlTransport transport = Open();
        _api.ControlResults.Enqueue((null, 31));
        _api.ControlResults.Enqueue((null, 31));
        _api.ControlResults.Enqueue((new byte[] { 0x57, 0x03 }, 0));
        _api.ControlResults.Enqueue((null, 31));
        _api.ControlResults.Enqueue((null, 31));

        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        _ = transport.VendorRead(0x81, 0xE800, 2);
        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));

        Assert.False(transport.IsFaulted);
    }

    [Fact]
    public void AStallRun_StartsAgain_OnTheReopenedHandle() {
        using WinUsbControlTransport transport = Open();
        _api.ControlResults.Enqueue((null, 31));
        _api.ControlResults.Enqueue((null, 31));
        _api.ControlResults.Enqueue((null, 22));
        _api.ControlResults.Enqueue((null, 31));
        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        Assert.True(transport.IsFaulted);

        IOException failure = Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2)); // reopens, then stalls

        Assert.Equal("vendor read 0xE800 failed (error 31); the device refused it.", failure.Message);
        Assert.False(transport.IsFaulted);
    }

    [Fact]
    public void ATransferOutlivingItsBound_CancelsPendingIo_AndFaults() {
        using WinUsbControlTransport transport = Open();
        _calls.TimesOut = operation => operation.StartsWith("vendor read", StringComparison.Ordinal);

        IOException failure = Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));

        Assert.Equal(
            "vendor read 0xE800 did not return within 1500 ms; pending I/O cancelled; device unresponsive, handle faulted.",
            failure.Message);
        Assert.Contains("CancelPendingIo device0", _api.Calls);
        Assert.True(transport.IsFaulted);
    }

    // A transfer given up on before its thread ran it makes no control transfer when the thread gets
    // to it late, so nothing goes to the device after the caller has moved on.
    [Fact]
    public void ATransferGivenUpOnBeforeItStarted_MakesNoControlTransfer_WhenItRunsLate() {
        using WinUsbControlTransport transport = Open();
        _calls.TimesOut = operation => operation.StartsWith("vendor read", StringComparison.Ordinal);
        Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        int calls = _api.Calls.Count;

        Assert.Throws<OperationCanceledException>(() => Assert.Single(_calls.Abandoned)(FakeDeviceCallRunner.Cancelled));

        Assert.Equal(calls, _api.Calls.Count);
    }

    [Fact]
    public void ATransferOutlivingItsBound_WhoseCancelFails_SaysSo() {
        using WinUsbControlTransport transport = Open();
        _calls.TimesOut = operation => operation.StartsWith("vendor read", StringComparison.Ordinal);
        _api.CancelError = 1168;

        IOException failure = Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));

        Assert.Contains("cancel of pending I/O failed (error 1168)", failure.Message);
    }

    [Fact]
    public void AFaultedHandle_IsReopenedByTheNextTransfer_ReleasingTheStaleHandles() {
        using WinUsbControlTransport transport = Open();
        Fault(transport);

        transport.VendorWrite(0x80, 0xE021, new byte[] { 0x31, 0xF0 });

        Assert.Equal(1, _api.Interfaces[0].Releases);
        Assert.Equal(1, _api.Devices[0].Releases);
        Assert.Equal(2, OpenCount);
        Assert.False(transport.IsFaulted);
        Assert.Equal("ControlTransfer interface1 0x40 0x80 0x0000 0xE021 2", _api.Calls.Last());
        Assert.Equal("  reopened " + Path + " after 1 faulted transfer(s)", Assert.Single(_log.Messages));
    }

    [Fact]
    public void AReopenThatFails_IsRetriedOnTheBackoff_NotOnEveryTransfer() {
        using WinUsbControlTransport transport = Open();
        Fault(transport);
        _api.OpenDeviceErrors.Enqueue(2);

        IOException failure = Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        Assert.Equal(
            "vendor read 0xE800 skipped: reopen of " + Path + " failed: Failed to open WinUSB device at " + Path + " (error 2).",
            failure.Message);

        _clock.NowMilliseconds += 400;
        IOException skipped = Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        Assert.Equal("vendor read 0xE800 skipped: WinUSB handle faulted, reopen pending.", skipped.Message);
        Assert.Equal(2, OpenCount);

        _clock.NowMilliseconds = DoublingBackoff.DeviceFirstGapMilliseconds;
        _ = transport.VendorRead(0x81, 0xE800, 2);
        Assert.Equal(3, OpenCount);
    }

    [Fact]
    public void AReopenOutlivingItsBound_StaysFaulted() {
        using WinUsbControlTransport transport = Open();
        Fault(transport);
        _calls.TimesOut = operation => operation.StartsWith("reopen", StringComparison.Ordinal);

        IOException failure = Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));

        Assert.Equal(
            "vendor read 0xE800 skipped: reopen of " + Path + " timed out after 2000 ms; device not answering Windows, handle still faulted.",
            failure.Message);
        Assert.True(transport.IsFaulted);
    }

    [Fact]
    public void TheHidAndPipeCalls_AreNotSupported() {
        using WinUsbControlTransport transport = Open();

        Assert.Throws<NotSupportedException>(() => transport.Write(new byte[] { 1 }));
        Assert.Throws<NotSupportedException>(() => transport.SetFeature(new byte[] { 1 }));
        Assert.Throws<NotSupportedException>(() => transport.GetInputReport(0, 65));
        Assert.Throws<NotSupportedException>(() => transport.Read(64));
    }

    [Fact]
    public void TheVendorCalls_RejectBadArguments() {
        using WinUsbControlTransport transport = Open();

        Assert.Throws<ArgumentNullException>(() => transport.VendorWrite(0x80, 0xE021, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => transport.VendorRead(0x81, 0xE800, 0));
    }

    [Fact]
    public void Dispose_ReleasesBothHandles_Once() {
        WinUsbControlTransport transport = Open();

        transport.Dispose();
        transport.Dispose();

        Assert.Equal(1, _api.Interfaces[0].Releases);
        Assert.Equal(1, _api.Devices[0].Releases);
    }

    [Fact]
    public void Dispose_WhoseCloseThrows_IsLogged_NeverThrown_AndStillReleasesTheDevice() {
        WinUsbControlTransport transport = Open();
        _api.Interfaces[0].ReleaseFailure = new InvalidOperationException("free refused");

        transport.Dispose();

        Assert.Equal(
            "  close of " + Path + " failed: InvalidOperationException: free refused; handles left for Windows to reclaim",
            Assert.Single(_log.Messages));
        Assert.Equal(1, _api.Devices[0].Releases);
    }

    [Fact]
    public void Dispose_OutlivingItsBound_IsLogged_NotThrown() {
        WinUsbControlTransport transport = Open();
        _calls.TimesOut = operation => operation.StartsWith("close", StringComparison.Ordinal);

        transport.Dispose();

        Assert.Equal("  close of " + Path + " timed out after 2000 ms; handles left for Windows to reclaim", Assert.Single(_log.Messages));
    }

    // ---------- log volume (operational-awareness.md, "Log Volume") ----------

    // A hub that opens but times out on its first transfer every time, offered one a second for a
    // day: reopened at every transfer, as the other transports are, and logged once.
    [Fact]
    public void LogVolume_AHubThatReopensAndFailsAgain_AllDay_LogsItsFirstThreeReopens() {
        using WinUsbControlTransport transport = Open();
        _api.ControlFailureFor = _ => FakeWinUsbApi.ErrorSemTimeout;
        for (int second = 0; second < LongRun.Day; second++) {
            _clock.NowMilliseconds += 1000;
            Assert.Throws<IOException>(() => transport.VendorRead(0x81, 0xE800, 2));
        }

        Assert.Equal(LongRun.Day, OpenCount);
        Assert.Equal(Enumerable.Repeat("  reopened " + Path + " after 1 faulted transfer(s)", ReopenSchedule.LoggedPerHour), _log.Messages);
    }
}
