#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Plugin;

/// <summary>The parsed look of each known wired controller, stored locally without vendor documents or transfer commands.</summary>
[DataContract]
internal sealed class WiredLightingSnapshot {
    [DataMember(Name = "version", IsRequired = true)] private int Version { get; set; } = 1;
    [DataMember(Name = "controllers", IsRequired = true)] private Controller[] Controllers { get; set; } = Array.Empty<Controller>();

    public static WiredLightingSnapshot Capture(IReadOnlyList<LConnectControllerConfiguration> looks)
        => new WiredLightingSnapshot { Controllers = looks.Select(Controller.Capture).ToArray() };

    public IReadOnlyList<LConnectControllerConfiguration> Restore() {
        if (Version != 1 || Controllers is null || Controllers.Length == 0) {
            throw new InvalidDataException("Unsupported wired lighting document.");
        }
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<LConnectControllerConfiguration>();
        foreach (var item in Controllers) {
            if (item?.Token is not string token || token.Length < 5 || token.Length > 128 || !token.All(Uri.IsHexDigit) || !tokens.Add(token)) {
                throw new InvalidDataException("Invalid or repeated wired controller identity.");
            }
            result.Add(item.Restore());
        }
        return result;
    }

    [DataContract]
    private sealed class Controller {
        [DataMember(Name = "token", IsRequired = true)] public string Token { get; set; } = string.Empty;
        [DataMember(Name = "motherboard", IsRequired = true)] private bool Motherboard { get; set; }
        [DataMember(Name = "quantity", EmitDefaultValue = false)] private int[]? Quantity { get; set; }
        [DataMember(Name = "mergeOrder", EmitDefaultValue = false)] private int[]? MergeOrder { get; set; }
        [DataMember(Name = "ports", IsRequired = true)] private Look[] Ports { get; set; } = Array.Empty<Look>();
        [DataMember(Name = "tlFans", EmitDefaultValue = false)] private Look[]? TlFans { get; set; }
        [DataMember(Name = "fan", EmitDefaultValue = false)] private Look? Fan { get; set; }
        [DataMember(Name = "pumps", EmitDefaultValue = false)] private Look[]? Pumps { get; set; }
        [DataMember(Name = "screen", EmitDefaultValue = false)] private Look? Screen { get; set; }

        public static Controller Capture(LConnectControllerConfiguration value) => new Controller {
            Token = value.InstanceToken,
            Motherboard = value.MotherboardArgbSync,
            Quantity = value.Quantity?.ToArray(),
            MergeOrder = value.MergeOrder?.ToArray(),
            Ports = value.Ports.Select(p => new Look(p.Mode, p.Speed, p.Direction, p.Brightness, p.Colors) { Port = p.Port }).ToArray(),
            TlFans = value.TlFans?.Select(p => new Look(p.Mode, p.Speed, p.Direction, p.Brightness, p.Colors) { Port = p.Port, FanIndex = p.FanIndex }).ToArray(),
            Fan = value.GalahadFan is Galahad2FanLightingState fan ? new Look(fan.Mode, fan.Speed, fan.Direction, fan.Brightness, fan.Colors) {
                Leds = fan.NumberOfLed,
                SyncToPump = fan.SyncToPump,
            } : null,
            Pumps = value.GalahadPumps?.Select(p => new Look(p.Mode, p.Speed, p.Direction, p.Brightness, p.Colors) { Scope = p.Scope }).ToArray(),
            Screen = value.GalahadScreen is Galahad2ScreenLightingState ring ? new Look(ring.Mode, ring.Speed, ring.Direction, ring.Brightness, ring.Colors) {
                Dynamic = ring.IsDynamicMode,
            } : null,
        };

        public LConnectControllerConfiguration Restore() {
            if (Ports is null || Ports.Any(p => p is null) || TlFans?.Any(p => p is null) == true || Pumps?.Any(p => p is null) == true) {
                throw new InvalidDataException("Invalid wired lighting group.");
            }
            return new LConnectControllerConfiguration(Token,
                Ports.Select(p => new LightingPortState(p.Port, p.Mode, p.Speed, p.Direction, p.Brightness, p.ReadColors())).ToArray(),
                Quantity,
                TlFans?.Select(p => new TlFanLightingState(p.Port, p.FanIndex, p.Mode, p.Speed, p.Direction, p.Brightness, p.ReadColors())).ToArray(),
                Fan is null ? null : new Galahad2FanLightingState(Fan.Mode, Fan.Speed, Fan.Direction, Fan.Brightness, Fan.Leds, Fan.SyncToPump, Fan.ReadColors()),
                Pumps?.Select(p => new Galahad2PumpLightingState(p.Scope, p.Mode, p.Speed, p.Direction, p.Brightness, p.ReadColors())).ToArray(),
                Motherboard,
                Screen is null ? null : new Galahad2ScreenLightingState(Screen.Mode, Screen.Dynamic, Screen.Speed, Screen.Brightness, Screen.Direction, Screen.ReadColors()),
                MergeOrder);
        }
    }

    [DataContract]
    private sealed class Look {
        public Look(int mode, int speed, int direction, int brightness, IReadOnlyList<RgbColor> colors) {
            Mode = mode;
            Speed = speed;
            Direction = direction;
            Brightness = brightness;
            Colors = colors.Select(rgb => (rgb.R << 16) | (rgb.G << 8) | rgb.B).ToArray();
        }

        [DataMember(Name = "mode", IsRequired = true)] public int Mode { get; private set; }
        [DataMember(Name = "speed", IsRequired = true)] public int Speed { get; private set; }
        [DataMember(Name = "direction", IsRequired = true)] public int Direction { get; private set; }
        [DataMember(Name = "brightness", IsRequired = true)] public int Brightness { get; private set; }
        [DataMember(Name = "colors", IsRequired = true)] private int[] Colors { get; set; }
        [DataMember(Name = "port", EmitDefaultValue = false)] public int Port { get; set; }
        [DataMember(Name = "fanIndex", EmitDefaultValue = false)] public int FanIndex { get; set; }
        [DataMember(Name = "leds", EmitDefaultValue = false)] public int Leds { get; set; }
        [DataMember(Name = "syncToPump", EmitDefaultValue = false)] public bool SyncToPump { get; set; }
        [DataMember(Name = "scope", EmitDefaultValue = false)] public int Scope { get; set; }
        [DataMember(Name = "dynamic", EmitDefaultValue = false)] public bool Dynamic { get; set; }

        public RgbColor[] ReadColors() {
            if (Colors is null || Colors.Any(pixel => pixel < 0 || pixel > 0xFFFFFF)) {
                throw new InvalidDataException("Invalid wired lighting color.");
            }
            return Colors.Select(pixel => new RgbColor((byte)(pixel >> 16), (byte)(pixel >> 8), (byte)pixel)).ToArray();
        }
    }
}
#endif
