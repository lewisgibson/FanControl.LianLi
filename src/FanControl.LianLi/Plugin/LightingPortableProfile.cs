#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using FanControl.LianLi.Devices;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Plugin;

/// <summary>A user-selected interchange file. Group positions travel, while local device and sensor addresses stay in FanControl.</summary>
[DataContract]
internal sealed class LightingPortableProfile {
    public const string Extension = ".lianli-lighting";
    private const int MaximumBytes = 256 * 1024;
    [DataMember(Name = "version", IsRequired = true)] private int Version { get; set; } = 1;
    [DataMember(Name = "groups", IsRequired = true)] private List<LightingEditorStore.Lamp?> Groups { get; set; } = new List<LightingEditorStore.Lamp?>();
    [DataMember(Name = "leader", EmitDefaultValue = false)] private int? Leader { get; set; }
    [DataMember(Name = "lcdColor", EmitDefaultValue = false)] private string? Color { get; set; }
    [DataMember(Name = "lcdLabel", IsRequired = true)] private string Label { get; set; } = string.Empty;
    [DataMember(Name = "lcdSecondLabel", EmitDefaultValue = false)] private string? SecondLabel { get; set; }
    [DataMember(Name = "lcdPicture", EmitDefaultValue = false)] private string? Picture { get; set; }
    [DataMember(Name = "lcdBrightness", IsRequired = true)] private int Brightness { get; set; }
    [DataMember(Name = "lcdRotation", IsRequired = true)] private int Rotation { get; set; }
    [DataMember(Name = "lcdDesign", IsRequired = true)] private string Design { get; set; } = string.Empty;

    public static LightingPortableProfile Capture(IReadOnlyList<LightingEditorStore.Group> groups, LightingEditorStore.Scene scene, WirelessLcdSettings lcd, byte[]? picture = null) {
        var profile = new LightingPortableProfile {
            Label = lcd.Appearance.Label,
            Brightness = lcd.Appearance.Brightness,
            Rotation = lcd.Appearance.Rotation,
            Design = lcd.Appearance.Design.ToString(),
            Color = lcd.Argb is int rgb ? LightingColor.Format(rgb) : null,
        };
        if (lcd.Appearance.Design == WirelessLcdDesign.Pair) {
            profile.SecondLabel = lcd.SecondLabel;
        }
        if (lcd.Appearance.Design == WirelessLcdDesign.Picture) {
            if (picture is null || picture.Length > WirelessLcdProtocol.FrameLength || WirelessLcdPicture.Id(picture) != lcd.PictureId) {
                throw new InvalidDataException("The selected panel picture is unavailable.");
            }
            profile.Picture = Convert.ToBase64String(picture);
        }
        for (int i = 0; i < groups.Count; i++) {
            var lamp = scene.Groups[groups[i].Id];
            // Keep and imported effects depend on local firmware state or a vendor profile.
            profile.Groups.Add(lamp.Effect == "keep" || lamp.Effect == "imported" ? null : Normalize(lamp));
            if (scene.Synchronized && scene.Leader == groups[i].Id) {
                profile.Leader = i;
            }
        }
        if (scene.Synchronized && profile.Leader is null) {
            throw new FormatException("Unknown synchronization group.");
        }
        profile.CheckLeader();
        return profile;
    }

    public void Save(string path) {
        CheckExtension(path);
        LightingEditorStore.WriteFile(path, LightingEditorStore.Serialize(this));
    }

    public static LightingPortableProfile Read(string path) {
        CheckExtension(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaximumBytes) {
            throw new InvalidDataException("Lighting profile is too large.");
        }
        var serializer = new DataContractJsonSerializer(typeof(LightingPortableProfile), new DataContractJsonSerializerSettings { MaxItemsInObjectGraph = 8192 });
        return serializer.ReadObject(stream) as LightingPortableProfile ?? throw new InvalidDataException("Invalid lighting profile.");
    }

    /// <summary>Validate the complete document and stage both editor drafts before either is displayed or applied.</summary>
    public (LightingEditorStore.Scene Scene, WirelessLcdAppearance Appearance, int? Color, string SecondLabel, byte[]? Picture) Restore(
        IReadOnlyList<LightingEditorStore.Group> groups, LightingEditorStore.Scene current) {
        if (Version != 1 || Groups is null || Groups.Count != groups.Count) {
            throw new InvalidDataException("The profile version or number of RGB groups does not match this setup.");
        }
        CheckLeader();
        if (!Enum.TryParse(Design, true, out WirelessLcdDesign design) || !string.Equals(design.ToString(), Design, StringComparison.OrdinalIgnoreCase)
            || !Enum.IsDefined(typeof(WirelessLcdDesign), design)) {
            throw new FormatException("Unknown LCD design.");
        }
        var appearance = new WirelessLcdAppearance(Brightness, Rotation, design, Label);
        string secondLabel = SecondLabel ?? "GPU";
        if (string.IsNullOrWhiteSpace(secondLabel) || secondLabel.Length > 16 || secondLabel.Any(char.IsControl)) {
            throw new FormatException("Invalid second LCD label.");
        }
        byte[]? picture = null;
        if (design == WirelessLcdDesign.Picture) {
            if (Picture is null || Picture.Length > ((WirelessLcdProtocol.FrameLength + 2) / 3) * 4) {
                throw new InvalidDataException("Invalid portable LCD picture.");
            }
            byte[] input = Convert.FromBase64String(Picture);
            // Decode at the import boundary, so a malformed image can never partially change an editor draft.
            picture = WindowsLcdGaugeRenderer.RenderPicture(input, WirelessLcdAppearance.Default);
        }
        int? color = Color is null ? (int?)null : LightingColor.Parse(Color);
        var scene = current.Copy();
        for (int i = 0; i < groups.Count; i++) {
            if (Groups[i] is LightingEditorStore.Lamp lamp) {
                scene.Groups[groups[i].Id] = Normalize(lamp);
            }
        }
        scene.Synchronized = Leader.HasValue;
        scene.Leader = Leader is int index ? groups[index].Id : null;
        return (scene, appearance, color, secondLabel, picture);
    }

    private void CheckLeader() {
        if (Leader is int index && (index < 0 || index >= Groups.Count || Groups[index] is null)) {
            throw new FormatException("Invalid synchronization group.");
        }
    }

    private static LightingEditorStore.Lamp Normalize(LightingEditorStore.Lamp lamp) {
        if (TlRgbMode.Find(lamp.Effect)?.Native != true) {
            throw new FormatException("Unknown portable TL lighting effect.");
        }
        if (lamp.Brightness < 0 || lamp.Brightness > 100 || lamp.Speed < 0 || lamp.Speed > 100 || lamp.Color is null) {
            throw new FormatException("Invalid lighting color, brightness or speed.");
        }
        var copy = lamp.Copy();
        copy.Color = LightingColor.Format(LightingColor.Parse(lamp.Color));
        copy.Secondary = lamp.Secondary is null ? null : LightingColor.Format(LightingColor.Parse(lamp.Secondary));
        if (lamp.Pixels is List<string> pixels) {
            if (pixels.Count > WirelessProtocol.SlotsPerGroup * TlRgbEffect.LedsPerFan) {
                throw new FormatException("Invalid TL LED map length.");
            }
            copy.Pixels = pixels.Select(value => value == string.Empty ? string.Empty : LightingColor.Format(LightingColor.Parse(value ?? string.Empty))).ToList();
        }
        return copy;
    }

    private static void CheckExtension(string path) {
        if (!string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase)) {
            throw new FormatException("Choose a " + Extension + " file.");
        }
    }
}
#endif
