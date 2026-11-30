using System;
using System.IO;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

public sealed class HardwareSessionTests {
    [WindowsFact]
    public void WindowsOwnerReleasesOnlyAfterTheLastOperationEvenFromAnotherSessionObject() {
        string name = HardwareSession.Name + ".test." + Guid.NewGuid().ToString("N");
        var owner = new HardwareSession(() => HardwareSession.Open(name));
        var contender = new HardwareSession(() => HardwareSession.Open(name));
        var log = new FakeLogger();
        try {
            Assert.True(owner.TryStart(log));
            Assert.False(contender.TryStart(log));
            Assert.True(owner.TryStart(log));
            var releaseFirst = owner.Hold();
            var releaseSecond = owner.Hold();
            owner.Stop();
            Assert.Throws<IOException>(() => owner.Hold());
            Assert.False(owner.TryStart(log));
            releaseFirst();
            Assert.False(contender.TryStart(log));
            releaseSecond();
            Assert.True(contender.TryStart(log));
            Assert.False(owner.TryStart(log));
        } finally {
            owner.Stop();
            contender.Stop();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConflictIsLoggedOnceAndUnexpectedFailuresReachTheCaller(bool denied) {
        Assert.Throws<ArgumentNullException>(() => new HardwareSession(null!));
        var log = new FakeLogger();
        var deniedSession = new HardwareSession(() => throw (denied ? new UnauthorizedAccessException() : new IOException()));
        Assert.False(deniedSession.TryStart(log));
        Assert.False(deniedSession.TryStart(log));
        Assert.Single(log.Messages);
        var failing = new HardwareSession(() => throw new InvalidOperationException());
        Assert.Throws<InvalidOperationException>(() => failing.TryStart(log));
    }
}
