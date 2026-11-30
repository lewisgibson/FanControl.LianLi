#if ENABLE_LIGHTING
using System;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Devices;

/// <summary>An immutable management view of one entry in the controller's last RF table.</summary>
internal sealed class WirelessDeviceOverview {
    internal enum LightingState { Offline, NoEffect, Motherboard, Waiting, Active, NoReply }
    private readonly WirelessDeviceRecord _record;
    private readonly bool _accepted;

    internal WirelessDeviceOverview(WirelessDevice device, string? localMaster,
        Func<WirelessDeviceOverview, bool, bool>? request = null, WirelessBinding.Result? result = null,
        int? transmitterFirmware = null, int? receiverFirmware = null, bool verifiedRoute = false, long profileRevision = 0, bool preview = false) {
        WirelessDeviceRecord record = device.ObservedWhileLocked ?? device.Record;
        _record = record;
        _accepted = device.IsBound;
        Address = record.MacText;
        DeviceType = record.Kind;
        Family = record.FanCount == 0 ? WirelessFanFamily.Unknown : WirelessProtocol.FamilyOf(record.FanTypes[0]);
        FanCount = record.FanCount;
        Channel = record.Channel;
        Receiver = record.ReceiverType;
        ControllerAddress = localMaster;
        Connected = device.EverHeard && !device.IsLost && device.Live > 0;
        Unpaired = record.IsUnbound;
        OwnedByThisController = !Unpaired && localMaster == WirelessDeviceRecord.FormatMac(record.MasterMac);
        Request = request;
        BindingResult = result;
        TransmitterFirmware = transmitterFirmware;
        ReceiverFirmware = receiverFirmware;
        VerifiedRoute = verifiedRoute;
        ProfileRevision = profileRevision;
        Preview = preview;
        Lighting = !Connected ? LightingState.Offline : record.LightingFollowsMotherboard ? LightingState.Motherboard
            : device.Effect is not WirelessSavedEffect effect ? LightingState.NoEffect
            : record.IsRunningEffect(effect.EffectIndex) ? LightingState.Active
            : device.EffectAbandoned ? LightingState.NoReply : LightingState.Waiting;
    }

    internal string Address { get; }
    internal WirelessDeviceKind DeviceType { get; }
    internal WirelessFanFamily Family { get; }
    internal int FanCount { get; }
    internal int Channel { get; }
    internal int Receiver { get; }
    internal string? ControllerAddress { get; }
    internal bool Connected { get; }
    internal bool Unpaired { get; }
    internal bool OwnedByThisController { get; }
    internal Func<WirelessDeviceOverview, bool, bool>? Request { get; }
    internal WirelessBinding.Result? BindingResult { get; }
    internal int? TransmitterFirmware { get; }
    internal int? ReceiverFirmware { get; }
    internal bool VerifiedRoute { get; }
    internal long ProfileRevision { get; }
    internal bool Preview { get; }
    internal LightingState Lighting { get; }

    internal bool CanConfigureTlLighting => _accepted && _record.IsTlWirelessGroup && Receiver >= 1 && Receiver <= 15;

    internal string FanTypes => Convert.ToBase64String(_record.FanTypes);
    internal string Pwm => Convert.ToBase64String(_record.Pwm);
}
#endif
