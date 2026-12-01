using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Agent.Core.Masters;

/// <summary>
///     State of a master port as the IO-Link standard names it (PortStatusInfo of SMI_PortStatus, IO-Link Interface
///     Specification v1.1.3). Reported to the cloud for every configured port.
/// </summary>
public enum PortStatusInfo
{
    /// <summary>NO_DEVICE: IO-Link mode, but no Device communicates (nothing plugged in, or it does not answer).</summary>
    NoDevice,

    /// <summary>DEACTIVATED: the port is switched off (no IO-Link, no digital I/O).</summary>
    Deactivated,

    /// <summary>PORT_DIAG: the master reports a problem with the Device (e.g. wrong Device, validation failed).</summary>
    PortDiag,

    /// <summary>PREOPERATE: IO-Link communication runs, parameters can be read, no cyclic process data yet.</summary>
    Preoperate,

    /// <summary>OPERATE: IO-Link communication with cyclic process data.</summary>
    Operate,

    /// <summary>DI_C/Q: the port is a digital input (SIO mode, no IO-Link communication).</summary>
    DigitalInput,

    /// <summary>DO_C/Q: the port is a digital output (SIO mode, no IO-Link communication).</summary>
    DigitalOutput
}

public static class PortStatusInfoMapping
{
    /// <summary>
    ///     From IOL_GetMode: actual port mode (<see cref="t_eTargetMode" />) and sensor state (0xFF OPERATE,
    ///     0x80 PREOPERATE, 0x40 wrong sensor, 0x00 no communication). Null when the combination is unknown.
    /// </summary>
    public static PortStatusInfo? FromMode(byte actualMode, byte sensorState) => (t_eTargetMode)actualMode switch
    {
        t_eTargetMode.SM_MODE_SIO_INPUT => PortStatusInfo.DigitalInput,
        t_eTargetMode.SM_MODE_SIO_OUTPUT => PortStatusInfo.DigitalOutput,
        // Masters that do not tell the mode report 0 (RESET): a communicating Device shows the port is in IO-Link mode.
        t_eTargetMode.SM_MODE_RESET when sensorState == 0x00 => PortStatusInfo.Deactivated,
        _ => sensorState switch
        {
            0xFF => PortStatusInfo.Operate,
            0x80 => PortStatusInfo.Preoperate,
            0x40 => PortStatusInfo.PortDiag,
            0x00 => PortStatusInfo.NoDevice,
            _ => null
        }
    };

    /// <summary>From the IOLUSBIF20 sensor status bits (HALs without GetMode).</summary>
    public static PortStatusInfo? FromSensorStatus(uint status) =>
        (status & SensorStatusBits.StateKnown) == 0 ? null
        : (status & SensorStatusBits.WrongSensor) != 0 ? PortStatusInfo.PortDiag
        : (status & SensorStatusBits.Operate) != 0 ? PortStatusInfo.Operate
        : (status & SensorStatusBits.Preoperate) != 0 ? PortStatusInfo.Preoperate
        : PortStatusInfo.NoDevice;
}
