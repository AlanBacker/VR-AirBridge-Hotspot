using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using VRAirBridge.Core.Util;

namespace VRAirBridge.Core.Hotspot;

/// <summary>How the D-Link is connected to USB right now (asked from the hub it hangs on; no administrator needed).</summary>
/// <param name="Port">Port number on the hub.</param>
/// <param name="SuperSpeed">The link runs at USB 3 speed.</param>
/// <param name="SuperSpeedCapable">The device says it can do USB 3.</param>
/// <param name="ConnectorHasUsb3">The socket has USB 3 contacts (the port has a companion port).</param>
public sealed record UsbLink(int Port, bool SuperSpeed, bool SuperSpeedCapable, bool ConnectorHasUsb3)
{
    public string Text => SuperSpeed ? "USB 3" : "USB 2.0";
}

/// <summary>
/// The Realtek driver's USB mode switch, as stored in the adapter's driver key.
/// <paramref name="Forced"/> is "ForcedUsbMode" (null = not set, the driver decides), <paramref name="Target"/> and
/// <paramref name="Current"/> are what the driver itself wrote ("UsbMode" / "UsbCurMode": 1 = USB 2.0, 2 = USB 3).
/// </summary>
public sealed record UsbModeState(string? Forced, string? Target, string? Current)
{
    public string Mode => UsbModeControl.ModeOf(Forced);
}

/// <summary>
/// The D-Link (Realtek RTL8852AU) can run as a USB 2.0 or as a USB 3 device and its driver switches between the two by
/// itself; every switch makes the adapter disappear and come back, which ends the hotspot. In some USB sockets the adapter
/// does not survive in USB 3 mode at all and restarts every few seconds (2026-12-24). The driver has a setting for this,
/// "USB Switch Mode" (ForcedUsbMode in netrtwlanufb.inf: 0 = Auto, 1 = USB 2.0, 2 = USB 3.0), which this class reads and writes.
/// </summary>
public static class UsbModeControl
{
    public const string Driver = "driver";   // value absent: the driver's own choice
    public const string Usb2 = "usb2";
    public const string Usb3 = "usb3";

    private const string ClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string ValueName = "ForcedUsbMode";
    /// <summary>The Realtek service that carries out the driver's USB mode switches (installed with the driver).</summary>
    public const string SwitchService = "RTUsbSwSrvc";

    /// <summary>Registry value for a mode; null = remove the value.</summary>
    public static string? ValueOf(string mode) => mode switch { Usb2 => "1", Usb3 => "2", _ => null };

    /// <summary>Mode for a registry value ("0" and a missing value both leave the choice to the driver).</summary>
    public static string ModeOf(string? value) => value?.Trim() switch { "1" => Usb2, "2" => Usb3, null or "" or "0" => Driver, var v => "other(" + v + ")" };

    public static bool IsMode(string s) => s is Driver or Usb2 or Usb3;

    private static string? FindKeyName(RegistryKey cls, string adapterGuid)
    {
        var want = adapterGuid.Trim('{', '}');
        foreach (var name in cls.GetSubKeyNames())
        {
            try
            {
                using var k = cls.OpenSubKey(name);
                if (k?.GetValue("NetCfgInstanceId") is string id && string.Equals(id.Trim('{', '}'), want, StringComparison.OrdinalIgnoreCase))
                    return name;
            }
            catch { }   // "Properties" and the like are not readable
        }
        return null;
    }

    /// <summary>Reads the driver's USB mode values; null when the adapter's driver key is not found.</summary>
    public static UsbModeState? Read(string? adapterGuid)
    {
        if (string.IsNullOrEmpty(adapterGuid)) return null;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(ClassKey);
            if (cls == null || FindKeyName(cls, adapterGuid) is not string name) return null;
            using var k = cls.OpenSubKey(name);
            if (k == null) return null;
            string? S(string v) => k.GetValue(v)?.ToString();
            return new UsbModeState(S(ValueName), S("UsbMode"), S("UsbCurMode"));
        }
        catch { return null; }
    }

    /// <summary>
    /// Writes the driver's USB mode setting (administrator needed). It takes effect the next time the adapter starts.
    /// Returns null on success, otherwise why not.
    /// </summary>
    public static string? Set(string? adapterGuid, string mode) =>
        IsMode(mode) ? WriteValue(adapterGuid, ValueName, ValueOf(mode)) : "unknown mode: " + mode;

    /// <summary>The network adapters (GUIDs as the driver keys have them) whose driver key holds a value of this name.</summary>
    public static IReadOnlyList<string> AdaptersWithValue(string name)
    {
        var found = new List<string>();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(ClassKey);
            if (cls == null) return found;
            foreach (var sub in cls.GetSubKeyNames())
            {
                try
                {
                    using var k = cls.OpenSubKey(sub);
                    if (k?.GetValue(name) != null && k.GetValue("NetCfgInstanceId") is string id) found.Add(id);
                }
                catch { }   // "Properties" and the like are not readable
            }
        }
        catch { }
        return found;
    }

    /// <summary>One value of the adapter's driver key as text; null when it is not there.</summary>
    public static string? ReadValue(string? adapterGuid, string name)
    {
        if (string.IsNullOrEmpty(adapterGuid)) return null;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(ClassKey);
            if (cls == null || FindKeyName(cls, adapterGuid) is not string key) return null;
            using var k = cls.OpenSubKey(key);
            return k?.GetValue(name)?.ToString();
        }
        catch { return null; }
    }

    /// <summary>The value is a text value of the adapter's driver key, or not there at all (false also when the key cannot be read).</summary>
    public static bool IsTextOrAbsent(string? adapterGuid, string name)
    {
        if (string.IsNullOrEmpty(adapterGuid)) return false;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(ClassKey);
            if (cls == null || FindKeyName(cls, adapterGuid) is not string key) return false;
            using var k = cls.OpenSubKey(key);
            if (k == null) return false;
            return k.GetValue(name) == null || k.GetValueKind(name) == RegistryValueKind.String;
        }
        catch { return false; }
    }

    /// <summary>Writes (null = removes) one text value of the adapter's driver key. Returns null on success, otherwise why not.</summary>
    public static string? WriteValue(string? adapterGuid, string name, string? value)
    {
        if (string.IsNullOrEmpty(adapterGuid)) return "no adapter";
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(ClassKey);
            if (cls == null || FindKeyName(cls, adapterGuid) is not string key) return "driver key not found";
            using var k = cls.OpenSubKey(key, writable: true);
            if (k == null) return "driver key not found";
            if (value != null) k.SetValue(name, value, RegistryValueKind.String);
            else k.DeleteValue(name, throwOnMissingValue: false);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    // ---- the USB host controller the adapter hangs on

    /// <summary>
    /// The USB host controller the device hangs on, but only when nothing else is connected to that controller, so that
    /// restarting it disturbs no keyboard, mouse or disk. Otherwise null and the reason.
    /// </summary>
    public static string? ExclusiveController(string? pnpId, out string why)
    {
        why = "";
        if (DevNode.Locate(pnpId) is not uint dev) { why = "device not present"; return null; }
        uint cur = dev;
        uint? ctrl = null;
        for (int i = 0; i < 8 && DevNode.Parent(cur) is uint p; i++, cur = p)
            if (!DevNode.Id(p).StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)) { ctrl = p; break; }
        if (ctrl == null) { why = "controller not found"; return null; }
        var ctrlId = DevNode.Id(ctrl.Value);
        if (!ctrlId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase)) { why = "not a PCI USB controller: " + ctrlId; return null; }
        var others = new List<string>();
        void Walk(uint node, int depth)
        {
            if (depth > 6) return;
            foreach (var c in DevNode.Children(node))
            {
                if (c == dev) continue;   // the adapter itself and whatever hangs below it
                var id = DevNode.Id(c);
                if (id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)) Walk(c, depth + 1);
                else others.Add(id);
            }
        }
        Walk(ctrl.Value, 0);
        if (others.Count > 0) { why = "other devices on the same controller: " + string.Join(", ", others.Take(4)); return null; }
        return ctrlId;
    }

    /// <summary>Runs pnputil on one device (administrator needed): "restart", "disable" or "enable". Returns what it printed, shortened.</summary>
    public static string PnpUtil(string verb, string instanceId)
    {
        if (!(verb is "restart" or "disable" or "enable") || instanceId.Contains('"')) return "bad arguments";
        try
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
            var r = ProcessRunner.Run(exe, "/" + verb + "-device \"" + instanceId + "\"", 60000, ProcessRunner.OemEncoding());
            var text = string.Join(" | ", (r.StdOut ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Skip(1));
            return (r.TimedOut ? "timed out; " : "") + "exit " + r.ExitCode + ": " + (text.Length > 200 ? text[..200] : text);
        }
        catch (Exception ex) { return ex.Message; }
    }

    // ---- the USB link, asked from the hub

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inLen, byte[] outBuf, int outLen, out int returned, IntPtr overlapped);

    private const uint IoctlConnectionInfoV2 = 0x22045C;       // IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX_V2
    private const uint IoctlPortConnectorProperties = 0x220458; // IOCTL_USB_GET_PORT_CONNECTOR_PROPERTIES
    private const string HubInterface = "{f18a0e88-c30c-11d0-8815-00a0c906bed8}";

    /// <summary>How the device is connected; null when it is not there or the hub does not answer.</summary>
    public static UsbLink? Link(string? pnpId)
    {
        try
        {
            if (DevNode.Locate(pnpId) is not uint dev || DevNode.Parent(dev) is not uint hub) return null;
            if (DevNode.UIntProp(dev, DevNode.Address) is not uint port || port == 0) return null;
            var hubId = DevNode.Id(hub);
            if (hubId.Length == 0) return null;
            using var h = CreateFileW(@"\\?\" + hubId.Replace('\\', '#') + "#" + HubInterface, 0x40000000, 2, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) return null;

            // USB_NODE_CONNECTION_INFORMATION_EX_V2: ConnectionIndex, Length, SupportedUsbProtocols (4 = USB 3), Flags
            var v2 = new byte[16];
            BitConverter.GetBytes(port).CopyTo(v2, 0);
            BitConverter.GetBytes(16u).CopyTo(v2, 4);
            BitConverter.GetBytes(4u).CopyTo(v2, 8);
            if (!DeviceIoControl(h, IoctlConnectionInfoV2, v2, v2.Length, v2, v2.Length, out _, IntPtr.Zero)) return null;
            uint flags = BitConverter.ToUInt32(v2, 12);

            // USB_PORT_CONNECTOR_PROPERTIES: ConnectionIndex, ActualLength, UsbPortProperties, CompanionIndex, CompanionPortNumber, name
            var cp = new byte[16 + 520];
            BitConverter.GetBytes(port).CopyTo(cp, 0);
            bool companion = DeviceIoControl(h, IoctlPortConnectorProperties, cp, cp.Length, cp, cp.Length, out _, IntPtr.Zero)
                && BitConverter.ToUInt16(cp, 14) != 0;
            bool super = (flags & 1) != 0;
            return new UsbLink((int)port, super, (flags & 2) != 0, companion || super);
        }
        catch { return null; }
    }
}


/// <summary>What has to happen to the D-Link's USB mode before the hotspot may start (see <see cref="UsbModePolicy"/>).</summary>
/// <param name="Write">Driver setting to write (<see cref="UsbModeControl.Usb2"/> / <see cref="UsbModeControl.Usb3"/>); null = leave it.</param>
/// <param name="RestartAdapter">The driver reads its setting only when the adapter starts: restart it.</param>
/// <param name="Target">The mode the adapter must have settled in before the hotspot starts; null = whatever it runs in now.</param>
/// <param name="Note">Text key of something the user should know; null = nothing.</param>
public sealed record UsbPlan(string? Write, bool RestartAdapter, string? Target, string? Note)
{
    public static readonly UsbPlan Nothing = new(null, false, null, null);
}

public enum UsbReady { Go, Wait, GiveUp }

/// <summary>
/// USB 2.0 or USB 3 for the D-Link, decided before every hotspot start. Measured 2026-12-24 on one PC:
/// in one USB 3 socket (CPU controller, red) the SuperSpeed link failed during the radio calibration 0.7 - 1.3 s after every
/// driver start and the adapter came back every 13.6 s, for as long as the driver was told USB 3; in another socket of the
/// same PC (behind the board's hub, blue) USB 3 ran without a single drop. The driver switches about 10 s after the adapter
/// starts (USB 2 to 3: back on the bus 13 s after the start, 34 s the first time in a new socket; USB 3 to 2: 8 s) and the
/// adapter is gone for 3 - 4 s while it does. A hotspot that is running then is cut off, and a sharing session that ends
/// that way can leave Windows' sharing driver stuck until the PC restarts. So: no start before the switch is over, and
/// with USB 3 no start before the adapter has stayed on the bus longer than a failing one ever does.
/// </summary>
public static class UsbModePolicy
{
    public const string NoteSocketUsb2Only = "usb.socketNoUsb3";

    /// <summary>USB 3: the adapter must have been on the bus this long since it last arrived (a failing one is back after 4 - 14 s).</summary>
    public static double Usb3StableSeconds { get; set; } = 20;
    /// <summary>USB 3: after this long without a stable USB 3 link the app gives up and goes back to USB 2.0.</summary>
    public static double Usb3SwitchSeconds { get; set; } = 90;
    /// <summary>USB 2.0: how long to wait for the driver to switch down before starting anyway.</summary>
    public static double Usb2SwitchSeconds { get; set; } = 30;

    /// <param name="wantUsb3">The app's setting.</param>
    /// <param name="driverMode">The driver's setting (<see cref="UsbModeState.Mode"/>).</param>
    /// <param name="ours">The driver's setting was written by this app.</param>
    /// <param name="link">How the adapter is connected now; null = not known.</param>
    public static UsbPlan Plan(bool wantUsb3, string driverMode, bool ours, UsbLink? link)
    {
        if (link == null) return UsbPlan.Nothing;   // not on the bus, or the hub does not answer: nothing can be decided
        if (!wantUsb3)
        {
            // USB 2.0 is where this adapter works in every socket: keep the driver from switching up by itself
            if (driverMode == UsbModeControl.Driver && !link.SuperSpeed) return new(UsbModeControl.Usb2, false, null, null);
            // USB 3 was this app's doing: take it back
            if (driverMode == UsbModeControl.Usb3 && ours) return new(UsbModeControl.Usb2, true, link.SuperSpeed ? UsbModeControl.Usb2 : null, null);
            // told USB 2.0 and still on USB 3: the driver is about to switch down
            if (driverMode == UsbModeControl.Usb2 && link.SuperSpeed) return new(null, false, UsbModeControl.Usb2, null);
            return UsbPlan.Nothing;   // an adapter that runs at USB 3 speed by the driver's or the user's own choice is left alone
        }
        if (!link.ConnectorHasUsb3)   // a USB 2.0 socket: a driver told "USB 3" would keep trying
            return new(driverMode == UsbModeControl.Usb2 ? null : UsbModeControl.Usb2, driverMode == UsbModeControl.Usb3, null, NoteSocketUsb2Only);
        if (driverMode != UsbModeControl.Usb3) return new(UsbModeControl.Usb3, !link.SuperSpeed, UsbModeControl.Usb3, null);
        return new(null, false, UsbModeControl.Usb3, null);
    }

    /// <summary>May the hotspot start, with the adapter meant to settle in <paramref name="target"/>?</summary>
    /// <param name="started">The adapter's driver runs.</param>
    /// <param name="arrivedUtc">When the adapter last arrived on the bus; null = not known.</param>
    /// <param name="waitingSinceUtc">Since when this is being waited for.</param>
    public static UsbReady Ready(string? target, UsbLink? link, bool started, DateTime? arrivedUtc, DateTime waitingSinceUtc, DateTime nowUtc)
    {
        double waited = (nowUtc - waitingSinceUtc).TotalSeconds;
        if (target == UsbModeControl.Usb3)
        {
            double there = (nowUtc - (arrivedUtc ?? waitingSinceUtc)).TotalSeconds;
            if (link is { SuperSpeed: true } && started && there >= Usb3StableSeconds) return UsbReady.Go;
            return waited >= Usb3SwitchSeconds ? UsbReady.GiveUp : UsbReady.Wait;
        }
        if (target == UsbModeControl.Usb2)
        {
            if (link is { SuperSpeed: false } && started) return UsbReady.Go;
            return waited >= Usb2SwitchSeconds ? UsbReady.Go : UsbReady.Wait;   // it stays as it is: the start is not held for ever
        }
        return UsbReady.Go;
    }
}
