#if ENABLE_LIGHTING
using System;

namespace FanControl.LianLi.Protocol;

/// <summary>Capabilities of the effects actually encoded by this implementation.</summary>
internal sealed class TlRgbMode {
    private TlRgbMode(string id, string english, string german, bool animated = false, bool direction = false, bool secondColor = false) {
        Id = id;
        English = english;
        German = german;
        Animated = animated;
        Direction = direction;
        SecondColor = secondColor;
    }

    public string Id { get; }
    public string English { get; }
    public string German { get; }
    public bool Animated { get; }
    public bool Direction { get; }
    public bool SecondColor { get; }
    public bool Native => Id != "imported" && Id != "keep";

    public static readonly TlRgbMode[] All = {
        new TlRgbMode("imported", "Imported look", "Importierter Look"),
        new TlRgbMode("off", "Off", "Aus"),
        new TlRgbMode("solid", "Solid", "Einfarbig"),
        new TlRgbMode("breathe", "Breathe", "Atmen", true),
        new TlRgbMode("wave", "Wave", "Welle", true, true),
        new TlRgbMode("chase", "Chase", "Lauflicht", true, true),
        new TlRgbMode("gradient", "Two-color gradient", "Zweifarbiger Verlauf", direction: true, secondColor: true),
        new TlRgbMode("split", "Two sides", "Zwei Seiten", direction: true, secondColor: true),
        new TlRgbMode("rainbow", "Spectrum", "Farbspektrum", true, true),
        new TlRgbMode("keep", "Keep device lighting", "Gerätebeleuchtung beibehalten"),
        new TlRgbMode("pixels", "Individual LEDs", "Einzelne LEDs"),
        new TlRgbMode("morph", "Spectrum fade", "Spektrumswechsel", true),
        new TlRgbMode("runway", "Runway", "Landebahn", true, true, true),
        new TlRgbMode("meteor", "Meteor", "Meteor", true, true, true),
        new TlRgbMode("cycle", "Two-color fade", "Farbwechsel", true, secondColor: true),
        new TlRgbMode("stagger", "Alternating strips", "Alternierende Streifen", true, true, true),
        new TlRgbMode("tide", "Tide", "Gezeiten", true, true, true),
        new TlRgbMode("mix", "Crossfade wave", "Farbmischwelle", true, true, true),
        new TlRgbMode("bars", "Pulse bars", "Pulsbalken", true, direction: true, secondColor: true),
        new TlRgbMode("door", "Shutters", "Blenden", true, secondColor: true),
        new TlRgbMode("ribbon", "Color ribbon", "Farbband", true, true, true),
        new TlRgbMode("ripple", "Ripple", "Ringwellen", true, secondColor: true),
        new TlRgbMode("reflect", "Reflection", "Spiegelung", true, secondColor: true),
        new TlRgbMode("tails", "Twin comets", "Kometenpaar", true, true, true),
        new TlRgbMode("paint", "Color wipe", "Farbfüllung", true, true, true),
        new TlRgbMode("bounce", "Bounce", "Pendel", true, true, true),
        new TlRgbMode("stack", "Stack", "Stapel", true, true, true),
        new TlRgbMode("cover", "Cover cycle", "Flächenwechsel", true, true, true),
        new TlRgbMode("race", "Race", "Rennen", true, true, true),
        new TlRgbMode("shuffle", "Shuffle", "Zufallswechsel", true, secondColor: true),
        new TlRgbMode("weave", "Interleave", "Verflechtung", true, true, true),
        new TlRgbMode("shower", "Meteor shower", "Meteorschauer", true, true),
        new TlRgbMode("collide", "Collision", "Kollision", true, secondColor: true),
        new TlRgbMode("spark", "Electric pulse", "Stromimpuls", true, true, true),
        new TlRgbMode("prism", "Kaleidoscope", "Kaleidoskop", true),
        new TlRgbMode("twinkle", "Twinkle", "Funkeln", true, secondColor: true),
    };

    public static TlRgbMode? Find(string id) => Array.Find(All, item => item.Id == id);
}
#endif
