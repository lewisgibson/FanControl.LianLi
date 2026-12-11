namespace FanControl.LianLi.Protocol;

/// <summary>Uni SL (0xA100, and the Redragon OEM 0xA106). L-Connect sends the duty percent raw (no floor).</summary>
internal sealed class SlProtocol : FanProtocolBase {
    /// <inheritdoc />
    public override DeviceFamily Family => DeviceFamily.Sl;

    /// <inheritdoc />
    public override int RpmReportOffset => 1;

    /// <inheritdoc />
    protected override byte ManualModeRegister => 49;

    /// <inheritdoc />
    protected override byte ArgbRegister => 48;

    /// <inheritdoc />
    protected override byte DutyByte(int dutyPercent, bool startStopEnabled) => RawDutyByte(dutyPercent);
}
