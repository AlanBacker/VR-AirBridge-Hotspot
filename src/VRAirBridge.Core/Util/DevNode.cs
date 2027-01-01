using System.Runtime.InteropServices;
using System.Text;

namespace VRAirBridge.Core.Util;

/// <summary>设备树（cfgmgr32）：按实例 ID 找设备、上级、下级、属性和是否已启动。不需要管理员。</summary>
internal static class DevNode
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Child(out uint child, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Sibling(out uint sibling, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_IDW(uint devInst, char[] buffer, int len, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint type, byte[]? buffer, ref int size, uint flags);

    [DllImport("cfgmgr32.dll")] private static extern int CM_Enable_DevNode(uint devInst, uint flags);

    private const uint DN_STARTED = 0x8;
    private const uint DN_HAS_PROBLEM = 0x400;
    /// <summary>CM_PROB_DISABLED: the device is disabled (Device Manager shows "disabled", code 22).</summary>
    internal const uint ProblemDisabled = 22;

    internal static readonly DEVPROPKEY BusReportedDesc = new() { fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), pid = 4 };
    internal static readonly DEVPROPKEY FriendlyName = new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
    internal static readonly DEVPROPKEY DeviceDesc = new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 2 };
    internal static readonly DEVPROPKEY Service = new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 6 };
    internal static readonly DEVPROPKEY Address = new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 30 };
    internal static readonly DEVPROPKEY LastArrivalDate = new() { fmtid = new Guid("83da6326-97a6-4088-9453-a1923f573b29"), pid = 102 };

    /// <summary>按实例 ID 找到设备（只找当前存在的）。</summary>
    internal static uint? Locate(string? instanceId) =>
        !string.IsNullOrEmpty(instanceId) && CM_Locate_DevNodeW(out var d, instanceId, 0) == 0 ? d : null;

    internal static uint? Parent(uint dev) => CM_Get_Parent(out var p, dev, 0) == 0 ? p : null;

    internal static IEnumerable<uint> Children(uint parent)
    {
        if (CM_Get_Child(out var c, parent, 0) != 0) yield break;
        int guard = 0;
        do { yield return c; } while (++guard < 64 && CM_Get_Sibling(out c, c, 0) == 0);
    }

    internal static string Id(uint dev)
    {
        var buf = new char[512];
        return CM_Get_Device_IDW(dev, buf, buf.Length, 0) == 0 ? new string(buf).TrimEnd('\0') : "";
    }

    /// <summary>驱动已加载、设备在工作（被停用的、出错的都不算）。</summary>
    internal static bool IsStarted(uint dev) =>
        CM_Get_DevNode_Status(out var st, out _, dev, 0) == 0 && (st & DN_STARTED) != 0;

    /// <summary>The problem code of a device that has one (22 = disabled), 0 when it has none, null when the status cannot be read.</summary>
    internal static uint? Problem(uint dev) =>
        CM_Get_DevNode_Status(out var st, out var pb, dev, 0) == 0 ? ((st & DN_HAS_PROBLEM) != 0 ? pb : 0) : null;

    /// <summary>Disabled at device level (Device Manager → Disable device, Disable-NetAdapter).</summary>
    internal static bool IsDisabled(uint dev) => Problem(dev) == ProblemDisabled;

    /// <summary>Enables a disabled device (administrator needed). Returns the CONFIGRET code, 0 = success.</summary>
    internal static int Enable(uint dev) => CM_Enable_DevNode(dev, 0);

    /// <summary>When the device last arrived (plugged in, re-enumerated or enabled), UTC; null when unknown.</summary>
    internal static DateTime? LastArrival(uint dev)
    {
        try
        {
            var key = LastArrivalDate;
            var buf = new byte[8];
            int size = buf.Length;
            if (CM_Get_DevNode_PropertyW(dev, ref key, out _, buf, ref size, 0) != 0 || size != 8) return null;
            long ft = BitConverter.ToInt64(buf, 0);
            return ft <= 0 ? null : DateTime.FromFileTimeUtc(ft);
        }
        catch { return null; }
    }

    /// <summary>A 32-bit number property (the USB port number, for one); null when it is not there.</summary>
    internal static uint? UIntProp(uint dev, DEVPROPKEY key)
    {
        try
        {
            var buf = new byte[4];
            int size = buf.Length;
            return CM_Get_DevNode_PropertyW(dev, ref key, out _, buf, ref size, 0) == 0 && size == 4 ? BitConverter.ToUInt32(buf, 0) : null;
        }
        catch { return null; }
    }

    internal static string StringProp(uint dev, DEVPROPKEY key)
    {
        int size = 0;
        CM_Get_DevNode_PropertyW(dev, ref key, out _, null, ref size, 0);
        if (size <= 2) return "";
        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(dev, ref key, out _, buf, ref size, 0) != 0) return "";
        return Encoding.Unicode.GetString(buf, 0, size).TrimEnd('\0').Trim();
    }

    /// <summary>给人看的设备名：总线报告的名字 → 友好名 → 设备描述。</summary>
    internal static string Name(uint dev)
    {
        foreach (var k in new[] { BusReportedDesc, FriendlyName, DeviceDesc })
        {
            var s = StringProp(dev, k);
            if (s.Length > 0) return s;
        }
        return "";
    }
}
