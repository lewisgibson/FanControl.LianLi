#if ENABLE_LIGHTING
using System;
using System.Reflection;

namespace FanControl.LianLi.Plugin;

/// <summary>Resolves the active in-process engine that registered this plugin, including the FanControl service.</summary>
internal sealed class FanControlLcdHostProvider {
    private readonly Func<Action?> _subscriptions;
    private Action? _lastOuter;
    private object? _wrapper;
    private FieldInfo? _forwardingEvent;
    private Delegate? _lastInner;
    private object? _engine;

    public FanControlLcdHostProvider(Func<Action?> subscriptions) => _subscriptions = subscriptions;

    // The public plugin event is wired only after Load. A close/reload can detach either level.
    // Check the two immutable delegates before reusing an engine. Never invoke a host event.
    public object? Current() {
        Action? outer = _subscriptions();
        if (!ReferenceEquals(_lastOuter, outer)) {
            _lastOuter = outer;
            _wrapper = Owner(outer, "FanControl.Domain.BackendProviders.Plugin.PluginBackendProvider", "Plugin3_RefreshRequested");
            _forwardingEvent = _wrapper?.GetType().GetField("RefreshRequested", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            _lastInner = null;
            _engine = null;
        }
        Delegate? inner = _forwardingEvent?.GetValue(_wrapper) as Delegate;
        if (!ReferenceEquals(_lastInner, inner)) {
            _lastInner = inner;
            _engine = Owner(inner, "FanControl.Domain.ComputerAccessLayer", "BackendProvider_RefreshRequested");
        }
        return _engine;
    }

    internal static object? Owner(Delegate? subscribers, string type, string handlerName) {
        object? owner = null;
        if (subscribers != null) {
            foreach (Delegate handler in subscribers.GetInvocationList()) {
                object? target = handler.Target;
                if (target?.GetType().FullName == type && handler.Method.Name == handlerName) {
                    if (owner != null && !ReferenceEquals(owner, target)) { return null; }
                    owner = target;
                }
            }
        }
        return owner;
    }
}
#endif
