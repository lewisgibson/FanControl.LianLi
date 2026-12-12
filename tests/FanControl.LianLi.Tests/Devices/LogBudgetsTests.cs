using System;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Devices;

/// <summary>The process's hourly budgets, kept by what they are about so they outlive a refresh.</summary>
public sealed class LogBudgetsTests {
    private readonly FakeClock _clock = new FakeClock();

    [Fact]
    public void AKey_GivesTheSameBudgetEveryTime_AndAnotherKeyItsOwn() {
        var budgets = new LogBudgets();

        RepeatWindow first = budgets.Window("C0 reconnects", _clock);
        Assert.Same(first, budgets.Window("C0 reconnects", new FakeClock()));
        Assert.NotSame(first, budgets.Window("C1 reconnects", _clock));
    }

    // A budget of one an hour, kept by its key like the others: a second ask in the hour is told no.
    [Fact]
    public void AKeyWithItsOwnCount_LogsThatManyAnHour() {
        var budgets = new LogBudgets();

        Assert.True(budgets.Window("lighting given up a1", _clock, 1).IsLogged());
        Assert.False(budgets.Window("lighting given up a1", _clock, 1).IsLogged());
        Assert.True(budgets.Window("lighting given up a2", _clock, 1).IsLogged());
    }

    [Fact]
    public void WindowOf_WithoutBudgets_GivesABudgetOfItsOwnEachTime() {
        var budgets = new LogBudgets();

        Assert.NotSame(LogBudgets.WindowOf(null, "C0", _clock), LogBudgets.WindowOf(null, "C0", _clock));
        Assert.Same(LogBudgets.WindowOf(budgets, "C0", _clock), LogBudgets.WindowOf(budgets, "C0", _clock));
    }

    // A bug that made a key per tick costs memory only up to the cap: a key past it gets a budget
    // that is not kept.
    [Fact]
    public void PastTheMaximum_ANewKeysBudgetIsNotKept() {
        var budgets = new LogBudgets();
        for (int i = 0; i < LogBudgets.MaximumKept; i++) {
            _ = budgets.Window("key " + i.ToString(System.Globalization.CultureInfo.InvariantCulture), _clock);
        }

        Assert.NotSame(budgets.Window("one more", _clock), budgets.Window("one more", _clock));
        Assert.Same(budgets.Window("key 0", _clock), budgets.Window("key 0", _clock));
    }

    [Fact]
    public void Window_RejectsMissingArguments() {
        var budgets = new LogBudgets();
        Assert.Throws<ArgumentNullException>(() => budgets.Window(null!, _clock));
        Assert.Throws<ArgumentNullException>(() => budgets.Window("C0", null!));
    }
}
