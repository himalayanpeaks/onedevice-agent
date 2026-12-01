using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Agent.Core.Masters;

/// <summary>
///     Mode a master port can be set to. IO-Link (Interface Specification v1.1.3) knows the port modes DEACTIVATED,
///     IOL_MANUAL / IOL_AUTOSTART (IO-Link), DI_C/Q and DO_C/Q (SIO); in IO-Link the master runs the Device in
///     PREOPERATE (parameters only) or OPERATE (parameters and cyclic process data).
/// </summary>
public enum PortMode
{
    /// <summary>IO-Link, Device in OPERATE: parameters and cyclic process data (the agent's default).</summary>
    Operate,

    /// <summary>IO-Link, Device stays in PREOPERATE: parameters (ISDU) and Events, no process data.</summary>
    Preoperate,

    /// <summary>DI_C/Q: standard digital input on pin 4 (SIO mode), no IO-Link communication.</summary>
    DigitalInput,

    /// <summary>DO_C/Q: standard digital output on pin 4 (SIO mode), no IO-Link communication.</summary>
    DigitalOutput,

    /// <summary>DEACTIVATED: the port is off.</summary>
    Deactivated
}

public static class PortModeExtensions
{
    public static bool IsIoLink(this PortMode mode) => mode is PortMode.Operate or PortMode.Preoperate;

    public static t_eTargetMode ToTargetMode(this PortMode mode) => mode switch
    {
        PortMode.Operate => t_eTargetMode.SM_MODE_IOLINK_OPERATE,
        PortMode.Preoperate => t_eTargetMode.SM_MODE_IOLINK_PREOP,
        PortMode.DigitalInput => t_eTargetMode.SM_MODE_SIO_INPUT,
        PortMode.DigitalOutput => t_eTargetMode.SM_MODE_SIO_OUTPUT,
        PortMode.Deactivated => t_eTargetMode.SM_MODE_RESET,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
    };
}
