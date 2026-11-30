#if ENABLE_LIGHTING
using System;
using System.Collections;
using System.Linq;
using System.Windows.Input;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class FanControlRgbMenuTests {
    [Fact]
    public void MenuRequiresAllDependenciesBeforeSubscribingToTheDesktop() {
        var desktop = new Desktop();
        var log = new FakeLogger();
        static void Post(Action action) => action();
        static object Make() => new Button();
        static void Open() { }
        Assert.Throws<ArgumentNullException>(() => new FanControlRgbMenu(null!, Post, Make, Open, log));
        Assert.Throws<ArgumentNullException>(() => new FanControlRgbMenu(desktop, null!, Make, Open, log));
        Assert.Throws<ArgumentNullException>(() => new FanControlRgbMenu(desktop, Post, null!, Open, log));
        Assert.Throws<ArgumentNullException>(() => new FanControlRgbMenu(desktop, Post, Make, null!, log));
        Assert.Throws<ArgumentNullException>(() => new FanControlRgbMenu(desktop, Post, Make, Open, null!));
    }

    [Fact]
    public void AddsOneButtonAndOpensTheEditorWithoutChangingTheOtherMenuItems() {
        var application = new Desktop();
        var original = new object();
        application.MainWindow.Popup.PopupContent.Children.Add(original);
        var button = new Button();
        int launches = 0;
        using var hook = new FanControlRgbMenu(application, callback => callback(), () => button, () => launches++, new FakeLogger());
        hook.Attach();
        hook.Attach();

        Assert.Equal("Lian Li RGB & LCD", button.Content);
        Assert.Equal(FanControlRgbMenu.ButtonName, button.Name);
        Assert.Collection(application.MainWindow.Popup.PopupContent.Children.Cast<object>(), item => Assert.Same(button, item), item => Assert.Same(original, item));
        ICommand command = Assert.IsAssignableFrom<ICommand>(button.Command);
        Assert.True(command.CanExecute(null));
        command.Execute(null);
        Assert.False(application.MainWindow.Popup.IsPopupOpen);
        Assert.Equal(1, launches);

        hook.Dispose();
        Assert.False(command.CanExecute(null));
        command.Execute(null);
        Assert.Equal(1, launches);
        Assert.Same(original, Assert.Single(application.MainWindow.Popup.PopupContent.Children));
    }

    [Fact]
    public void IncompatibleHostAndHeadlessModeDoNotInstallTheHook() {
        var log = new FakeLogger();
        Assert.Null(FanControlRgbMenu.Start(null, () => { }, log));
        Assert.Null(FanControlRgbMenu.Start(new Desktop(), () => { }, log));
    }

    [Fact]
    public void ReplacingTheDesktopWindowMovesTheButtonAndKeepExistingItemsIntact() {
        var application = new Desktop();
        Window original = application.MainWindow;
        var oldItem = new object();
        original.Popup.PopupContent.Children.Add(oldItem);
        using var hook = new FanControlRgbMenu(application, callback => callback(), () => new Button(), () => { }, new FakeLogger());
        hook.Attach();
        application.MainWindow = new Window();
        var newItem = new object();
        application.MainWindow.Popup.PopupContent.Children.Add(newItem);
        hook.Attach();
        hook.Attach();

        Assert.Same(oldItem, Assert.Single(original.Popup.PopupContent.Children));
        Assert.Collection(application.MainWindow.Popup.PopupContent.Children.Cast<object>(),
            item => Assert.IsType<Button>(item), item => Assert.Same(newItem, item));
    }

    private sealed class Desktop {
        public Window MainWindow { get; set; } = new Window();
    }

    private sealed class Window {
        public MenuPopup Popup { get; } = new MenuPopup();
        public MenuPopup? FindName(string name) => name == "MenuPopupBox" ? Popup : null;
    }

    private sealed class MenuPopup {
        public MenuPanel PopupContent { get; } = new MenuPanel();
        public bool IsPopupOpen { get; set; } = true;
    }

    private sealed class MenuPanel {
        public ArrayList Children { get; } = new ArrayList();
    }

    private sealed class Button {
        public object? Content { get; set; }
        public string? Name { get; set; }
        public ICommand? Command { get; set; }
    }
}
#endif
