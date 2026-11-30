#if ENABLE_LIGHTING
using System;
using System.Security.Cryptography;
using System.Text;

namespace FanControl.LianLi.Devices;

/// <summary>Local selection key for a Windows LCD interface. It stays independent of enumeration order.</summary>
internal static class WirelessLcdPanelId {
    public static string FromPath(string path) {
        using SHA256 hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).Replace("-", "");
    }

    public static bool IsValid(string id) => id.Length == 64 && Array.TrueForAll(id.ToCharArray(), Uri.IsHexDigit);
}
#endif
