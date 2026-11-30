#if ENABLE_LIGHTING
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace FanControl.LianLi.Plugin;

/// <summary>Uses the Windows desktop runtime already loaded by FanControl while keeping the plugin netstandard2.0.</summary>
internal sealed class WpfLightingView {
    private readonly object _window;
    private readonly Func<object, object?, object?> _showDialog;
    private readonly Dictionary<string, object> _named = new Dictionary<string, object>(StringComparer.Ordinal);

    public WpfLightingView(object? owner, Func<object, object?, object?>? showDialog = null) {
        _showDialog = showDialog ?? ShowModal;
        using Stream document = Require<Stream>(typeof(WpfLightingView).Assembly.GetManifestResourceStream("FanControl.LianLi.LightingEditor.xaml"), "LightingEditor.xaml");
        using var reader = new StreamReader(document);
        MethodInfo parse = Method(DesktopType("System.Windows.Markup.XamlReader, PresentationFramework"), "Parse", typeof(string));
        _window = Require<object>(parse.Invoke(null, new object[] { reader.ReadToEnd() }), "WPF XamlReader.Parse");
        if (owner != null) {
            Set(_window, "Owner", owner);
        }
        ApplyTheme(owner);
    }

    public static Type DesktopType(string name) => FindDesktopType(name) ?? throw new TypeLoadException(name);

    internal static Type? FindDesktopType(string name)
        => FindDesktopType(name, AppDomain.CurrentDomain.GetAssemblies(), Type.GetType);

    internal static Type? FindDesktopType(string name, IEnumerable<Assembly> loaded, Func<string, Type?> resolve) {
        int separator = name.IndexOf(',');
        string typeName = name.Substring(0, separator);
        string assemblyName = name.Substring(separator + 1).Trim();
        foreach (Assembly assembly in loaded) {
            if (string.Equals(assembly.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase)) {
                return assembly.GetType(typeName);
            }
        }

        Type? type = resolve(name);
        if (type is null && assemblyName == "System.Windows.Forms") {
            // The color picker may be the first Windows Forms consumer on the Framework host.
            type = resolve(name + ", Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
        }
        return type;
    }

    public object Element(string name) {
        if (!_named.TryGetValue(name, out object? control)) {
            control = Method(_window.GetType(), "FindName", typeof(string)).Invoke(_window, new object[] { name })
                ?? throw new InvalidOperationException("Missing editor control " + name);
            _named.Add(name, control);
        }
        return control;
    }

    public void Text(string name, string text) => Set(Element(name), "Text", text);
    public string Text(string name) => Get(Element(name), "Text") as string ?? string.Empty;
    public void Content(string name, string text) => Set(Element(name), "Content", text);
    public int Index(string name) => (int)(Get(Element(name), "SelectedIndex") ?? -1);
    public void Index(string name, int index) => Set(Element(name), "SelectedIndex", index);
    public bool Checked(string name) => Equals(Get(Element(name), "IsChecked"), true);
    public void Checked(string name, bool value) => Set(Element(name), "IsChecked", value);
    public void Choices(string name, IEnumerable choices) => Set(Element(name), "ItemsSource", choices);
    public void Enable(string name, bool enabled) => Set(Element(name), "IsEnabled", enabled);
    public void On(string name, string @event, Action handler) => Listen(Element(name), @event, (_, _) => handler());
    public void OnClosed(Action handler) => Listen(_window, "Closed", (_, _) => handler());
    public void OnClosing(Func<bool> canClose) => Listen(_window, "Closing", (_, args) => ((CancelEventArgs)args).Cancel = !canClose());

    internal bool Confirm(string message, string title) {
        Type messageBox = DesktopType("System.Windows.MessageBox, PresentationFramework");
        Type window = DesktopType("System.Windows.Window, PresentationFramework");
        Type buttons = DesktopType("System.Windows.MessageBoxButton, PresentationFramework");
        Type icon = DesktopType("System.Windows.MessageBoxImage, PresentationFramework");
        Type result = DesktopType("System.Windows.MessageBoxResult, PresentationFramework");
        object? answer = Method(messageBox, "Show", window, typeof(string), typeof(string), buttons, icon, result)
            .Invoke(null, new[] { _window, message, title, Enum.Parse(buttons, "YesNo"), Enum.Parse(icon, "Warning"), Enum.Parse(result, "No") });
        return Equals(answer, Enum.Parse(result, "Yes"));
    }
    public void Show() => _ = Method(_window.GetType(), "Show").Invoke(_window, null);
    public void Activate() => _ = Method(_window.GetType(), "Activate").Invoke(_window, null);
    public void Swatch(string hex) => Set(Element("Swatch"), "Background", Brush(hex));

    public string? ChooseFile(bool save, string filter, string extension) {
        string typeName = save ? "Microsoft.Win32.SaveFileDialog" : "Microsoft.Win32.OpenFileDialog";
        Type dialogType = DesktopType(typeName + ", PresentationFramework");
        object dialog = Instance(dialogType);
        Set(dialog, "DefaultExt", extension);
        Set(dialog, "Filter", filter);
        return Equals(_showDialog(dialog, _window), true) ? Require<string>(Get(dialog, "FileName"), "FileName") : null;
    }

    public string? ChooseProfilePath(bool save) => ChooseFile(save, "Lian Li RGB + LCD|*" + LightingPortableProfile.Extension, LightingPortableProfile.Extension);

    public int? ChooseColor(int[] palette) {
        using var dialog = Require<IDisposable>(Instance(DesktopType("System.Windows.Forms.ColorDialog, System.Windows.Forms")), "ColorDialog");
        Set(dialog, "FullOpen", true);
        Set(dialog, "CustomColors", palette);
        if (!string.Equals(_showDialog(dialog, null)?.ToString(), "OK", StringComparison.Ordinal)) {
            return null;
        }
        object color = Require<object>(Get(dialog, "Color"), "Color");
        return Require<int>(Method(color.GetType(), "ToArgb").Invoke(color, null), "ToArgb");
    }

    internal static object? ShowModal(object dialog, object? owner) => owner is null
        ? Method(dialog.GetType(), "ShowDialog").Invoke(dialog, null)
        : Method(dialog.GetType(), "ShowDialog", DesktopType("System.Windows.Window, PresentationFramework")).Invoke(dialog, new[] { owner });

    private static object Instance(Type type, params object[] args) => Require<object>(Activator.CreateInstance(type, args), type.Name);

    internal static T Require<T>(object? value, string member) => value is T result ? result : throw new MissingMemberException(member);

    internal static MethodInfo Method(Type type, string name, params Type[] arguments)
        => type.GetMethod(name, arguments) ?? throw new MissingMethodException(type.FullName, name);

    public static object CreateTimer(TimeSpan delay, Action tick) {
        object timer = Instance(DesktopType("System.Windows.Threading.DispatcherTimer, WindowsBase"));
        Set(timer, "Interval", delay);
        Listen(timer, "Tick", (_, _) => tick());
        return timer;
    }

    public static void TimerEnabled(object timer, bool enabled) => Set(timer, "IsEnabled", enabled);

    public void PreviewImage(byte[] jpeg) {
        object image = Instance(DesktopType("System.Windows.Media.Imaging.BitmapImage, PresentationCore"));
        using var stream = new MemoryStream(jpeg);
        _ = Method(image.GetType(), "BeginInit").Invoke(image, null);
        PropertyInfo cache = Property(image.GetType(), "CacheOption");
        cache.SetValue(image, Enum.Parse(cache.PropertyType, "OnLoad"));
        Set(image, "StreamSource", stream);
        _ = Method(image.GetType(), "EndInit").Invoke(image, null);
        Set(Element("LcdImage"), "Source", image);
    }

    public void RgbFrame(byte[] rows) {
        Type bitmap = DesktopType("System.Windows.Media.Imaging.BitmapSource, PresentationCore");
        Type format = DesktopType("System.Windows.Media.PixelFormat, PresentationCore");
        Type palette = DesktopType("System.Windows.Media.Imaging.BitmapPalette, PresentationCore");
        Type formats = DesktopType("System.Windows.Media.PixelFormats, PresentationCore");
        MethodInfo create = Method(bitmap, "Create", typeof(int), typeof(int), typeof(double), typeof(double), format, palette, typeof(Array), typeof(int));
        Set(Element("RgbImage"), "Source", create.Invoke(null, new object?[] { rows.Length / 6, 2, 96d, 96d,
            Property(formats, "Rgb24").GetValue(null), null, rows, rows.Length / 2 }));
    }

    internal static Action Listen(object target, string name, Action<object?, EventArgs> action) {
        EventInfo trigger = target.GetType().GetEvent(name) ?? throw new MissingMemberException(name);
        Type type = Require<Type>(trigger.EventHandlerType, name);
        var handler = Delegate.CreateDelegate(type, action.Target, action.Method);
        trigger.AddEventHandler(target, handler);
        return () => trigger.RemoveEventHandler(target, handler);
    }

    internal static object? Get(object target, string name) => target.GetType().GetProperty(name)?.GetValue(target);

    internal static PropertyInfo Property(Type type, string name) => type.GetProperty(name) ?? throw new MissingMemberException(type.FullName, name);

    internal static void Set(object target, string name, object? value) => Property(target.GetType(), name).SetValue(target, value);

    public void Visible(string name, bool visible) {
        object control = Element(name);
        PropertyInfo visibility = Property(control.GetType(), "Visibility");
        visibility.SetValue(control, Enum.Parse(visibility.PropertyType, visible ? "Visible" : "Collapsed"));
    }

    private void ApplyTheme(object? owner) {
        var resources = Require<IDictionary>(Get(_window, "Resources"), "Window.Resources");
        bool dark = SystemDark(FindDesktopType("Microsoft.Win32.Registry, Microsoft.Win32.Registry"), typeof(object).Assembly);
        if (FindBrush(owner, "MaterialDesign.Brush.Background") is object hostBackground
            && Get(hostBackground, "Color")?.ToString() is string argb && argb.Length == 9) {
            int color = LightingColorValue(argb);
            dark = ((color >> 16) & 255) * 3 + ((color >> 8) & 255) * 6 + (color & 255) < 1280;
        }
        resources["EditorBackground"] = Brush(dark ? "#171B20" : "#F0F3F7");
        resources["EditorSurface"] = Brush(dark ? "#20262D" : "#FFFFFF");
        resources["EditorField"] = Brush(dark ? "#262E37" : "#F5F7FA");
        resources["EditorOutline"] = Brush(dark ? "#36424C" : "#CDD5DF");
        resources["EditorHover"] = Brush(dark ? "#343F4C" : "#E5EBF3");
        resources["EditorMuted"] = Brush(dark ? "#AAB8C8" : "#596575");
        AssignBrush(resources, owner, "EditorText", "MaterialDesign.Brush.Foreground", dark ? "#E5EAF4" : "#172033");
        AssignBrush(resources, owner, "EditorAccent", "MaterialDesign.Brush.Primary", dark ? "#396487" : "#365F83");
        Listen(_window, "SourceInitialized", (_, _) => ApplyTitleBar(dark));
    }

    internal static bool SystemDark(Type? registry, Assembly coreLibrary) {
        // Registry lives in mscorlib on the classic FanControl host.
        registry ??= coreLibrary.GetType("Microsoft.Win32.Registry");
        return Equals(registry?.GetMethod("GetValue", new[] { typeof(string), typeof(string), typeof(object) })?.Invoke(null, new object[] {
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1,
        }), 0);
    }

    private void ApplyTitleBar(bool dark) {
        var helper = Instance(DesktopType("System.Windows.Interop.WindowInteropHelper, PresentationFramework"), _window);
        IntPtr handle = Require<IntPtr>(Get(helper, "Handle"), "WindowInteropHelper.Handle");
        int value = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, 20, ref value, sizeof(int));
    }

    private static int LightingColorValue(string argb) => Devices.LightingColor.Parse(argb.Substring(3));

    private static object? FindBrush(object? owner, string key)
        => owner is null ? null : Method(owner.GetType(), "TryFindResource", typeof(object)).Invoke(owner, new object[] { key });

    private static void AssignBrush(IDictionary resources, object? owner, string key, string hostKey, string fallback) {
        object? brush = FindBrush(owner, hostKey);
        resources[key] = brush ?? Brush(fallback);
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    internal static object Brush(string hex) {
        var converter = Require<TypeConverter>(Instance(DesktopType("System.Windows.Media.BrushConverter, PresentationCore")), "BrushConverter");
        return Require<object>(converter.ConvertFromInvariantString(hex), "BrushConverter.ConvertFromInvariantString");
    }
}
#endif
