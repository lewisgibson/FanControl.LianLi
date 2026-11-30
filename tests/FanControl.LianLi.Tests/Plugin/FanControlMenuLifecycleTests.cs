#if ENABLE_LIGHTING && WINDOWS
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Input;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using FanControl.LianLi.Tests.Transport;
using Xunit;

namespace FanControl {
    internal sealed partial class App {
        public object? Dispatcher { get; set; }
        public object? MainWindow { get; set; }
        public event EventHandler? Activated;
        public void ActivateWindow() => Activated?.Invoke(this, EventArgs.Empty);
    }
}

namespace FanControl.LianLi.Tests.Plugin {
    [Collection("WPF desktop")]
    public sealed class FanControlMenuLifecycleTests {
        [WindowsFact]
        public void BothHostMenuLifecyclesReleaseTheRealButtonAndShortcut() {
            ExceptionDispatchInfo? error = null;
            var thread = new Thread(() => {
                try {
                    Exercise(new WindowService());
                    Exercise(null);
                    ExercisePartialHostContracts();
                } catch (Exception ex) {
                    error = ExceptionDispatchInfo.Capture(ex);
                }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
            error?.Throw();
        }

        private static void Exercise(WindowService? service) {
            var dispatcher = new QueueDispatcher();
            var app = new global::FanControl.App(new object(), service) { Dispatcher = dispatcher };
            var logger = new FakeLogger();
            int opened = 0;
            using var menu = Assert.IsType<FanControlRgbMenu>(FanControlRgbMenu.Start(app, () => opened++, logger));
            dispatcher.Run();
            var window = new MenuWindow();
            app.MainWindow = window;
            var original = new Button { FontSize = 19, Tag = MenuIcon.Existing };
            window.Popup.PopupContent.Children.Add(original);
            if (service is null) {
                app.ActivateWindow();
            } else {
                service.Attached!();
            }
            var button = Assert.IsType<Button>(window.Popup.PopupContent.Children[0]);
            Assert.Equal(original.FontSize, button.FontSize);
            Assert.Equal(MenuIcon.Palette, button.Tag);
            var key = Assert.IsType<KeyBinding>(Assert.Single(window.InputBindings.Cast<object>()));
            Assert.Equal(Key.F9, key.Key);
            Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, key.Modifiers);
            key.Command.Execute(null);
            Assert.Equal(1, opened);
            Assert.False(window.Popup.IsPopupOpen);
            if (service != null) {
                service.Detached!();
                Assert.Empty(window.InputBindings);
                service.Attached!();
            }
            menu.Dispose();
            dispatcher.Run();
            app.ActivateWindow();
            Assert.Empty(window.InputBindings);
            Assert.Same(original, Assert.Single(window.Popup.PopupContent.Children));
            Assert.True(service?.Released ?? true);
            Assert.DoesNotContain(logger.Messages, m => m.StartsWith("FanControl RGB editor menu:", StringComparison.Ordinal));
        }

        [WindowsFact]
        public void HostDispatcherChangesFailLocallyAndAPendingAttachCanBeCancelled() {
            var app = new global::FanControl.App(new object());
            var log = new FakeLogger();
            Assert.Throws<InvalidOperationException>(() => FanControlRgbMenu.Start(app, () => { }, log));
            app.Dispatcher = new object();
            Assert.Throws<MissingMethodException>(() => FanControlRgbMenu.Start(app, () => { }, log));
            var dispatcher = new QueueDispatcher();
            app.Dispatcher = dispatcher;
            var menu = Assert.IsType<FanControlRgbMenu>(FanControlRgbMenu.Start(app, () => throw new FormatException("editor unavailable"), log));
            menu.Execute(null);
            Assert.Contains(log.Messages, line => line.Contains("editor unavailable", StringComparison.Ordinal));
            menu.Dispose();
            dispatcher.Run();
            menu.Attach();
            Assert.False(menu.CanExecute(null));
        }

        private enum MenuIcon { Existing, Palette }

        private static void ExercisePartialHostContracts() {
            var log = new FakeLogger();
            var desktop = new ChangingHost();
            var window = new ChangingWindow();
            desktop.MainWindow = new object();
            using var menu = new FanControlRgbMenu(desktop, action => action(), () => new Button(), () => { }, log);
            menu.Subscribe(); // Older hosts may lack both window-service and activation contracts.
            desktop.MainWindow = window;
            menu.Attach();
            var original = Assert.Single(window.InputBindings.Cast<object>());
            window.InputBindings = new ArrayList();
            window.Popup = new PopupWithoutPanel();
            menu.Attach();
            Assert.NotSame(original, Assert.Single(window.InputBindings.Cast<object>()));
            window.Popup = new PopupWithUnsupportedContent();
            menu.Attach();
            menu.CanExecuteChanged += EventArgsHandler;
            menu.CanExecuteChanged -= EventArgsHandler;
            var nested = new global::FanControl.App(new object(), new DecliningService()) { MainWindow = window };
            using var fallback = new FanControlRgbMenu(nested, action => action(), () => new object(), () => { }, log);
            window.Popup = new PopupBox();
            fallback.Subscribe();
            Assert.Contains(log.Messages, line => line.Contains("Content", StringComparison.Ordinal));
            using var noApi = new FanControlRgbMenu(new OldDesktop(), action => action(), () => new Button(), () => { }, log);
            noApi.Subscribe();
        }

        private static void EventArgsHandler(object? sender, EventArgs args) { }

        private sealed class DecliningService {
            public IDisposable? SubscribeToMainWindow(Action attach, Action detach) => null;
        }

        private sealed class ChangingHost { public object? MainWindow { get; set; } }
        private sealed class OldDesktop {
            private readonly object _bootstrap = new object();
            public object MainWindow => _bootstrap;
        }
        private sealed class ChangingWindow {
            public object? Popup { get; set; }
            public ArrayList InputBindings { get; set; } = new();
            public object? FindName(string name) => Popup;
        }
        private sealed class PopupWithoutPanel { }
        private sealed class PopupWithUnsupportedContent { public object PopupContent { get; } = new object(); }
        private sealed class QueueDispatcher {
            private readonly Queue<Action> _actions = new();
            public void InvokeAsync(Action action) => _actions.Enqueue(action);
            public void Run() {
                while (_actions.TryDequeue(out Action? action)) {
                    action();
                }
            }
        }

        private sealed class WindowService : IDisposable {
            public Action? Attached { get; private set; }
            public Action? Detached { get; private set; }
            public bool Released { get; private set; }
            public WindowService SubscribeToMainWindow(Action attached, Action detached) {
                Attached = attached;
                Detached = detached;
                attached();
                return this;
            }
            public void Dispose() => Released = true;
        }

        private sealed class MenuWindow {
            public ArrayList InputBindings { get; } = new();
            public PopupBox Popup { get; } = new();
            public PopupBox? FindName(string name) => name == "MenuPopupBox" ? Popup : null;
        }

        private sealed class PopupBox {
            public MenuPanel PopupContent { get; } = new();
            public bool IsPopupOpen { get; set; } = true;
        }

        private sealed class MenuPanel {
            public ArrayList Children { get; } = new();
        }
    }
}
#endif
