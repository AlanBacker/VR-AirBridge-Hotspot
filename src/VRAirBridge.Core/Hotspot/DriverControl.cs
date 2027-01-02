using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VRAirBridge.Core.Hotspot;

/// <summary>What the driver's control device says about itself: the adapter it belongs to, and the driver's build number.</summary>
public sealed record DriverControlInfo(Guid Adapter, uint Build);

/// <summary>
/// The control device of the D-Link's driver (Realtek rtwlanufb.sys), "\\.\Realtek_Wifi_Device{adapter GUID}": the door
/// Realtek's own service library uses, and the one Meta's commands for the headset link come through. The app sends one
/// of those commands, the regulatory domain (<see cref="SetRegion"/>), for the radar channels.
///
/// Every buffer here was read from the driver file, version <see cref="KnownDriver"/> (devtools/re-driver-knobs.md).
/// The driver trusts the lengths inside a request, so a wrong one can crash Windows: nothing is sent to another driver
/// version, and nothing before the device has answered with the adapter's own GUID (the driver of a PC's built-in
/// Realtek card makes a device of the same name).
/// </summary>
public static class DriverControl
{
    /// <summary>The only driver version the requests were checked against.</summary>
    public const string KnownDriver = "1.27.831.2023";

    /// <summary>
    /// The regulatory domain whose 5 GHz channels are 100 - 140 without the "radar" mark (entry 25 of the driver's channel
    /// table; no country uses it). It has no other 5 GHz channel. The driver keeps a domain until the adapter restarts.
    /// </summary>
    public const byte RadarRegion = 0x50;

    private const uint IoctlInfo = 0x122428, IoctlRequest = 0x122414;
    private const ushort TypeQueryOid = 5;
    private const uint OidCustom = 0xFF0106A4, EvtRegion = 0x803B, CustomerVr = 4;
    private const int HeaderLength = 10, Spare = 2, InfoLength = 0x20, CommandLength = 0x40;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    // ================================================================ plain data (unit tested)

    /// <summary>The requests are known for this driver version.</summary>
    public static bool Supported(string? driverVersion) => string.Equals(driverVersion?.Trim(), KnownDriver, StringComparison.Ordinal);

    /// <summary>The device's name for an adapter GUID (with or without braces); null when that is no GUID.</summary>
    public static string? DevicePath(string? adapterGuid) =>
        Guid.TryParse(adapterGuid, out var g) ? @"\\.\Realtek_Wifi_Device" + g.ToString("B") : null;

    /// <summary>
    /// A request as Realtek's library frames it: process id, request type, 1, 0, length of the data, the data, and two
    /// spare bytes.
    /// </summary>
    public static byte[] Frame(uint processId, ushort type, ReadOnlySpan<byte> data)
    {
        var b = new byte[HeaderLength + data.Length + Spare];
        BinaryPrimitives.WriteUInt32LittleEndian(b, processId);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), type);
        b[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), (ushort)data.Length);
        data.CopyTo(b.AsSpan(HeaderLength));
        return b;
    }

    /// <summary>"Who are you". The driver only looks at the size: 32 bytes or more.</summary>
    public static byte[] InfoRequest(uint processId) => Frame(processId, 0, new byte[InfoLength]);

    /// <summary>The 32 bytes the driver answers with: build number at 4, the adapter's GUID at 16.</summary>
    public static DriverControlInfo? ParseInfo(ReadOnlySpan<byte> reply) =>
        reply.Length >= InfoLength
            ? new DriverControlInfo(new Guid(reply.Slice(16, 16)), BinaryPrimitives.ReadUInt32LittleEndian(reply.Slice(4)))
            : null;

    /// <summary>
    /// The request that sets the regulatory domain: "query the private OID 0xFF0106A4", and in its buffer Meta's VR
    /// command 0x803B with "set" and the domain code. The OID's buffer length and the frame's data length are the ones
    /// the driver goes by; they describe exactly what is sent.
    /// </summary>
    public static byte[] RegionRequest(uint processId, byte region)
    {
        var data = new byte[8 + CommandLength];
        var s = data.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, OidCustom);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(4), CommandLength);
        var c = s.Slice(8);
        BinaryPrimitives.WriteUInt32LittleEndian(c, EvtRegion);
        BinaryPrimitives.WriteUInt32LittleEndian(c.Slice(4), CustomerVr);
        // c[8..12] stays 0: the command is for the driver's core layer
        BinaryPrimitives.WriteUInt32LittleEndian(c.Slice(12), 8);        // the payload: two numbers
        BinaryPrimitives.WriteUInt32LittleEndian(c.Slice(16), 1);        // 1 = set (0 would only ask)
        BinaryPrimitives.WriteUInt32LittleEndian(c.Slice(20), region);
        return Frame(processId, TypeQueryOid, data);
    }

    // ================================================================ the device

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputLength, byte[] output, int outputLength, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle device, IntPtr overlapped);

    private static SafeFileHandle? Open(string? adapterGuid, out string? error)
    {
        error = null;
        if (DevicePath(adapterGuid) is not string path) { error = "no adapter"; return null; }
        var h = CreateFileW(path, 0xC0000000, 1, IntPtr.Zero, 3, 0, IntPtr.Zero);   // read + write, shared for reading, must exist
        if (!h.IsInvalid) return h;
        error = "control device: error " + Marshal.GetLastWin32Error();
        h.Dispose();
        return null;
    }

    private static (int Returned, string? Error) Call(SafeFileHandle device, uint code, byte[] input, byte[] output)
    {
        // a queued request is answered by a work item of the driver within milliseconds; the wait is not for ever
        var call = Task.Run(() =>
        {
            bool ok = DeviceIoControl(device, code, input, input.Length, output, output.Length, out int n, IntPtr.Zero);
            return (n, ok ? 0 : Marshal.GetLastWin32Error());
        });
        if (!call.Wait(Timeout))
        {
            CancelIoEx(device, IntPtr.Zero);
            call.Wait(Timeout);
            return (0, "no answer");
        }
        var (returned, err) = call.Result;
        return err == 0 ? (returned, null) : (0, "error " + err);
    }

    private static (DriverControlInfo? Info, string? Error) Ask(SafeFileHandle device)
    {
        var reply = new byte[0x40];
        var (n, err) = Call(device, IoctlInfo, InfoRequest((uint)Environment.ProcessId), reply);
        if (err != null) return (null, err);
        return ParseInfo(reply.AsSpan(0, Math.Min(n, reply.Length))) is { } info ? (info, null) : (null, "short answer (" + n + ")");
    }

    /// <summary>Asks the driver of this adapter who it is. Read-only. Error = why there is no answer.</summary>
    public static (DriverControlInfo? Info, string? Error) Query(string? adapterGuid)
    {
        try
        {
            using var device = Open(adapterGuid, out var error);
            return device == null ? (null, error) : Ask(device);
        }
        catch (Exception ex) { return (null, ex.Message); }
    }

    /// <summary>
    /// Sets the regulatory domain of the running driver. Error null = the driver's device took the command; otherwise
    /// why not. Sent = the command went out: the region may be changed then, whatever Error says. The driver gives no
    /// answer to this command: whether a radar channel works shows when the hotspot starts.
    /// </summary>
    public static (bool Sent, string? Error) SetRegion(string? adapterGuid, string? driverVersion, byte region)
    {
        if (!Supported(driverVersion)) return (false, "driver " + (string.IsNullOrWhiteSpace(driverVersion) ? "?" : driverVersion.Trim()) + ", known: " + KnownDriver);
        bool sent = false;
        try
        {
            using var device = Open(adapterGuid, out var error);
            if (device == null) return (false, error);
            var (info, err) = Ask(device);
            if (info == null) return (false, err);
            if (!Guid.TryParse(adapterGuid, out var want) || info.Adapter != want) return (false, "the device belongs to another adapter");
            var request = RegionRequest((uint)Environment.ProcessId, region);
            sent = true;
            return (true, Call(device, IoctlRequest, request, new byte[request.Length]).Error);
        }
        catch (Exception ex) { return (sent, ex.Message); }
    }
}
