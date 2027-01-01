using VRAirBridge.Core.Hotspot;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>
/// USB 2.0 or USB 3 for the D-Link (2026-12-24). Measured on one PC: in the red socket of the CPU's USB controller the
/// SuperSpeed link failed 0.7 - 1.3 s after every driver start and the adapter came back every 13.6 s; in a blue socket
/// behind the board's hub USB 3 ran without a drop. The driver switches about 10 s after the adapter starts
/// (2 to 3: back on the bus after 13 s, 34 s the first time in a new socket; 3 to 2: after 8 s).
/// </summary>
public class UsbModePolicyTests
{
    private const string Driver = UsbModeControl.Driver, Usb2 = UsbModeControl.Usb2, Usb3 = UsbModeControl.Usb3;
    private static readonly UsbLink Hs = new(3, false, false, true);        // USB 2.0 link in a socket with USB 3 contacts
    private static readonly UsbLink Ss = new(3, true, true, true);          // USB 3 link
    private static readonly UsbLink HsOnly = new(1, false, false, false);   // USB 2.0 socket
    private static readonly DateTime T0 = new(2026, 12, 24, 20, 6, 0, DateTimeKind.Utc);
    private static DateTime At(double s) => T0.AddSeconds(s);

    // ---- USB 3 not wanted (the default)

    [Fact]
    public void Default_DriverOnItsOwn_IsLockedToUsb2_WithoutRestart()
    {
        Assert.Equal(new UsbPlan(Usb2, false, null, null), UsbModePolicy.Plan(false, Driver, false, Hs));
    }

    [Fact]
    public void Default_AdapterThatRunsAtUsb3ByItself_IsLeftAlone()
    {
        Assert.Equal(UsbPlan.Nothing, UsbModePolicy.Plan(false, Driver, false, Ss));
        Assert.Equal(UsbPlan.Nothing, UsbModePolicy.Plan(false, Usb3, false, Ss));   // the user's own driver setting
        Assert.Equal(UsbPlan.Nothing, UsbModePolicy.Plan(false, Usb2, true, Hs));    // already locked
    }

    [Fact]
    public void Usb3SwitchedOff_TakesTheAppsOwnSettingBack_AndWaitsForTheSwitchDown()
    {
        Assert.Equal(new UsbPlan(Usb2, true, Usb2, null), UsbModePolicy.Plan(false, Usb3, true, Ss));
        // re-plugged meanwhile (USB 2.0 again), the driver still holds "USB 3" and would switch up in ten seconds
        Assert.Equal(new UsbPlan(Usb2, true, null, null), UsbModePolicy.Plan(false, Usb3, true, Hs));
        // told USB 2.0, still on USB 3: about to switch down
        Assert.Equal(new UsbPlan(null, false, Usb2, null), UsbModePolicy.Plan(false, Usb2, true, Ss));
    }

    // ---- USB 3 wanted

    [Fact]
    public void Usb3_OnUsb2Link_WritesTheSetting_RestartsTheAdapter_AndWaits()
    {
        Assert.Equal(new UsbPlan(Usb3, true, Usb3, null), UsbModePolicy.Plan(true, Usb2, true, Hs));
        Assert.Equal(new UsbPlan(Usb3, true, Usb3, null), UsbModePolicy.Plan(true, Driver, false, Hs));
    }

    [Fact]
    public void Usb3_DriverAlreadyTold_OnlyWaits()
    {
        Assert.Equal(new UsbPlan(null, false, Usb3, null), UsbModePolicy.Plan(true, Usb3, true, Hs));   // cold start: it switches by itself
        Assert.Equal(new UsbPlan(null, false, Usb3, null), UsbModePolicy.Plan(true, Usb3, true, Ss));   // must still have settled
    }

    [Fact]
    public void Usb3_AlreadyAtUsb3Speed_IsPinnedWithoutRestart()
    {
        Assert.Equal(new UsbPlan(Usb3, false, Usb3, null), UsbModePolicy.Plan(true, Driver, false, Ss));
    }

    [Fact]
    public void Usb3_InUsb2Socket_StaysWithUsb2_AndSaysSo()
    {
        Assert.Equal(new UsbPlan(null, false, null, UsbModePolicy.NoteSocketUsb2Only), UsbModePolicy.Plan(true, Usb2, true, HsOnly));
        Assert.Equal(new UsbPlan(Usb2, false, null, UsbModePolicy.NoteSocketUsb2Only), UsbModePolicy.Plan(true, Driver, false, HsOnly));
        // the driver was told "USB 3" in another socket: it must read "USB 2.0" now
        Assert.Equal(new UsbPlan(Usb2, true, null, UsbModePolicy.NoteSocketUsb2Only), UsbModePolicy.Plan(true, Usb3, true, HsOnly));
    }

    [Fact]
    public void UnknownLink_DecidesNothing()
    {
        Assert.Equal(UsbPlan.Nothing, UsbModePolicy.Plan(true, Driver, false, null));
        Assert.Equal(UsbPlan.Nothing, UsbModePolicy.Plan(false, Usb3, true, null));
    }

    // ---- may the hotspot start?

    [Fact]
    public void Usb3_GoodSocket_StartsOnceTheAdapterHasStayedLongEnough()
    {
        // enabled at 0, off the bus at 9.5, back as USB 3 at 13.4 (measured; 13 here, whole seconds compare exactly)
        Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb3, Hs, true, At(0), At(0), At(5)));
        Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb3, null, false, null, At(0), At(11)));
        Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb3, Ss, true, At(13), At(0), At(15)));
        Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb3, Ss, true, At(13), At(0), At(13 + UsbModePolicy.Usb3StableSeconds - 1)));
        Assert.Equal(UsbReady.Go, UsbModePolicy.Ready(Usb3, Ss, true, At(13), At(0), At(13 + UsbModePolicy.Usb3StableSeconds)));
    }

    [Fact]
    public void Usb3_AdapterThatHasBeenThereForHours_StartsAtOnce()
    {
        Assert.Equal(UsbReady.Go, UsbModePolicy.Ready(Usb3, Ss, true, At(-7200), At(0), At(0)));
    }

    /// <summary>The red socket: a new arrival every 13.6 s, at USB 3 speed for about a second of each.</summary>
    [Fact]
    public void Usb3_FailingSocket_NeverStarts()
    {
        Assert.True(UsbModePolicy.Usb3StableSeconds > 13.6 + 3);
        for (double t = 14; t < UsbModePolicy.Usb3SwitchSeconds; t += 0.5)
        {
            double arrived = 13.4 + Math.Floor((t - 13.4) / 13.6) * 13.6;
            bool super = t - arrived < 1.4;
            var link = super ? Ss : new UsbLink(4, false, false, true);
            Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb3, link, super, At(arrived), At(0), At(t)));
        }
    }

    [Fact]
    public void Usb3_NeverSwitching_GivesUp()
    {
        Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb3, Hs, true, At(0), At(0), At(UsbModePolicy.Usb3SwitchSeconds - 1)));
        Assert.Equal(UsbReady.GiveUp, UsbModePolicy.Ready(Usb3, Hs, true, At(0), At(0), At(UsbModePolicy.Usb3SwitchSeconds)));
        // slow first switch in a new socket (34 s measured) is well inside
        Assert.True(UsbModePolicy.Usb3SwitchSeconds >= 34 + UsbModePolicy.Usb3StableSeconds + 20);
    }

    [Fact]
    public void Usb3_ArrivalTimeNotKnown_CountsFromWhenTheWaitBegan()
    {
        Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb3, Ss, true, null, At(0), At(UsbModePolicy.Usb3StableSeconds - 1)));
        Assert.Equal(UsbReady.Go, UsbModePolicy.Ready(Usb3, Ss, true, null, At(0), At(UsbModePolicy.Usb3StableSeconds)));
    }

    [Fact]
    public void Usb2_WaitsForTheSwitchDown_ButNotForEver()
    {
        Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb2, Ss, true, At(0), At(0), At(3)));
        Assert.Equal(UsbReady.Wait, UsbModePolicy.Ready(Usb2, null, false, null, At(0), At(5)));
        Assert.Equal(UsbReady.Go, UsbModePolicy.Ready(Usb2, Hs, true, At(7.8), At(0), At(8)));
        Assert.Equal(UsbReady.Go, UsbModePolicy.Ready(Usb2, Ss, true, At(0), At(0), At(UsbModePolicy.Usb2SwitchSeconds)));
    }

    [Fact]
    public void NoTarget_StartsAtOnce()
    {
        Assert.Equal(UsbReady.Go, UsbModePolicy.Ready(null, null, false, null, At(0), At(0)));
    }

    // ---- the restart loop in USB 3 mode

    /// <summary>Back every 13.6 s: with USB 3 asked for by the app, three restarts are enough; without, four (inside the window).</summary>
    [Fact]
    public void RestartEvery13Seconds_IsNoticed()
    {
        var f = new DongleFlap();
        Assert.False(f.Note(At(0), At(1), DongleFlap.RestartsUsb3));          // where we start from
        Assert.False(f.Note(At(13.6), At(14), DongleFlap.RestartsUsb3));
        Assert.False(f.Note(At(27.2), At(28), DongleFlap.RestartsUsb3));
        Assert.True(f.Note(At(40.8), At(41), DongleFlap.RestartsUsb3));

        var g = new DongleFlap();
        for (int i = 0; i <= 3; i++) Assert.False(g.Note(At(i * 13.6), At(i * 13.6 + 0.5)));
        Assert.True(g.Note(At(4 * 13.6), At(4 * 13.6 + 0.5)));
    }

    /// <summary>A good socket: the app restarts the adapter, the driver switches once. That is no loop.</summary>
    [Fact]
    public void OneSwitchAfterTheAppsOwnRestart_IsNotALoop()
    {
        var f = new DongleFlap();
        Assert.False(f.Note(At(-600), At(0), DongleFlap.RestartsUsb3));
        f.NoteOwnRestart(At(0));
        Assert.False(f.Note(At(2), At(3), DongleFlap.RestartsUsb3));          // our enable
        Assert.False(f.Note(At(13.4), At(14), DongleFlap.RestartsUsb3));      // the driver's switch
        for (double t = 16; t < 200; t += 4) Assert.False(f.Note(At(13.4), At(t), DongleFlap.RestartsUsb3));
        // the slow first switch (34 s) falls outside the grace time and counts once: still no loop
        var g = new DongleFlap();
        Assert.False(g.Note(At(-600), At(0), DongleFlap.RestartsUsb3));
        g.NoteOwnRestart(At(0));
        Assert.False(g.Note(At(2), At(3), DongleFlap.RestartsUsb3));
        Assert.False(g.Note(At(34), At(35), DongleFlap.RestartsUsb3));
        Assert.Equal(1, g.Count(At(36)));
    }
}
