using System.Runtime.InteropServices;
using System.Text;

namespace VRAirBridge.Core.SystemSetup;

public enum IcsNatDriverState
{
    /// <summary>Could not be read (no administrator rights, or Windows hides the kernel's module list).</summary>
    Unknown,
    /// <summary>Not in memory: normal while nothing is shared.</summary>
    NotLoaded,
    /// <summary>In memory and registered: sharing runs, or ran and left it loaded.</summary>
    Loaded,
    /// <summary>In memory, but its driver object has no name any more: a start that failed halfway and was never cleaned up.</summary>
    Stuck,
}

/// <summary>
/// The state of ipnat.sys, the kernel driver that Windows' connection sharing (ICS) loads every time a hotspot starts.
/// <para>
/// When a start of the driver fails late in its initialisation, the driver returns the error without undoing what it had
/// already set up. Windows then drops the name \Driver\IPNAT, but the driver's device object \Device\IPNAT is still there and
/// keeps the driver in memory: the image stays loaded, with a periodic timer and its filtering-platform callouts still
/// registered. From then on every load fails with "object name not found" (the image is "already loaded", but there is no
/// named driver to hand back), an unload fails the same way (Kernel-PnP event 1080, status 0xC0000034), and the device cannot
/// be opened ("no such device", it is still marked as initialising). The sharing service gives up with 0x80070002 and Windows
/// switches the hotspot off about a second after it started. Nothing outside the kernel can delete the device, so this lasts
/// until Windows is restarted; restarting the services does not clear it.
/// </para>
/// <para>
/// Established from a live kernel snapshot on 2026-12-27 (driver object flags without "initialised" and without "unload
/// invoked", device flags still "initialising", no thread inside the driver). Seen 2026-12-19 and 2026-12-24 on the first
/// hotspot start after more than two days of uptime, and 2026-12-25 on a start 34 s after a 14-hour session was stopped
/// normally.
/// </para>
/// <para>
/// Why it cannot undo itself, read from the driver's code with Microsoft's public symbols (2026-12-27): DriverEntry creates
/// \Device\IPNAT and then runs NatInitializeDriver → NatInitiateTranslation → NatRegisterCallout. When that fails,
/// DriverEntry only returns the error: it does not delete its device, and its clean-up routine NatDeregisterCallout does
/// nothing unless a flag is set that a start sets at its very end. In the snapshot of the stuck driver five callouts were
/// registered and the next step had left nothing: the start of 2026-12-25 11:14:06 failed while adding the driver's
/// port-range block filter to the filtering platform, or while committing that transaction. Adding the same filter again
/// from an elevated test program later succeeded, so whatever refused it was passing; its error code was recorded nowhere.
/// The app can neither prevent nor clear this. It sees it (below) and starts the hotspot without connection sharing
/// instead: see <see cref="Hotspot.DirectAp"/>.
/// </para>
/// </summary>
public static class IcsNatDriver
{
    public const string ImageName = "ipnat.sys";
    public const string ObjectName = "IPNAT";

    /// <summary>The rule, apart from Windows. null = that part could not be read.</summary>
    public static IcsNatDriverState Classify(bool? imageLoaded, bool? driverObjectExists) => imageLoaded switch
    {
        null => IcsNatDriverState.Unknown,
        false => IcsNatDriverState.NotLoaded,
        true => driverObjectExists switch
        {
            null => IcsNatDriverState.Unknown,
            true => IcsNatDriverState.Loaded,
            false => IcsNatDriverState.Stuck,
        },
    };

    /// <summary>Reads the state. Changes nothing and never throws. Needs administrator rights, otherwise Unknown.</summary>
    public static IcsNatDriverState Probe()
    {
        try
        {
            var loaded = ImageLoaded(ImageName);
            return Classify(loaded, loaded == true ? ObjectExists(@"\Driver", ObjectName) : null);
        }
        catch { return IcsNatDriverState.Unknown; }
    }

    /// <summary>Is this image in the kernel's module list? null when Windows does not show the list (no administrator rights).</summary>
    public static bool? ImageLoaded(string imageName)
    {
        if (!EnumDeviceDrivers(null, 0, out int needed) || needed <= 0) return null;
        var bases = new IntPtr[needed / IntPtr.Size + 32];
        if (!EnumDeviceDrivers(bases, bases.Length * IntPtr.Size, out needed)) return null;
        int count = Math.Min(bases.Length, needed / IntPtr.Size), named = 0;
        var sb = new StringBuilder(260);
        for (int i = 0; i < count; i++)
        {
            if (bases[i] == IntPtr.Zero) continue;   // without administrator rights every address is hidden
            sb.Clear();
            if (GetDeviceDriverBaseName(bases[i], sb, sb.Capacity) <= 0) continue;
            named++;
            if (string.Equals(sb.ToString(), imageName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return named == 0 ? null : false;
    }

    /// <summary>Is there an object of this name in a directory of the kernel's object namespace? null when the directory cannot be opened.</summary>
    public static bool? ObjectExists(string directory, string name)
    {
        IntPtr text = IntPtr.Zero, ustr = IntPtr.Zero, buf = IntPtr.Zero, dir = IntPtr.Zero;
        try
        {
            text = Marshal.StringToHGlobalUni(directory);
            ustr = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(new UnicodeString { Length = (ushort)(directory.Length * 2), MaximumLength = (ushort)(directory.Length * 2 + 2), Buffer = text }, ustr, false);
            var oa = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), ObjectName = ustr, Attributes = 0x40 /* case insensitive */ };
            if (NtOpenDirectoryObject(out dir, 1 /* DIRECTORY_QUERY */, ref oa) != 0) return null;

            const int size = 64 * 1024;
            buf = Marshal.AllocHGlobal(size);
            int entry = Marshal.SizeOf<UnicodeString>() * 2;   // name, type name
            uint context = 0;
            bool restart = true;
            while (true)
            {
                int status = NtQueryDirectoryObject(dir, buf, size, false, restart, ref context, out _);
                restart = false;
                if (status < 0) return false;   // STATUS_NO_MORE_ENTRIES
                for (var p = buf; ; p += entry)
                {
                    var n = Marshal.PtrToStructure<UnicodeString>(p);
                    if (n.Buffer == IntPtr.Zero) break;
                    if (string.Equals(Marshal.PtrToStringUni(n.Buffer, n.Length / 2), name, StringComparison.OrdinalIgnoreCase)) return true;
                }
                if (status == 0) return false;   // everything was returned; STATUS_MORE_ENTRIES goes round again
            }
        }
        finally
        {
            if (dir != IntPtr.Zero) NtClose(dir);
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            if (ustr != IntPtr.Zero) Marshal.FreeHGlobal(ustr);
            if (text != IntPtr.Zero) Marshal.FreeHGlobal(text);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes;
        public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32EnumDeviceDrivers", SetLastError = true)]
    private static extern bool EnumDeviceDrivers([Out] IntPtr[]? imageBase, int cb, out int needed);
    [DllImport("kernel32.dll", EntryPoint = "K32GetDeviceDriverBaseNameW", CharSet = CharSet.Unicode)]
    private static extern int GetDeviceDriverBaseName(IntPtr imageBase, StringBuilder name, int size);
    [DllImport("ntdll.dll")] private static extern int NtOpenDirectoryObject(out IntPtr handle, uint access, ref ObjectAttributes oa);
    [DllImport("ntdll.dll")] private static extern int NtQueryDirectoryObject(IntPtr handle, IntPtr buffer, int length, bool single, bool restart, ref uint context, out uint returned);
    [DllImport("ntdll.dll")] private static extern int NtClose(IntPtr handle);
}

/// <summary>
/// Tells a stuck driver from the instant in which Windows is just loading or unloading it (the image is in memory a moment
/// before and after its driver object exists): the stuck state must hold for a while before it counts.
/// </summary>
public sealed class IcsNatDriverWatch
{
    public const double ConfirmSeconds = 3;
    private DateTime? _since;

    /// <summary>Confirmed: no hotspot can stay on until Windows was restarted.</summary>
    public bool Stuck { get; private set; }
    /// <summary>Seen stuck, not yet for long enough: decide in the next round, and start nothing meanwhile.</summary>
    public bool Pending => _since != null && !Stuck;
    public IcsNatDriverState Last { get; private set; }

    /// <summary>Feed one reading. True once the driver is confirmed stuck.</summary>
    public bool Update(IcsNatDriverState state, DateTime nowUtc)
    {
        Last = state;
        switch (state)
        {
            case IcsNatDriverState.Stuck:
                _since ??= nowUtc;
                if ((nowUtc - _since.Value).TotalSeconds >= ConfirmSeconds) Stuck = true;
                break;
            case IcsNatDriverState.Unknown:
                break;   // one failed reading says nothing either way
            default:
                _since = null;
                Stuck = false;
                break;
        }
        return Stuck;
    }
}
