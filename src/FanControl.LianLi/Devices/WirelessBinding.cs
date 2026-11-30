#if ENABLE_LIGHTING
using System;
using System.Collections.Generic;
using System.Linq;
using FanControl.LianLi.Protocol;

namespace FanControl.LianLi.Devices;

/// <summary>One deliberate ownership change, advanced only by the receiver worker on a fresh list read.</summary>
internal sealed class WirelessBinding {
    private readonly DateTime _queuedUtc;
    private int _receiver;
    private int _index;
    private int _channel;
    private bool _sent;

    internal WirelessBinding(string address, string master, bool pair, DateTime queuedUtc) {
        Address = address;
        Master = master;
        Pair = pair;
        _queuedUtc = queuedUtc;
    }

    internal string Address { get; }
    internal string Master { get; }
    internal bool Pair { get; }
    internal bool AwaitingReadback => _sent;

    internal bool MatchesPairRoute(WirelessDeviceRecord record)
        => WirelessDeviceRecord.FormatMac(record.MasterMac) == Master && record.ReceiverType == _receiver && record.Channel == _channel;

    internal enum Result { Waiting, Confirmed, Timeout, RouteChanged, Unavailable, Conflict, WriteFailed, SaveFailed }

    internal Result Advance(DateTime now, byte[]? master, int channel, WirelessDeviceList? list, WirelessDeviceTable table,
        bool ready, IReadOnlyList<WirelessLockedDevice>? inventory, Func<int, byte[], bool> send, Func<byte[], bool> save) {
        if (ClockSpan.Since(now, _queuedUtc) >= TimeSpan.FromSeconds(6)) {
            return Result.Timeout;
        }
        if (!ready || table.IsLocked || master is null || !IsIndividual(master) || Master != WirelessDeviceRecord.FormatMac(master)
            || channel < 1 || channel > 39 || (_sent && channel != _channel)) {
            return Result.RouteChanged;
        }
        // Truncated pages, invalid record markers and duplicate addresses cannot establish who owns a route.
        if (list is null || list.Total != list.Records.Count
            || list.Records.Select(r => r.MacText).Distinct(StringComparer.Ordinal).Count() != list.Total) {
            return Result.Waiting;
        }
        WirelessDevice? target = table.Find(Address);
        if (target is null || !target.Heard) {
            return Result.Waiting;
        }
        WirelessDeviceRecord record = target.Record;
        if (_sent && (Pair ? record.IsBoundTo(master) : record.IsUnbound)) {
            if (record.ReceiverType != _receiver || (Pair && record.Channel != channel)) {
                // Some replies advance ownership, receiver slot and channel on different reads.
                return Result.Waiting;
            }
            if (!Pair) {
                target.ClearConfirmedBinding();
            }
            return save(master) ? Result.Confirmed : Result.SaveFailed;
        }
        if (record.Kind != WirelessDeviceKind.FanGroup || !IsIndividual(record.Mac) || record.MacText == Master
            || record.FanCount == 0 || record.PwmInferred || target.ChangingEffect || record.Channel > 39
            || (Pair ? !record.IsUnbound || target.IsBound : !record.IsBoundTo(master) || !target.IsBound)) {
            return Result.Unavailable;
        }
        if (Pair) {
            var local = table.Devices.Where(d => d.Record.IsBoundTo(master)).ToArray();
            if (local.Length >= 10 || local.Any(d => !d.Heard || !d.IsBound || d.Record.ReceiverType < 1 || d.Record.ReceiverType > 15)
                || local.Select(d => d.Record.ReceiverType).Distinct().Count() != local.Length
                || (inventory != null && inventory.Any(r => r.Record.MacText != Address
                    && !local.Any(d => d.MacText == r.Record.MacText && d.Record.ReceiverType == r.TargetReceiverType)))) {
                return Result.Conflict;
            }
            int available = Enumerable.Range(1, 13).FirstOrDefault(slot => local.All(d => d.Record.ReceiverType != slot && d.TargetReceiverType != slot));
            if (available == 0 || (_sent && (_receiver != available || _index != local.Length + 1))) {
                return Result.Conflict;
            }
            _receiver = available;
            _index = local.Length + 1;
        }
        _channel = channel;
        byte[] payload = Pair
            ? WirelessProtocol.EncodeSpeedPayload(record.Mac, master, _receiver, channel, _index, record.Pwm)
            : WirelessProtocol.EncodeUnpairPayload(record, channel);
        // The MAC in the payload selects the device even when its current receiver slot is unset.
        _sent = true;
        if (Pair) {
            target.UnconfirmedPair = this;
        }
        return send(record.Channel == 0 ? channel : record.Channel, payload) ? Result.Waiting : Result.WriteFailed;
    }

    internal static bool IsIndividual(byte[] mac)
        => mac.Any(b => b != 0) && mac.Any(b => b != byte.MaxValue);
}
#endif
