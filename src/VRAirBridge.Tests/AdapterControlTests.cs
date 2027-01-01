using VRAirBridge.Core.Hotspot;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>Enable / disable with verification: every step is checked against the adapter's real state, not its return value.</summary>
public class AdapterControlTests
{
    private static readonly AdapterRef Dongle = new("WLAN 2", "{9D67ABD4-0000-0000-0000-000000000001}", @"USB\VID_2001&PID_3323\DEMO");

    /// <summary>A fake adapter: which methods really change its state, and what each of them reports.</summary>
    private sealed class Fake
    {
        public bool? Enabled = false;
        public HashSet<string> Works = new();
        public uint? WmiCode = 0;
        public Exception? WmiThrows;
        public List<string> Calls = new();
        public bool VanishOnDisable;

        public AdapterControl.Ops Ops => new()
        {
            IsEnabled = _ => Enabled,
            Wmi = (_, on) =>
            {
                Calls.Add("wmi");
                if (WmiThrows != null) throw WmiThrows;
                Apply("wmi", on);
                return WmiCode;
            },
            PnpEnable = _ =>
            {
                Calls.Add("pnp");
                Apply("pnp", true);
                return Works.Contains("pnp") ? "ok (test)" : "cfgmgr error 13";
            },
            PowerShell = (_, on) =>
            {
                Calls.Add("powershell");
                Apply("powershell", on);
                return Works.Contains("powershell");
            },
            Delay = _ => Task.CompletedTask,
        };

        private void Apply(string method, bool on)
        {
            if (!Works.Contains(method)) return;
            Enabled = !on && VanishOnDisable ? null : on;
        }
    }

    [Fact]
    public async Task AlreadyInTheWantedState_DoesNothing()
    {
        var f = new Fake { Enabled = true };
        var r = await AdapterControl.SetEnabledAsync(Dongle, true, f.Ops);
        Assert.True(r.Ok);
        Assert.Equal("already", r.Method);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task Wmi_Works_NothingElseIsTried()
    {
        var f = new Fake { Works = { "wmi" } };
        var r = await AdapterControl.SetEnabledAsync(Dongle, true, f.Ops);
        Assert.True(r.Ok);
        Assert.Equal("wmi", r.Method);
        Assert.Equal(new[] { "wmi" }, f.Calls);
    }

    /// <summary>2026-12-24: the NetAdapter-level Enable ran, reported nothing wrong, and the D-Link stayed disabled in Device Manager.</summary>
    [Fact]
    public async Task Wmi_ReportsSuccessWithoutEffect_DeviceLevelEnableIsUsed()
    {
        var f = new Fake { Works = { "pnp" } };
        var r = await AdapterControl.SetEnabledAsync(Dongle, true, f.Ops);
        Assert.True(r.Ok);
        Assert.Equal("pnp", r.Method);
        Assert.Equal(new[] { "wmi", "pnp" }, f.Calls);
        Assert.Contains("no effect", r.Trace);
    }

    /// <summary>The old code called InvokeMethod(name, null), which throws NullReferenceException after the call: a throwing step must not end the chain.</summary>
    [Fact]
    public async Task Wmi_Throws_NextMethodIsTried()
    {
        var f = new Fake { Works = { "powershell" }, WmiThrows = new NullReferenceException("Object reference not set to an instance of an object.") };
        var r = await AdapterControl.SetEnabledAsync(Dongle, true, f.Ops);
        Assert.True(r.Ok);
        Assert.Equal("powershell", r.Method);
        Assert.Equal(new[] { "wmi", "pnp", "powershell" }, f.Calls);
        Assert.Contains("wmi threw", r.Trace);
    }

    /// <summary>A step that throws may still have done the job (the NullReferenceException came after the method had run).</summary>
    [Fact]
    public async Task Wmi_ThrowsButWorked_CountsAsDone()
    {
        var f = new Fake();
        var ops = f.Ops;
        var throwing = new AdapterControl.Ops
        {
            IsEnabled = ops.IsEnabled,
            Wmi = (_, on) => { f.Enabled = on; throw new NullReferenceException(); },
            PnpEnable = ops.PnpEnable, PowerShell = ops.PowerShell, Delay = ops.Delay,
        };
        var r = await AdapterControl.SetEnabledAsync(Dongle, true, throwing);
        Assert.True(r.Ok);
        Assert.Equal("wmi", r.Method);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task NothingWorks_Fails_AndSaysWhatWasTried()
    {
        var f = new Fake();
        var r = await AdapterControl.SetEnabledAsync(Dongle, true, f.Ops);
        Assert.False(r.Ok);
        Assert.Equal("failed", r.Method);
        Assert.Equal(new[] { "wmi", "pnp", "powershell" }, f.Calls);
        Assert.Contains("wmi=0", r.Trace);
        Assert.Contains("pnp=cfgmgr error 13", r.Trace);
        Assert.Contains("powershell=failed", r.Trace);
    }

    [Fact]
    public async Task Disable_NeverUsesTheDeviceLevelStep()
    {
        var f = new Fake { Enabled = true, Works = { "powershell" } };
        var r = await AdapterControl.SetEnabledAsync(Dongle, false, f.Ops);
        Assert.True(r.Ok);
        Assert.Equal(new[] { "wmi", "powershell" }, f.Calls);
    }

    [Fact]
    public async Task AdapterNotPresent_IsReportedAsGone_NotTouched()
    {
        var f = new Fake { Enabled = null };
        var r = await AdapterControl.SetEnabledAsync(Dongle, false, f.Ops);
        Assert.False(r.Ok);
        Assert.Equal("gone", r.Method);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task Disable_AdapterLeavesMeanwhile_IsOff()
    {
        var f = new Fake { Enabled = true, Works = { "wmi" }, VanishOnDisable = true };
        var r = await AdapterControl.SetEnabledAsync(Dongle, false, f.Ops);
        Assert.True(r.Ok);
    }

    [Fact]
    public async Task Enable_AdapterDisappears_IsGone()
    {
        var f = new Fake();
        var ops = f.Ops;
        var vanishing = new AdapterControl.Ops
        {
            IsEnabled = ops.IsEnabled,
            Wmi = (_, _) => { f.Enabled = null; throw new InvalidOperationException("Generic failure"); },
            PnpEnable = ops.PnpEnable, PowerShell = ops.PowerShell, Delay = ops.Delay,
        };
        var r = await AdapterControl.SetEnabledAsync(Dongle, true, vanishing);
        Assert.False(r.Ok);
        Assert.Equal("gone", r.Method);
    }

    [Theory]
    [InlineData("wmi")]
    [InlineData("pnp")]
    [InlineData("powershell")]
    public async Task Only_RunsASingleMethod(string only)
    {
        var f = new Fake { Works = { "wmi", "pnp", "powershell" } };
        var r = await AdapterControl.SetEnabledAsync(Dongle, true, f.Ops, only);
        Assert.True(r.Ok);
        Assert.Equal(new[] { only }, f.Calls);
    }

    [Fact]
    public void DeviceHelpers_UnknownDevice_AreSafe()
    {
        Assert.False(AdapterControl.IsStarted(@"USB\VID_FFFF&PID_FFFF\NOPE"));
        Assert.Null(AdapterControl.Problem(@"USB\VID_FFFF&PID_FFFF\NOPE"));
        Assert.Null(AdapterControl.LastArrivalUtc(null));
    }
}
