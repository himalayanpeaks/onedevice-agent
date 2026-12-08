using System.Globalization;

namespace OneDevice.Agent.Core.Alarms;

/// <summary>
///     Plain words for rules and alarms (requirement L-03): who, what happened, likely cause, first check. Plain code,
///     no language model (N-09).
/// </summary>
public static class AlarmText
{
    /// <summary>Port related EventCodes the master generates (IO-Link Interface Specification, Annex D, Table D.3).</summary>
    private static readonly Dictionary<int, string> PortCodes = new()
    {
        [0x1800] = "No device",
        [0x1801] = "Startup parametrization error",
        [0x1802] = "Incorrect VendorID",
        [0x1803] = "Incorrect DeviceID",
        [0x1804] = "Short circuit at C/Q",
        [0x1805] = "PHY overtemperature",
        [0x1806] = "Short circuit at L+",
        [0x1807] = "Overcurrent at L+",
        [0x1808] = "Device Event overflow",
        [0x1809] = "Backup inconsistency – memory out of range",
        [0x180A] = "Backup inconsistency – identity fault",
        [0x180B] = "Backup inconsistency – Data Storage error",
        [0x180C] = "Backup inconsistency – upload fault",
        [0x180D] = "Parameter inconsistency – download fault",
        [0x180E] = "P24 (class B) missing or undervoltage",
        [0x180F] = "Short circuit at P24 (class B)",
        [0x1810] = "Short circuit at I/Q",
        [0x1811] = "Short circuit at C/Q (digital output)",
        [0x1812] = "Overcurrent at I/Q",
        [0x1813] = "Overcurrent at C/Q (digital output)"
    };

    /// <summary>Standard device EventCodes (Annex D, Table D.1), the ones a sensor commonly sends.</summary>
    private static readonly Dictionary<int, string> DeviceCodes = new()
    {
        [0x1000] = "General malfunction",
        [0x4000] = "Temperature fault",
        [0x4210] = "Device temperature over-run",
        [0x4220] = "Device temperature under-run",
        [0x5000] = "Device hardware fault",
        [0x5010] = "Component malfunction",
        [0x5011] = "Non-volatile memory loss",
        [0x5012] = "Batteries low",
        [0x5100] = "General power supply fault",
        [0x5101] = "Fuse blown",
        [0x5110] = "Primary supply voltage over-run",
        [0x5111] = "Primary supply voltage under-run",
        [0x5112] = "Secondary supply voltage fault",
        [0x6000] = "Device software fault",
        [0x6320] = "Parameter error",
        [0x6321] = "Parameter missing",
        [0x6350] = "Parameter changed",
        [0x7700] = "Wire break of a subordinate device",
        [0x7710] = "Short circuit",
        [0x7711] = "Ground fault",
        [0x8C00] = "Technology-specific application fault",
        [0x8C01] = "Simulation active",
        [0x8C10] = "Process variable range over-run",
        [0x8C20] = "Measurement range over-run",
        [0x8C30] = "Process variable range under-run",
        [0x8C40] = "Maintenance required – cleaning",
        [0x8C41] = "Maintenance required – refill",
        [0x8C42] = "Maintenance required – exchange wear and tear parts"
    };

    /// <summary>Port codes that are a port or wiring problem (H-02): wrong sensor, short circuit, overload, supply.</summary>
    public static bool IsPortProblem(int code) => code is 0x1802 or 0x1803 or (>= 0x1804 and <= 0x1807) or (>= 0x180E and <= 0x1813);

    public static string CodeText(int code) => $"0x{code:X4}";

    /// <summary>The event's text: the IODD's (from the rule), else the standard name, else null.</summary>
    public static string? EventName(int code, IReadOnlyDictionary<string, string>? texts) =>
        texts?.GetValueOrDefault(CodeText(code)) ?? texts?.GetValueOrDefault(code.ToString(CultureInfo.InvariantCulture)) ??
        PortCodes.GetValueOrDefault(code) ?? DeviceCodes.GetValueOrDefault(code);

    /// <summary>"UB6000 (serial 40000123) on Comtrol 1, port 5 (Hall 2)".</summary>
    public static string Sensor(AlarmSensorRef? sensor, string master, int port)
    {
        var product = sensor?.Product is { Length: > 0 } p ? p : "Sensor";
        var serial = sensor?.Serial is { Length: > 0 } s ? $" (serial {s})" : "";
        var location = sensor?.Location is { Length: > 0 } l ? $" ({l})" : "";
        return $"{product}{serial} on {master}, port {port}{location}";
    }

    /// <summary>"UB6000 on Comtrol 1 port 5".</summary>
    public static string SensorShort(AlarmSensorRef? sensor, string? master, int port) =>
        $"{(sensor?.Product is { Length: > 0 } p ? p : "Sensor")} on {master ?? "?"} port {port}";

    /// <summary>"10 s", "1 min", "1 h 30 min".</summary>
    public static string Duration(TimeSpan d)
    {
        if (d < TimeSpan.FromMinutes(1)) return $"{(int)Math.Round(d.TotalSeconds)} s";
        var parts = new List<string>();
        if (d.Days > 0) parts.Add($"{d.Days} d");
        if (d.Hours > 0) parts.Add($"{d.Hours} h");
        if (d.Minutes > 0) parts.Add($"{d.Minutes} min");
        if (d.Seconds > 0 && d < TimeSpan.FromHours(1)) parts.Add($"{d.Seconds} s");
        return string.Join(" ", parts);
    }

    private static string WithUnit(double value, string? unit) =>
        unit is { Length: > 0 } ? $"{AlarmRules.Number(value)} {unit}" : AlarmRules.Number(value);

    /// <summary>A condition in plain words, without the sensor: "distance above 900 mm for 1 min, clear below 880 mm".</summary>
    public static string Condition(AlarmCondition c)
    {
        var forText = AlarmRules.For(c) is { } f && f > TimeSpan.Zero ? $" for {Duration(f)}" : "";
        switch (c.Kind)
        {
            case ConditionKinds.Offline:
                return $"offline{forText}";
            case ConditionKinds.Threshold:
            {
                var name = (c.Value?.Name ?? "value").ToLowerInvariant();
                var unit = c.Value?.Unit;
                if (c.Above is { } above)
                {
                    var clear = c.ClearBelow is { } cb && cb != above ? $", clear below {WithUnit(cb, unit)}" : "";
                    return $"{name} above {WithUnit(above, unit)}{forText}{clear}";
                }

                var below = c.Below ?? 0;
                var clearAbove = c.ClearAbove is { } ca && ca != below ? $", clear above {WithUnit(ca, unit)}" : "";
                return $"{name} below {WithUnit(below, unit)}{forText}{clearAbove}";
            }
            case ConditionKinds.DeviceEvent:
            {
                var types = c.Types is { Count: > 0 } t ? t : ["error"];
                var what = types.Contains("warning") && types.Contains("error") ? "device error or warning events"
                    : types.Contains("warning") ? "device warning events" : "device error events";
                return c.Codes is { Count: > 0 } codes ? $"{what} {string.Join(", ", codes.Select(CodeText))}" : what;
            }
            case ConditionKinds.PortProblem:
                return "port problems (short circuit, overload, wrong sensor or port mode)";
            default:
                return c.Kind;
        }
    }

    /// <summary>The rule in plain words: "UB6000 on Comtrol 1 port 5: distance above 900 mm for 1 min, clear below 880 mm".</summary>
    public static string Rule(AlarmRule rule)
    {
        var parts = rule.Conditions.Select(c =>
            $"{SensorShort(c.Sensor, c.Sensor?.Master, c.Sensor?.Port ?? 0)}: {Condition(c)}").ToList();
        return parts.Count switch
        {
            0 => rule.Name,
            1 => parts[0],
            _ => string.Join(rule.Match == "any" ? " OR " : " AND ", parts)
        };
    }

    /// <summary>The default rule in plain words.</summary>
    public static string Defaults(AlarmDefaults d)
    {
        var what = (d.Offline, d.DeviceErrors) switch
        {
            (true, true) => "offline (10 s) or device error events",
            (true, false) => "offline (10 s)",
            (false, true) => "device error events",
            _ => "nothing"
        };
        var except = d.Except.Count > 0
            ? $" (except {string.Join(", ", d.Except.Select(e => SensorShort(e, e.Master, e.Port)))})"
            : "";
        return $"Every sensor: {what}{except}";
    }

    // ---- alarm texts ----

    public static (string Title, string Message, string Cause, string Check) Offline(string sensor) => (
        "Offline",
        $"{sensor} stopped communicating.",
        "Cable unplugged or damaged, a loose connector, or no power at the sensor.",
        "Check the cable and connector at the sensor and the port LED on the master; plug the sensor in again.");

    public static (string Title, string Message, string Cause, string Check) MasterOffline(string master, string connection) => (
        "Master offline",
        $"{master} ({connection}) does not answer.",
        "The master is switched off or without power, its network or USB cable is unplugged, or its address changed.",
        $"Check the master's power and status LEDs and its network or USB cable; try to reach {connection}.");

    public static (string Title, string Message, string Cause, string Check) Threshold(string sensor, AlarmCondition c, double value)
    {
        var name = c.Value?.Name ?? "Value";
        var unit = c.Value?.Unit;
        var above = c.Above != null;
        var limit = c.Above ?? c.Below ?? 0;
        var forText = AlarmRules.For(c) is { } f && f > TimeSpan.Zero ? $" for {Duration(f)}" : "";
        return (
            $"{name} {(above ? "above" : "below")} {WithUnit(limit, unit)}",
            $"{sensor}: {name} is {WithUnit(value, unit)}, {(above ? "above" : "below")} the limit of {WithUnit(limit, unit)}{forText}.",
            "The process value left its normal range (a change in the process, an object in front of the sensor, or a limit that does not fit).",
            "Look at the process at the sensor; if the value is normal there, check the sensor's mounting and the rule's limit.");
    }

    public static (string Title, string Message, string Cause, string Check) DeviceEvent(string sensor, int code, int type,
        IReadOnlyDictionary<string, string>? texts)
    {
        var name = EventName(code, texts) ?? "Event";
        var kind = type == EventTypes.Warning ? "warning" : "error";
        var (cause, check) = (code & 0xF000) switch
        {
            0x4000 => ("The temperature at the sensor is outside its range.",
                "Check the sensor's surroundings (heat, cooling, sun) and its mounting."),
            0x5000 => ("A problem with the sensor's hardware or power supply.",
                "Check the supply voltage at the sensor (cable, connector); if it comes again, replace the sensor."),
            0x6000 => ("A problem with the sensor's software or parameters.",
                "Check the sensor's parameters (restore them from Data Storage or a backup); power-cycle the port."),
            0x7000 => ("A wiring problem at the sensor's outputs or a connected device.",
                "Check the wiring of the sensor's outputs."),
            0x8000 => ("The sensor reports a problem of the process or application.",
                "Check the process at the sensor; see the event in the sensor's manual."),
            _ => ("The sensor reported this event.", "Look up the event in the sensor's manual.")
        };
        return ($"Device {kind}: {name} ({CodeText(code)})",
            $"{sensor} reports the {kind} event {name} ({CodeText(code)}).", cause, check);
    }

    public static (string Title, string Message, string Cause, string Check) PortProblem(string sensor, int? code)
    {
        var name = code is { } c ? PortCodes.GetValueOrDefault(c) ?? CodeText(c) : "Wrong sensor or port mode";
        var (cause, check) = code switch
        {
            0x1804 or 0x1806 or 0x180F or 0x1810 or 0x1811 => ("A short circuit in the cable or the sensor.",
                "Unplug the sensor: if the problem goes away, replace the cable, then the sensor."),
            0x1805 or 0x1807 or 0x1812 or 0x1813 => ("The sensor draws more current than the port gives, or the port overheats.",
                "Check the sensor's power need against the port and the cable; try another port."),
            0x180E => ("The class B supply (P24) is missing or too low.", "Check the master's auxiliary supply."),
            _ => ("A different sensor than expected is plugged in, or the port mode does not fit the sensor.",
                "Check which sensor is plugged in, and the port's mode and Data Storage settings.")
        };
        return ($"Port problem: {name}", $"{sensor}: the master reports {name}{(code is { } k ? $" ({CodeText(k)})" : "")}.",
            cause, check);
    }
}

/// <summary>IO-Link event types (EventQualifier TYPE).</summary>
public static class EventTypes
{
    public const int Notification = 1;
    public const int Warning = 2;
    public const int Error = 3;
}

/// <summary>IO-Link event modes (EventQualifier MODE).</summary>
public static class EventModes
{
    public const int SingleShot = 1;
    public const int Disappears = 2;
    public const int Appears = 3;
}
