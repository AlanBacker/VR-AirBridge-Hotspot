using System.Net;
using System.Xml.Linq;
using VRAirBridge.Core.Clients;
using VRAirBridge.Core.Dhcp;
using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Net;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>
/// 2026-12-27: the direct access point. Windows' hotspot cannot stay on while its sharing driver is stuck (only a restart
/// of the PC clears that), so the app can ask the Wi-Fi service for the access point itself, with the very calls and data
/// Windows' hotspot service uses. What is sent to the service must keep that exact shape.
/// </summary>
public class DirectApTests
{
    private static readonly byte[] Dev = { 0xBE, 0x22, 0x28, 0xC8, 0x6D, 0x36 };
    private const string Demo = "abprobe-demo-0000";

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData("AUTO", "auto")]
    [InlineData(" Direct ", "direct")]
    [InlineData("windows", "windows")]
    [InlineData("something", "auto")]
    public void Engine_Normalize(string? setting, string expected) => Assert.Equal(expected, EnginePolicy.Normalize(setting));

    [Theory]
    [InlineData("auto", false, true, HotspotEngine.Direct)]     // the default: the direct access point
    [InlineData("auto", true, true, HotspotEngine.Direct)]
    [InlineData("auto", false, false, HotspotEngine.Windows)]   // it does not suit (WPA3, "keep on after exit", not on this Windows, failed to start)
    [InlineData("auto", true, false, HotspotEngine.Direct)]     // ... but the sharing driver is stuck: no reason to tell the user to restart first
    [InlineData("windows", true, true, HotspotEngine.Windows)]  // the user's choice is kept (the app then says a restart is needed)
    [InlineData("windows", false, true, HotspotEngine.Windows)]
    [InlineData("direct", false, false, HotspotEngine.Direct)]
    [InlineData("direct", true, false, HotspotEngine.Direct)]
    [InlineData(null, false, true, HotspotEngine.Direct)]
    [InlineData(null, true, false, HotspotEngine.Direct)]
    public void Engine_Choose(string? setting, bool stuck, bool directSuits, HotspotEngine expected) =>
        Assert.Equal(expected, EnginePolicy.Choose(setting, stuck, directSuits));

    [Theory]
    [InlineData(true, "WPA2", false, false, true)]
    [InlineData(false, "WPA2", false, false, false)]   // this Windows has no direct access point
    [InlineData(true, "WPA3", false, false, false)]    // direct is WPA2 only
    [InlineData(true, "WPA2", true, false, false)]     // the hotspot is to stay on after the app: only Windows' own can
    [InlineData(true, "WPA2", false, true, false)]     // it failed to start several times
    public void Engine_DirectSuits(bool available, string auth, bool keepOnClose, bool gaveUp, bool expected) =>
        Assert.Equal(expected, EnginePolicy.DirectSuits(available, auth, keepOnClose, gaveUp));

    [Fact]
    public void Engine_TheDefaultSettingIsAuto() => Assert.Equal(EnginePolicy.Auto, EnginePolicy.Normalize(new VRAirBridge.Core.Settings.AppSettings().Engine));

    [Fact]
    public void Engine_AlwaysDirect_OnlyForTheDirectSetting()
    {
        Assert.True(EnginePolicy.AlwaysDirect("direct"));
        Assert.False(EnginePolicy.AlwaysDirect("auto"));
        Assert.False(EnginePolicy.AlwaysDirect("windows"));
        Assert.False(EnginePolicy.AlwaysDirect(null));
    }

    [Theory]
    [InlineData("5GHz", 2)]
    [InlineData("2.4GHz", 1)]
    [InlineData("Auto", 2)]
    [InlineData(null, 2)]
    public void Band_FromSetting(string? band, int id) => Assert.Equal(id, DirectApFormat.BandId(band));

    [Theory]
    [InlineData(2, 36, 36)]
    [InlineData(2, 149, 149)]
    [InlineData(2, 165, 165)]
    [InlineData(2, 6, 0)]       // a 2.4 GHz channel left over in the settings is not sent with a 5 GHz start
    [InlineData(2, 0, 0)]
    [InlineData(2, -1, 0)]
    [InlineData(2, 200, 0)]
    [InlineData(1, 6, 0)]       // 2.4 GHz: always the driver's choice (a fixed channel there comes up without beacons)
    [InlineData(1, 11, 0)]
    [InlineData(1, 36, 0)]
    [InlineData(5, 37, 0)]
    public void Channel_MustFitTheBand(int band, int channel, int expected) => Assert.Equal(expected, DirectApFormat.ChannelFor(band, channel));

    /// <summary>
    /// 2026-12-27: asked for WPA3 (or the mixed mode) the D-Link still came up as plain WPA2 in direct mode. The direct
    /// access point therefore always asks for WPA2, and the app must be able to tell when that is not what the setting says.
    /// </summary>
    [Theory]
    [InlineData("WPA2", true)]
    [InlineData("wpa2", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("WPA3Transition", false)]
    [InlineData("WPA3", false)]
    public void Auth_OnlyWpa2IsWhatTheAirGets(string? setting, bool supported)
    {
        Assert.Equal(supported, DirectApFormat.AuthSupported(setting));
        var c = DirectApFormat.FromSettings("n", Demo, "5GHz", 0);
        Assert.Equal("WPA2PSK", c.Auth);
        Assert.False(c.Transition);
        Assert.Equal("WPA2", DirectApFormat.AuthText(c));
    }

    [Fact]
    public void FromSettings_TakesBandAndChannel()
    {
        var c = DirectApFormat.FromSettings("AirBridge-Test", Demo, "5GHz", 149);
        Assert.Equal(new DirectApConfig("AirBridge-Test", Demo, 2, 149, "WPA2PSK", false), c);
        Assert.Equal(0, DirectApFormat.FromSettings("x", Demo, "2.4GHz", 149).Channel);
        Assert.Equal(1, DirectApFormat.FromSettings("x", Demo, "2.4GHz", 0).Band);
    }

    [Fact]
    public void Config_ToString_NeverShowsThePassphrase()
    {
        var c = DirectApFormat.FromSettings("AirBridge-Test", Demo, "5GHz", 36);
        Assert.DoesNotContain(Demo, c.ToString());
        Assert.Contains("AirBridge-Test", c.ToString());
    }

    [Fact]
    public void MacText_IsLowerCaseWithColons() => Assert.Equal("be:22:28:c8:6d:36", DirectApFormat.MacText(Dev));

    [Fact]
    public void Profile_IsExactlyWhatWindowsHotspotServiceSends()
    {
        var c = DirectApFormat.FromSettings("AirBridge-Test", Demo, "5GHz", 0);
        Assert.Equal(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><WFDProfile xmlns=\"http://www.microsoft.com/networking/WiFiDirect/profile/v1\">"
            + "  <groupName>WindowsPhoneSoftAPGroup</groupName>  <groupID>    <deviceAddress>be:22:28:c8:6d:36</deviceAddress>    <SSID>AirBridge-Test</SSID>  </groupID>"
            + "  <persistent>true</persistent>  <localSettings>    <role>GroupOwner</role>    <deviceAddress>be:22:28:c8:6d:36</deviceAddress>  </localSettings>"
            + "  <security>   <authentication>WPA2PSK</authentication>   <encryption>AES</encryption>   <transitionMode>false</transitionMode>"
            + "    <groupKey>      <keyType>passPhrase</keyType>      <protected>false</protected>      <keyMaterial>" + Demo + "</keyMaterial>    </groupKey>  </security></WFDProfile>",
            DirectApFormat.ProfileXml(Dev, c));
    }

    /// <summary>The profile text itself still follows Windows' hotspot service for every security it can name.</summary>
    [Theory]
    [InlineData("WPA3SAE", true, "true", "WPA2/WPA3")]
    [InlineData("WPA3SAE", false, "false", "WPA3")]
    [InlineData("WPA2PSK", false, "false", "WPA2")]
    public void Profile_Security(string auth, bool transition, string transitionText, string shown)
    {
        var c = new DirectApConfig("n", Demo, 2, 0, auth, transition);
        var x = Parse(DirectApFormat.ProfileXml(Dev, c));
        Assert.Equal(auth, Value(x, "authentication"));
        Assert.Equal(transitionText, Value(x, "transitionMode"));
        Assert.Equal("AES", Value(x, "encryption"));
        Assert.Equal(shown, DirectApFormat.AuthText(c));
    }

    [Theory]
    [InlineData("Tom & Jerry's <VR>")]
    [InlineData("a\"b")]
    [InlineData("客厅 VR")]
    [InlineData("ヘッドセット")]
    public void Profile_NamesAndPassphrasesWithMarkupCharacters_SurviveAsText(string text)
    {
        var c = new DirectApConfig(text, text + "12345678", 2, 0, "WPA2PSK", false);
        var x = Parse(DirectApFormat.ProfileXml(Dev, c));
        Assert.Equal(text, Value(x, "SSID"));
        Assert.Equal(text + "12345678", Value(x, "keyMaterial"));
    }

    [Fact]
    public void Escape_OnlyTheFiveMarkupCharacters_LikeWindows()
    {
        Assert.Equal("&lt;&gt;&amp;&quot;&apos;", DirectApFormat.Escape("<>&\"'"));
        Assert.Equal("客厅 VR-5G_1", DirectApFormat.Escape("客厅 VR-5G_1"));
    }

    [Fact]
    public void StartParams_BandOnly_IsWhatWindowsHotspotServiceSends()
    {
        var p = DirectApFormat.StartParams(DirectApFormat.Band5, Array.Empty<int>());
        Assert.Equal(new byte[]
        {
            0x01, 0x01, 0x20, 0x00,   // type 1, revision 1, size 0x20
            0x01, 0x00, 0x01, 0x00,
            0x01, 0x00, 0x00, 0x00,   // one band entry
            0x1C, 0x00, 0x00, 0x00,   // at offset 0x1C
            0x08, 0x00, 0x00, 0x00,   // 8 bytes
            0x00, 0x00, 0x00, 0x00,
            0x08, 0x00, 0x00, 0x00,
            0x02, 0x00, 0x00, 0x00,   // band: 5 GHz
            0x00, 0x00, 0x00, 0x00,   // no channel list: the driver chooses
        }, p);
    }

    [Fact]
    public void StartParams_WithAChannel()
    {
        var p = DirectApFormat.StartParams(DirectApFormat.Band5, new[] { 149 });
        Assert.Equal(0x1C + 12, p.Length);
        Assert.Equal(12, BitConverter.ToInt32(p, 0x10));
        Assert.Equal(12, BitConverter.ToInt32(p, 0x18));
        Assert.Equal(2, BitConverter.ToInt32(p, 0x1C));
        Assert.Equal(1, BitConverter.ToInt32(p, 0x20));
        Assert.Equal(149, BitConverter.ToInt32(p, 0x24));
        // the lengths the Wi-Fi service checks: head + entries == the whole block
        Assert.Equal(p.Length, BitConverter.ToInt32(p, 0xC) + BitConverter.ToInt32(p, 0x10));
    }

    [Fact]
    public void ParseGroup_ReadsBssidAndName()
    {
        var info = new byte[0x30];
        BitConverter.GetBytes(0x300101).CopyTo(info, 0);
        new byte[] { 0xFE, 0x22, 0x28, 0xC8, 0x6D, 0x36 }.CopyTo(info, 4);
        var name = "ABProbe-i2"u8.ToArray();
        BitConverter.GetBytes(name.Length).CopyTo(info, 0xC);
        name.CopyTo(info, 0x10);
        Assert.Equal(("fe:22:28:c8:6d:36", "ABProbe-i2"), DirectApFormat.ParseGroup(info));
    }

    [Fact]
    public void ParseGroup_GarbageIsNotAnAnswer()
    {
        Assert.Null(DirectApFormat.ParseGroup(new byte[8]));
        var info = new byte[0x30];
        BitConverter.GetBytes(77).CopyTo(info, 0xC);
        Assert.Null(DirectApFormat.ParseGroup(info));
    }

    [Theory]
    [InlineData(5023u, true)]          // the adapter is not ready yet (just arrived, radio still off)
    [InlineData(21u, true)]
    [InlineData(1167u, true)]
    [InlineData(0x80342002u, true)]
    [InlineData(1206u, false)]         // a profile the service does not accept: waiting does not help
    [InlineData(87u, false)]
    public void Exception_NotReady(uint code, bool notReady)
    {
        var ex = new DirectApException("start", code);
        Assert.Equal(notReady, ex.NotReady);
        Assert.StartsWith("start: ", ex.Message);
        Assert.Contains(code.ToString(), ex.Message);
    }

    [Fact]
    public void Available_NeverThrows()
    {
        bool a = DirectAp.Available;
        Assert.Equal(a, DirectAp.Available);
    }

    [Fact]
    public void NewObject_IsNotRunning_AndStopIsHarmless()
    {
        using var ap = new DirectAp();
        Assert.False(ap.IsRunning);
        ap.Stop();
        ap.Stop();
        Assert.False(ap.IsRunning);
        Assert.Null(ap.Config);
    }

    /// <summary>
    /// 2026-12-27: Windows keeps the access point on the air when the process that started it is killed. The note on disk
    /// is how the next run knows (the removal itself talks to the Wi-Fi service and is tested on hardware, not here).
    /// </summary>
    [Fact]
    public void LeftBehind_FollowsTheNoteOnDisk()
    {
        var path = Path.Combine(Path.GetTempPath(), "vrab-direct-" + Guid.NewGuid().ToString("N") + ".on");
        try
        {
            using var ap = new DirectAp { MarkerPath = path };
            Assert.False(ap.LeftBehind);
            File.WriteAllText(path, "x");
            Assert.True(ap.LeftBehind);
            ap.Stop();                       // nothing was started by this object: the note is not its to remove
            Assert.True(ap.LeftBehind);
            ap.StopIfIdle();
            Assert.True(File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LeftBehind_KnowsWhenTheAccessPointWasStarted()
    {
        var path = Path.Combine(Path.GetTempPath(), "vrab-direct-" + Guid.NewGuid().ToString("N") + ".on");
        try
        {
            using var ap = new DirectAp { MarkerPath = path };
            Assert.Null(ap.LeftBehindSinceUtc);
            File.WriteAllText(path, "2026-12-27T05:00:00.0000000Z");
            Assert.Equal(new DateTime(2026, 12, 27, 5, 0, 0, DateTimeKind.Utc), ap.LeftBehindSinceUtc);
            File.WriteAllText(path, "x");
            Assert.True(ap.LeftBehind);
            Assert.Null(ap.LeftBehindSinceUtc);
            ap.ForgetLeftBehind();
            Assert.False(File.Exists(path));
            Assert.False(ap.LeftBehind);
        }
        finally { File.Delete(path); }
    }

    /// <summary>A restart of the PC ends every access point: a note older than that has nothing left to clear.</summary>
    [Fact]
    public void CanStillBeOn_NotAcrossARestartOfThePc()
    {
        var boot = new DateTime(2026, 12, 27, 8, 0, 0, DateTimeKind.Utc);
        Assert.False(DirectAp.CanStillBeOn(boot.AddHours(-3), boot));
        Assert.True(DirectAp.CanStillBeOn(boot.AddMinutes(5), boot));
        Assert.True(DirectAp.CanStillBeOn(boot.AddSeconds(-20), boot));   // clocks are not that exact
        Assert.True(DirectAp.CanStillBeOn(null, boot));
    }

    /// <summary>
    /// The direct access point ends with the app; an instance that starts moments later (after an update or a
    /// reinstall) starts it again when the old one left a note. An old note, or one from before Windows was restarted,
    /// must not start a hotspot.
    /// </summary>
    [Fact]
    public void Resume_NoteIsGoodForAMomentAndReadOnce()
    {
        var path = Path.Combine(Path.GetTempPath(), "vrab-resume-" + Guid.NewGuid().ToString("N") + ".note");
        var t0 = new DateTime(2026, 12, 27, 5, 0, 0, DateTimeKind.Utc);
        var boot = t0.AddDays(-2);
        try
        {
            Assert.False(DirectResume.Take(path, t0, boot));                 // no note
            DirectResume.Write(path, t0);
            Assert.True(DirectResume.Take(path, t0.AddSeconds(8), boot));
            Assert.False(File.Exists(path));
            Assert.False(DirectResume.Take(path, t0.AddSeconds(9), boot));   // read once

            DirectResume.Write(path, t0);
            Assert.False(DirectResume.Take(path, t0.AddMinutes(10), boot));  // too old
            Assert.False(File.Exists(path));

            DirectResume.Write(path, t0);
            Assert.False(DirectResume.Take(path, t0.AddSeconds(90), t0.AddSeconds(40)));   // Windows was restarted in between
            Assert.False(File.Exists(path));

            File.WriteAllText(path, "x");
            Assert.False(DirectResume.Take(path, t0, boot));                 // unreadable
            Assert.False(File.Exists(path));

            Assert.False(DirectResume.Take(null, t0, boot));
            DirectResume.Write(null, t0);                                    // no path: nothing happens
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(119, true)]
    [InlineData(121, false)]
    [InlineData(-3, true)]      // clocks are not that exact
    [InlineData(-60, false)]    // a note from the future is not trusted
    public void Resume_Fresh(int secondsAfter, bool fresh)
    {
        var t0 = new DateTime(2026, 12, 27, 5, 0, 0, DateTimeKind.Utc);
        Assert.Equal(fresh, DirectResume.Fresh(t0, t0.AddSeconds(secondsAfter)));
    }

    [Fact]
    public void LeftBehind_WithoutANotePath_IsNever()
    {
        using var ap = new DirectAp();
        Assert.Null(ap.MarkerPath);
        Assert.False(ap.LeftBehind);
    }

    private static XElement Parse(string xml) => XDocument.Parse(xml).Root!;
    private static string Value(XElement root, string name) => root.Descendants().Single(e => e.Name.LocalName == name).Value;
}

/// <summary>Who counts as connected to the direct access point (it has no device list of its own).</summary>
public class DirectClientsTests
{
    private static readonly IPAddress Go = IPAddress.Parse("192.168.137.1");
    private static readonly IPAddress Mask = IPAddress.Parse("255.255.255.0");
    private static readonly DateTime T0 = new(2026, 12, 27, 5, 0, 0, DateTimeKind.Utc);

    private static DhcpLease Lease(string mac, string ip, DateTime lastSeen, string? name = null) =>
        new() { Mac = mac, Ip = ip, HostName = name, LastSeen = lastSeen, Expires = lastSeen.AddHours(1) };

    private static NeighborEntry Neighbor(string ip, string mac, NeighborState state = NeighborState.Stale) =>
        new(31, IPAddress.Parse(ip), mac, state);

    [Fact]
    public void DeviceThatJustGotItsAddress_IsConnected()
    {
        var dc = new DirectClients((_, _) => null, a => a());
        var list = dc.Update(Go, Mask, new[] { Lease("AA-BB-CC-00-00-01", "192.168.137.20", T0, "Quest-3") }, Array.Empty<NeighborEntry>(), T0.AddSeconds(2));
        var c = Assert.Single(list);
        Assert.Equal("AA-BB-CC-00-00-01", c.Mac);
        Assert.Equal(new[] { "Quest-3" }, c.HostNames);
    }

    [Fact]
    public void DeviceThatAnswers_StaysConnected_LongAfterItsLastAddressRequest()
    {
        var now = T0;
        var dc = new DirectClients((ip, _) => ip.ToString() == "192.168.137.20" ? "AA-BB-CC-00-00-01" : null, a => a(), () => now);
        var leases = new[] { Lease("AA-BB-CC-00-00-01", "192.168.137.20", T0) };
        for (int i = 1; i <= 10; i++)
        {
            now = T0.AddMinutes(5 * i);   // the lease is not renewed for 50 minutes; the device answers every round
            Assert.Single(dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), now));
        }
    }

    [Fact]
    public void DeviceThatNoLongerAnswers_IsGoneAfterAFewSeconds()
    {
        var dc = new DirectClients((_, _) => null, a => a());
        var leases = new[] { Lease("AA-BB-CC-00-00-01", "192.168.137.20", T0) };
        Assert.Single(dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0.AddSeconds(4)));
        Assert.Empty(dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0 + DirectClients.OnlineFor + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void DeviceWithAFixedAddress_IsFoundThroughTheNeighborTable()
    {
        var dc = new DirectClients((ip, _) => ip.ToString() == "192.168.137.77" ? "AA-BB-CC-00-00-02" : null, a => a(), () => T0);
        var n = new[] { Neighbor("192.168.137.77", "AA-BB-CC-00-00-02") };
        var c = Assert.Single(dc.Update(Go, Mask, Array.Empty<DhcpLease>(), n, T0));
        Assert.Equal("AA-BB-CC-00-00-02", c.Mac);
        Assert.Empty(c.HostNames);
    }

    [Fact]
    public void OtherNetworks_Broadcast_AndThePcItself_AreNeverDevices()
    {
        var asked = new List<string>();
        var dc = new DirectClients((ip, _) => { asked.Add(ip.ToString()); return "AA-BB-CC-00-00-09"; }, a => a());
        var n = new[]
        {
            Neighbor("192.168.137.1", "02-E0-4C-68-00-01"),      // the hotspot adapter itself
            Neighbor("192.168.137.255", "FF-FF-FF-FF-FF-FF"),
            Neighbor("192.168.1.1", "AA-BB-CC-00-00-03"),        // the home router, another network
            Neighbor("224.0.0.22", "01-00-5E-00-00-16"),
        };
        var leases = new[] { Lease("AA-BB-CC-00-00-04", "192.168.1.50", T0), Lease("AA-BB-CC-00-00-05", "not an address", T0) };
        Assert.Empty(dc.Update(Go, Mask, leases, n, T0));
        Assert.Empty(asked);
    }

    [Fact]
    public void ExpiredOrReleasedLeases_AreNotAsked()
    {
        var asked = new List<string>();
        var dc = new DirectClients((ip, _) => { asked.Add(ip.ToString()); return null; }, a => a());
        var expired = new DhcpLease { Mac = "AA-BB-CC-00-00-06", Ip = "192.168.137.30", LastSeen = T0.AddHours(-3), Expires = T0.AddHours(-2) };
        var released = new DhcpLease { Mac = "AA-BB-CC-00-00-07", Ip = "192.168.137.31", LastSeen = T0, Expires = T0.AddHours(1), Released = true };
        Assert.Empty(dc.Update(Go, Mask, new[] { expired, released }, Array.Empty<NeighborEntry>(), T0));
        Assert.Empty(asked);
    }

    [Fact]
    public void OneQuestionPerAddressAtATime()
    {
        var pending = new List<Action>();
        int asked = 0;
        var dc = new DirectClients((_, _) => { asked++; return null; }, a => pending.Add(a));
        var leases = new[] { Lease("AA-BB-CC-00-00-01", "192.168.137.20", T0) };
        for (int i = 0; i < 5; i++) dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0.AddSeconds(i));
        Assert.Single(pending);          // the first question is still out: no second one
        pending[0]();
        Assert.Equal(1, asked);
        dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0.AddSeconds(6));
        Assert.Equal(2, pending.Count);  // answered (or timed out): the next round asks again
    }

    [Fact]
    public void Reset_ForgetsEverybody()
    {
        var dc = new DirectClients((_, _) => null, a => a());
        var leases = new[] { Lease("AA-BB-CC-00-00-01", "192.168.137.20", T0) };
        Assert.Single(dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0.AddSeconds(1)));
        dc.Reset();
        // the lease's own time stamp is still fresh, so the device is found again at once ...
        Assert.Single(dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0.AddSeconds(2)));
        dc.Reset();
        // ... but not when that is long ago and nothing answers
        Assert.Empty(dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0.AddMinutes(2)));
    }

    [Fact]
    public void AProbeThatThrows_DoesNotBreakTheRound()
    {
        var dc = new DirectClients((_, _) => throw new InvalidOperationException("boom"), a => a());
        var leases = new[] { Lease("AA-BB-CC-00-00-01", "192.168.137.20", T0) };
        Assert.Single(dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0.AddSeconds(1)));
        Assert.Single(dc.Update(Go, Mask, leases, Array.Empty<NeighborEntry>(), T0.AddSeconds(2)));   // and the next question goes out again
    }
}
