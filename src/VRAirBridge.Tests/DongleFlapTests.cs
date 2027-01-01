using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Settings;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>
/// 2026-12-24: after the D-Link's driver had switched it to USB 3 mode, the adapter restarted every 4 seconds for hours.
/// The app must notice that (and not mistake its own adapter restarts for it), and must never again make the D-Link join
/// a Wi-Fi network, which is what started it.
/// </summary>
public class DongleFlapTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 12, 26, 0, DateTimeKind.Utc);
    private static DateTime At(double s) => T0.AddSeconds(s);

    [Fact]
    public void SteadyAdapter_IsNotFlapping()
    {
        var f = new DongleFlap();
        var arrived = At(-3600);
        for (int i = 0; i < 100; i++) Assert.False(f.Note(arrived, At(i * 4)));
        Assert.Equal(0, f.Count(At(400)));
    }

    /// <summary>Measured: the adapter lived 2.75 s, was away 1.2 s, and so on.</summary>
    [Fact]
    public void RestartEveryFourSeconds_IsNoticedAfterFourRestarts()
    {
        var f = new DongleFlap();
        Assert.False(f.Note(At(0), At(1)));          // where we start from
        Assert.False(f.Note(At(4), At(5)));
        Assert.False(f.Note(At(8), At(9)));
        Assert.False(f.Note(At(12), At(13)));
        Assert.True(f.Note(At(16), At(17)));
        Assert.True(f.IsFlapping(At(18)));
    }

    [Fact]
    public void SeenBetweenTwoLives_StillCounts()
    {
        var f = new DongleFlap();
        f.Note(At(0), At(1));
        Assert.False(f.Note(null, At(3)));           // away right now
        f.Note(At(4), At(5));
        f.Note(null, At(7));
        f.Note(At(8), At(9));
        f.Note(At(12), At(13));
        Assert.True(f.Note(At(16), At(17)));
    }

    [Fact]
    public void OneReplugNowAndThen_IsNotFlapping()
    {
        var f = new DongleFlap();
        f.Note(At(0), At(1));
        for (int i = 1; i <= 20; i++) Assert.False(f.Note(At(i * 30), At(i * 30 + 1)));
    }

    [Fact]
    public void RestartsStop_CountRunsOut()
    {
        var f = new DongleFlap();
        for (int i = 0; i <= 4; i++) f.Note(At(i * 4), At(i * 4 + 1));
        Assert.True(f.IsFlapping(At(18)));
        Assert.False(f.Note(At(16), At(16 + DongleFlap.WindowSeconds + 1)));
        Assert.Equal(0, f.Count(At(200)));
    }

    /// <summary>Enabling the adapter or moving Wi-Fi Direct restarts it several times; that is the app's own doing.</summary>
    [Fact]
    public void OwnRestarts_DoNotCount()
    {
        var f = new DongleFlap();
        f.Note(At(0), At(1));
        f.NoteOwnRestart(At(10));
        for (double t = 11; t < 10 + DongleFlap.OwnGraceSeconds; t += 2) Assert.False(f.Note(At(t), At(t + 0.5)));
        Assert.Equal(0, f.Count(At(10 + DongleFlap.OwnGraceSeconds)));
    }

    [Fact]
    public void StillRestartingAfterOwnRestart_IsNoticed()
    {
        var f = new DongleFlap();
        f.Note(At(0), At(1));
        f.NoteOwnRestart(At(10));
        bool flapping = false;
        double when = 0;
        for (double t = 12; t < 80 && !flapping; t += 4) { flapping = f.Note(At(t), At(t + 0.5)); when = t; }
        Assert.True(flapping);
        Assert.InRange(when, 10 + DongleFlap.OwnGraceSeconds, 10 + DongleFlap.OwnGraceSeconds + 20);
    }

    /// <summary>
    /// The morning of 2026-12-24: Wi-Fi Direct was moved at 11:33:23 (the app's own restart), the pinned connection came
    /// up at 11:33:36.3, and the adapter was removed at 11:33:36.4, :42.9, :56.2, 11:34:09.1 and :12.5.
    /// </summary>
    [Fact]
    public void MorningOfDecember24_IsNoticedWithinAMinute()
    {
        DateTime D(int m, double s) => new DateTime(2026, 12, 24, 11, m, 0, DateTimeKind.Utc).AddSeconds(s);
        var f = new DongleFlap();
        f.Note(D(20, 0), D(33, 20));
        f.NoteOwnRestart(D(33, 23));
        Assert.False(f.Note(D(33, 25), D(33, 27)));        // back after the move
        Assert.False(f.Note(D(33, 37.6), D(33, 38)));      // within the grace of the move
        Assert.False(f.Note(D(33, 44.2), D(33, 45)));
        Assert.False(f.Note(D(33, 57.4), D(33, 58)));
        Assert.False(f.Note(D(34, 10.3), D(34, 11)));
        Assert.True(f.Note(D(34, 13.7), D(34, 14)));
    }

    [Fact]
    public void Reset_StartsOver()
    {
        var f = new DongleFlap();
        for (int i = 0; i <= 4; i++) f.Note(At(i * 4), At(i * 4 + 1));
        f.Reset();
        Assert.False(f.IsFlapping(At(18)));
        Assert.False(f.Note(At(20), At(21)));    // the first sighting after a reset is the new starting point
        Assert.Equal(0, f.Count(At(21)));
    }

    // ---------------------------------------------------------------- the D-Link must not join Wi-Fi networks by itself

    private const string DemoProfile =
        "<?xml version=\"1.0\"?>\r\n<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">\r\n" +
        "\t<name>DemoNet_5G</name>\r\n\t<SSIDConfig><SSID><name>DemoNet_5G</name></SSID></SSIDConfig>\r\n" +
        "\t<connectionType>ESS</connectionType>\r\n\t<connectionMode>auto</connectionMode>\r\n" +
        "\t<MSM><security><authEncryption><authentication>WPA2PSK</authentication><encryption>AES</encryption></authEncryption>" +
        "<sharedKey><keyType>passPhrase</keyType><protected>true</protected><keyMaterial>01000000D08C9DDF0115D1118C7A00C0</keyMaterial></sharedKey></security></MSM>\r\n" +
        "</WLANProfile>";

    [Fact]
    public void AutoConnectProfile_IsRecognised()
    {
        Assert.True(DongleGuard.IsAuto(DemoProfile));
        Assert.True(DongleGuard.IsAuto("<connectionMode> AUTO </connectionMode>"));
        Assert.False(DongleGuard.IsAuto(DemoProfile.Replace(">auto<", ">manual<")));
        Assert.False(DongleGuard.IsAuto(null));
        Assert.False(DongleGuard.IsAuto(""));
    }

    [Fact]
    public void ManualAndBack_ChangesOnlyTheConnectionMode()
    {
        var manual = ChannelPin.MakeManual(DemoProfile);
        Assert.False(DongleGuard.IsAuto(manual));
        Assert.Contains("<keyMaterial>01000000D08C9DDF0115D1118C7A00C0</keyMaterial>", manual);   // the stored key is passed through untouched
        Assert.Contains("<protected>true</protected>", manual);
        var auto = DongleGuard.MakeAuto(manual);
        Assert.True(DongleGuard.IsAuto(auto));
        Assert.Contains("<keyMaterial>01000000D08C9DDF0115D1118C7A00C0</keyMaterial>", auto);
        Assert.Equal(ChannelPin.ProfileName(DemoProfile), ChannelPin.ProfileName(auto));
    }

    /// <summary>Channel pinning made the D-Link join a network, which is what resets it: a saved setting is cleared, nothing connects.</summary>
    [Fact]
    public async Task ChannelPinning_IsSwitchedOff()
    {
        Assert.False(ChannelPin.Available);
        var s = new AppSettings();
        s.Channel.PinSsid = "DemoNet_5G";
        int saved = 0;
        var notices = new List<string>();
        var pin = new ChannelPin(() => s, () => saved++);
        pin.Notice += notices.Add;
        Assert.False(await pin.BeforeStartAsync(s, CancellationToken.None));
        Assert.Equal("", s.Channel.PinSsid);
        Assert.Equal(1, saved);
        Assert.Single(notices);
        Assert.False(pin.Active);
        Assert.False(pin.ConnectedJustNow);
        // nothing saved: nothing happens
        Assert.False(await pin.BeforeStartAsync(s, CancellationToken.None));
        Assert.Equal(1, saved);
        Assert.Single(notices);
    }
}
