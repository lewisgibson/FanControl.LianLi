using System;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>
/// How a wired controller notices its device came back: nothing while the handle is faulted, the
/// owed replay tried while the generation stands, and a reconnect counted against its log budget and
/// recorded only once the controller has set the device up again.
/// </summary>
public sealed class ReconnectSetupTests : IDisposable {
    private readonly FakeClock _clock = new FakeClock();
    private readonly FakeDeviceTransport _transport = new FakeDeviceTransport();

    public void Dispose() => _transport.Dispose();

    private ReconnectSetup NewSetup() => new ReconnectSetup(_transport, _clock, new RepeatWindow(_clock));

    [Fact]
    public void Constructor_RejectsMissingParts() {
        Assert.Throws<ArgumentNullException>(() => new ReconnectSetup(null!, _clock, new RepeatWindow(_clock)));
        Assert.Throws<ArgumentNullException>(() => new ReconnectSetup(_transport, null!, new RepeatWindow(_clock)));
        Assert.Throws<ArgumentNullException>(() => new ReconnectSetup(_transport, _clock, null!));
    }

    [Fact]
    public void NothingIsPending_UnderTheGenerationItWasSetUpUnder_OrWhileTheHandleIsFaulted() {
        _transport.Generation = 3;
        ReconnectSetup setup = NewSetup();
        Assert.Null(setup.Pending());

        _transport.Generation = 4;
        _transport.IsFaulted = true;
        Assert.Null(setup.Pending());

        _transport.IsFaulted = false;
        Assert.Equal(4, setup.Pending());
    }

    // A setup write that throws before Complete leaves the reconnect pending, so the next tick goes
    // through it again, and the replay owed to the same generation is not owed twice.
    [Fact]
    public void AReconnect_StaysPendingUntilCompleted_AndItsReplayIsOwedOnce() {
        ReconnectSetup setup = NewSetup();
        int runs = 0;
        setup.Register(() => {
            runs++;
            return false;
        });

        _transport.Generation = 1;
        Assert.Equal(1, setup.Pending());
        setup.Replay(1);
        Assert.Equal(1, setup.Pending());
        setup.Replay(1);
        Assert.Equal(1, runs);

        Assert.True(setup.Complete(1));
        Assert.Null(setup.Pending());
        Assert.Equal(1, runs);

        _clock.Advance(ChannelWriteDecision.RefreshInterval);
        Assert.Null(setup.Pending());
        Assert.Equal(2, runs);
    }

    [Fact]
    public void TheFirstThreeReconnectsInAnHour_AreLogged_AndTheFourthIsNot() {
        ReconnectSetup setup = NewSetup();
        for (int reconnect = 1; reconnect <= 3; reconnect++) {
            _transport.Generation = reconnect;
            Assert.Equal(reconnect, setup.Pending());
            Assert.True(setup.Complete(reconnect));
        }

        _transport.Generation = 4;
        Assert.False(setup.Complete(4));
    }

    [Fact]
    public void OweNow_OwesTheRegisteredWork_UnderTheCurrentGeneration() {
        ReconnectSetup setup = NewSetup();
        int runs = 0;
        setup.Register(() => {
            runs++;
            return true;
        });

        setup.OweNow();
        Assert.Null(setup.Pending());
        Assert.Null(setup.Pending());

        Assert.Equal(1, runs);
    }
}
