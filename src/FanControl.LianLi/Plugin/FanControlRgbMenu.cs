#if ENABLE_LIGHTING
using System;
using System.Collections;
using System.Reflection;
using System.Threading;
using System.Windows.Input;
using FanControl.LianLi.Logging;

namespace FanControl.LianLi.Plugin;

/// <summary>Keeps a single Lighting editor button in a compatible FanControl desktop menu.</summary>
internal sealed class FanControlRgbMenu : IDisposable, ICommand {
    internal const string ButtonName = "LianLiRgbEditorButton";
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly object _application;
    private readonly Action<Action> _post;
    private readonly Func<object> _createButton;
    private readonly Action _openEditor;
    private readonly ILog _log;
    private IDisposable? _subscription;
    private Action? _unsubscribeActivated;
    private IList? _children;
    private IList? _shortcuts;
    private object? _shortcut;
    private object? _button;
    private object? _popup;
    private object? _window;
    private int _disposed;

    internal FanControlRgbMenu(object application, Action<Action> post, Func<object> createButton, Action openEditor, ILog log) {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _post = post ?? throw new ArgumentNullException(nameof(post));
        _createButton = createButton ?? throw new ArgumentNullException(nameof(createButton));
        _openEditor = openEditor ?? throw new ArgumentNullException(nameof(openEditor));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>Attach on the WPF dispatcher without blocking FanControl's sensor loop.</summary>
    public static FanControlRgbMenu? Start(object? application, Action openEditor, ILog log) {
        if (application is null || application.GetType().FullName != "FanControl.App") {
            return null;
        }

        object dispatcher = Property(application, "Dispatcher") ?? throw new InvalidOperationException("The FanControl UI dispatcher is unavailable.");
        MethodInfo invoke = dispatcher.GetType().GetMethod("InvokeAsync", new[] { typeof(Action) })
            ?? throw new MissingMethodException("The FanControl UI dispatcher has no action overload.");
        var menu = new FanControlRgbMenu(application, callback => invoke.Invoke(dispatcher, new object[] { callback }), NewButton, openEditor, log);
        menu.Post(menu.Subscribe);
        return menu;
    }

    internal void Subscribe() {
        if (Volatile.Read(ref _disposed) != 0) {
            return;
        }

        object? bootstrap = _application.GetType().GetField("_bootstrap", PrivateInstance)?.GetValue(_application);
        object? service = bootstrap?.GetType().GetField("_mainWindowService", PrivateInstance)?.GetValue(bootstrap);
        MethodInfo? subscribe = service?.GetType().GetMethod("SubscribeToMainWindow", new[] { typeof(Action), typeof(Action) });
        if (subscribe != null) {
            object[] callbacks = { (Action)AttachSafely, (Action)DetachSafely };
            Guard(() => _subscription = subscribe.Invoke(service, callbacks) as IDisposable);
        }
        if (_subscription is null) {
            Guard(() => _unsubscribeActivated = WpfLightingView.Listen(_application, "Activated", OnActivated));
            AttachSafely();
        }
    }

    private void OnActivated(object? sender, EventArgs args) => AttachSafely();
    private void AttachSafely() => Guard(Attach);
    private void DetachSafely() => Guard(Detach);

    internal void Attach() {
        if (Volatile.Read(ref _disposed) != 0) {
            return;
        }

        object? window = Property(_application, "MainWindow");
        if (window is null) {
            return;
        }
        if (!ReferenceEquals(_window, window)) {
            Detach();
            _window = window;
        } else if (_button != null) {
            return;
        }
        Guard(() => AddShortcut(window));
        object? popup = window.GetType().GetMethod("FindName")?.Invoke(window, new object[] { "MenuPopupBox" });
        object? panel = popup is null ? null : Property(popup, "PopupContent");
        if (panel is null || Property(panel, "Children") is not IList children) {
            return;
        }

        object button = _createButton();
        MatchMenuButton(children, button);
        WriteProperty(button, "Content", "Lian Li RGB & LCD");
        WriteProperty(button, "Name", ButtonName);
        WriteProperty(button, "Command", this);
        children.Insert(0, button);
        _children = children;
        _popup = popup;
        _button = button;
        _log.Write("FanControl RGB editor button added to the main menu.");
    }

    private void AddShortcut(object window) {
        if (Property(window, "InputBindings") is not IList bindings || ReferenceEquals(bindings, _shortcuts)) {
            return;
        }
        Type key = WpfLightingView.DesktopType("System.Windows.Input.Key, WindowsBase");
        Type modifiers = WpfLightingView.DesktopType("System.Windows.Input.ModifierKeys, WindowsBase");
        Type gesture = WpfLightingView.DesktopType("System.Windows.Input.KeyGesture, PresentationCore");
        Type binding = WpfLightingView.DesktopType("System.Windows.Input.KeyBinding, PresentationCore");
        object? value = Activator.CreateInstance(gesture, Enum.Parse(key, "F9"), Enum.Parse(modifiers, "Control, Shift"));
        object? shortcut = Activator.CreateInstance(binding, this, value);
        _ = bindings.Add(shortcut);
        _shortcuts?.Remove(_shortcut);
        _shortcuts = bindings;
        _shortcut = shortcut;
    }

    private static void MatchMenuButton(IList children, object button) {
        foreach (object item in children) {
            if (item.GetType() != button.GetType()) {
                continue;
            }
            foreach (string property in MenuProperties) {
                object? value = Property(item, property);
                if (value != null) {
                    WriteProperty(button, property, value);
                }
            }
            if (Property(item, "Tag") is Enum icon && Enum.IsDefined(icon.GetType(), "Palette")) {
                WriteProperty(button, "Tag", Enum.Parse(icon.GetType(), "Palette"));
            }
            return;
        }
    }

    private static readonly string[] MenuProperties = {
        "Style", "Template", "ContentTemplate", "FontFamily", "FontSize", "FontWeight", "Padding",
        "Margin", "Height", "MinHeight", "HorizontalAlignment", "HorizontalContentAlignment", "VerticalContentAlignment",
    };

    private static object NewButton() {
        Type buttonType = WpfLightingView.DesktopType("System.Windows.Controls.Button, PresentationFramework");
        return Activator.CreateInstance(buttonType)!; // This is the concrete WPF Button type.
    }

    private void Detach() {
        _children?.Remove(_button);
        _shortcuts?.Remove(_shortcut);
        _shortcut = null;
        _shortcuts = null;

        _button = null;
        _children = null;
        _popup = null;
        _window = null;
    }

    private void Post(Action action) {
        Action callback = () => Guard(action);
        Guard(() => _post(callback));
    }

    private void Guard(Action action) {
        try {
            action();
        }
#pragma warning disable CA1031 // A failure in this optional desktop hook must never escape to FanControl.
        catch (Exception ex) {
            _log.Write("FanControl RGB editor menu: " + (ex.InnerException ?? ex).Message);
        }
#pragma warning restore CA1031
    }

    private static object? Property(object target, string member) => target.GetType().GetProperty(member)?.GetValue(target);

    private static void WriteProperty(object target, string member, object value) {
        PropertyInfo property = target.GetType().GetProperty(member) ?? throw new MissingMemberException(member);
        property.SetValue(target, value);
    }

    /// <inheritdoc />
    public bool CanExecute(object? parameter) => Volatile.Read(ref _disposed) == 0;

    /// <inheritdoc />
    public event EventHandler? CanExecuteChanged {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public void Execute(object? parameter) {
        if (!CanExecute(parameter)) {
            return;
        }

        Guard(() => {
            _openEditor();
            _log.Write("FanControl RGB editor opened from the main menu.");
            if (_popup is object popup) {
                WriteProperty(popup, "IsPopupOpen", false);
            }
        });
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) {
            Post(() => {
                try {
                    _subscription?.Dispose();
                    _unsubscribeActivated?.Invoke();
                } finally {
                    _subscription = null;
                    _unsubscribeActivated = null;
                    Detach();
                }
            });
        }
    }
}
#endif
