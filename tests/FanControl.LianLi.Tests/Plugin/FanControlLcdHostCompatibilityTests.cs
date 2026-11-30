#if ENABLE_LIGHTING
using System;
using System.Reflection;
using System.Reflection.Emit;
using FanControl.LianLi.Plugin;
using FanControl.LianLi.Tests.Fakes;
using Xunit;

namespace FanControl.LianLi.Tests.Plugin;

public sealed class FanControlLcdHostCompatibilityTests {
    [Fact]
    public void AReplacedProviderUsesItsOwnContractAndCanRecoverFromAnOlderOrPartialOne() {
        var log = new FakeLogger();
        var original = new FakeHostSensors();
        original.Sensors.Add(new FakeHostSensor("core", SensorType.Temperature, 45));
        object provider = original;
        var source = new FanControlLcdSensor("core", () => new global::FanControl.App(provider), log);
        Assert.Equal(45, source.Read());

        provider = Provider(71);
        Assert.Equal(71, source.Read());
        var choice = Assert.Single(FanControlLcdSensor.DesktopTemperatures(new global::FanControl.App(provider), log));
        Assert.Equal("core", choice.Label);
        Assert.Equal("core", choice.Id);

        provider = Provider(55, id: false);
        Assert.Null(source.Read());
        Assert.Empty(FanControlLcdSensor.DesktopTemperatures(new global::FanControl.App(provider), log));
        provider = Provider(55, type: false);
        Assert.Null(source.Read());
        provider = Provider(55, typeName: null);
        Assert.Null(source.Read());
        provider = Provider(55, value: false);
        Assert.Null(source.Read());
        provider = original;
        Assert.Equal(45, source.Read());
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void MissingBootstrapOrAccessLayerDisablesOnlyDesktopValues(bool bootstrapField, bool instance, bool accessField) {
        var module = NewModule();
        var state = module.DefineType("Fixture.Bootstrap", TypeAttributes.Public);
        if (accessField) { _ = state.DefineField("_computerAccessLayer", typeof(object), FieldAttributes.Private); }
        var bootstrap = state.CreateType()!;
        var app = module.DefineType("FanControl.App", TypeAttributes.Public);
        if (bootstrapField) { _ = app.DefineField("_bootstrap", typeof(object), FieldAttributes.Private); }
        var application = Activator.CreateInstance(app.CreateType()!)!;
        if (instance && bootstrapField) {
            application.GetType().GetField("_bootstrap", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(application, Activator.CreateInstance(bootstrap));
        }
        var log = new FakeLogger();
        Assert.Empty(FanControlLcdSensor.DesktopTemperatures(application, log));
        Assert.Null(new FanControlLcdSensor("core", () => application, log).Read());
        Assert.Single(log.Messages);
    }

    [Fact]
    public void DesktopResolutionAcceptsAnAbsentOrReplacedWpfApplication() {
        Assert.Null(FanControlLcdSensor.CurrentApplication(null));
        Assert.Null(FanControlLcdSensor.CurrentApplication(typeof(object)));
        Assert.Same(Desktop.Current, FanControlLcdSensor.CurrentApplication(typeof(Desktop)));
        _ = FanControlLcdSensor.DesktopApplication();
    }

    [Fact]
    public void AHostThatDropsTheComputedSensorContractKeepsItsBackendCatalogUsable() {
        ModuleBuilder module = NewModule();
        TypeBuilder id = module.DefineType("FanControl.Serializable.Interfaces.ISensorId", TypeAttributes.Public);
        Property(id, "Identifier");
        TypeBuilder reading = module.DefineType("FanControl.Serializable.Interfaces.ISensorSource", TypeAttributes.Public, id.CreateType());
        Property(reading, "Type");
        Property(reading, "Value");
        object physical = Activator.CreateInstance(reading.CreateType()!)!;
        physical.GetType().GetField("_Identifier")!.SetValue(physical, "cpu");
        physical.GetType().GetField("_Type")!.SetValue(physical, "Temperature");
        physical.GetType().GetField("_Value")!.SetValue(physical, 42f);
        TypeBuilder source = module.DefineType("FanControl.Domain.ISensorProvider", TypeAttributes.Public);
        Property(source, "AllSensors");
        TypeBuilder layer = module.DefineType("FanControl.Domain.ComputerAccessLayer", TypeAttributes.Public, source.CreateType());
        _ = layer.DefineField("InternalRefresh", typeof(Action), FieldAttributes.Private);
        object backend = Activator.CreateInstance(layer.CreateType()!)!;
        backend.GetType().GetField("_AllSensors")!.SetValue(backend, new[] { physical });
        TypeBuilder host = module.DefineType("FanControl.Domain.Engine.FanControlEngine", TypeAttributes.Public);
        host.DefineMethod("ComputerAccessLayer_InternalRefresh", MethodAttributes.Public, typeof(void), Type.EmptyTypes).GetILGenerator().Emit(OpCodes.Ret);
        object engine = Activator.CreateInstance(host.CreateType()!)!;
        var subscription = engine.GetType().GetMethod("ComputerAccessLayer_InternalRefresh")!.CreateDelegate<Action>(engine);
        backend.GetType().GetField("InternalRefresh", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(backend, subscription);
        var log = new FakeLogger();
        var app = new global::FanControl.App(backend);
        Assert.Equal("cpu", Assert.Single(FanControlLcdSensor.DesktopTemperatures(app, log)).Id);
        Assert.Equal(42f, new FanControlLcdSensor("cpu", () => app, log).Read());
        Assert.Empty(log.Messages);
        Assert.Null(new FanControlLcdSensor("Mix/maximum", () => app, log).Read());
        Assert.Contains("absent", Assert.Single(log.Messages), StringComparison.Ordinal);
    }

    private static class Desktop {
        public static object Current { get; } = new object();
    }

    // Each collectible fixture is a separate host assembly, like a provider replaced across a host refresh.
    private static ModuleBuilder NewModule() => AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("LcdHost" + Guid.NewGuid().ToString("N")),
        AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule("Catalog");

    private static object Provider(float reading, bool id = true, bool type = true, bool value = true, string? typeName = "Temperature") {
        ModuleBuilder module = NewModule();
        TypeBuilder identifier = module.DefineType("FanControl.Serializable.Interfaces.ISensorId", TypeAttributes.Public);
        if (id) { Property(identifier, "Identifier"); }
        TypeBuilder sensor = module.DefineType("FanControl.Serializable.Interfaces.ISensorSource", TypeAttributes.Public, identifier.CreateType());
        if (type) { Property(sensor, "Type"); }
        if (value) { Property(sensor, "Value"); }
        object item = Activator.CreateInstance(sensor.CreateType()!)!;
        if (id) { item.GetType().GetField("_Identifier")!.SetValue(item, "core"); }
        if (type) { item.GetType().GetField("_Type")!.SetValue(item, typeName); }
        if (value) { item.GetType().GetField("_Value")!.SetValue(item, reading); }
        TypeBuilder provider = module.DefineType("FanControl.Domain.ISensorProvider", TypeAttributes.Public);
        Property(provider, "AllSensors");
        object result = Activator.CreateInstance(provider.CreateType()!)!;
        result.GetType().GetField("_AllSensors")!.SetValue(result, new[] { item });
        return result;
    }

    private static void Property(TypeBuilder type, string name) {
        FieldBuilder field = type.DefineField("_" + name, typeof(object), FieldAttributes.Public);
        PropertyBuilder property = type.DefineProperty(name, PropertyAttributes.None, typeof(object), null);
        MethodBuilder getter = type.DefineMethod("get_" + name, MethodAttributes.Public | MethodAttributes.SpecialName, typeof(object), Type.EmptyTypes);
        ILGenerator il = getter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Ret);
        property.SetGetMethod(getter);
    }
}
#endif
