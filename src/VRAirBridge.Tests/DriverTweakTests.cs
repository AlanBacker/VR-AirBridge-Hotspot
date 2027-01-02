using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Net;
using VRAirBridge.Core.Settings;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>
/// Driver tweaks: hidden settings of the D-Link's driver, written into its driver key. What matters most is that every
/// value the app writes can be put back exactly, and that hand-written settings stay off until the user accepted the
/// responsibility for them.
/// </summary>
public class DriverTweakTests
{
    private static readonly IReadOnlyDictionary<string, string> Nothing = new Dictionary<string, string>();

    private static Func<string, string?> Key(Dictionary<string, string> reg) => n => reg.TryGetValue(n, out var v) ? v : null;

    private static void Apply(Dictionary<string, string> reg, DriverTweakPlan plan)
    {
        foreach (var w in plan.Writes)
            if (w.Value == null) reg.Remove(w.Name); else reg[w.Name] = w.Value;
    }

    /// <summary>Beamforming, and hand-written settings with the responsibility accepted.</summary>
    private static TweakSettings With(bool beamforming, params (string Name, string Value)[] extra)
    {
        var t = new TweakSettings { Beamforming = beamforming, RiskAccepted = extra.Length > 0 };
        foreach (var (n, v) in extra) t.Extra[n] = v;
        return t;
    }

    [Fact]
    public void NothingSwitchedOn_NothingIsWritten()
    {
        var plan = DriverTweaks.Plan(DriverTweaks.Wanted(new TweakSettings()), _ => null, Nothing);
        Assert.Empty(plan.Writes);
        Assert.Empty(plan.Originals);
        Assert.False(plan.RestartAdapter);
    }

    [Fact]
    public void Beamforming_WritesItsValues_AndRemembersWhatWasThere()
    {
        // the INF sets the two masks (receive side only); "phl_ap_ps" does not exist in the key
        var reg = new Dictionary<string, string> { ["WifiBeamform_phy0"] = "340", ["Wifi_RoleCap_BF"] = "68" };
        var plan = DriverTweaks.Plan(DriverTweaks.Wanted(With(true, ("phl_ap_ps", "0"))), Key(reg), Nothing);
        Assert.True(plan.RestartAdapter);
        Assert.Equal(new[] { "phl_ap_ps", "WifiBeamform_phy0", "Wifi_RoleCap_BF" }, plan.Writes.Select(w => w.Name));
        Assert.Equal("340", plan.Originals["WifiBeamform_phy0"]);
        Assert.Equal("", plan.Originals["phl_ap_ps"]);   // "" = there was no such value
        Apply(reg, plan);
        Assert.Equal("476", reg["WifiBeamform_phy0"]);
        Assert.Equal("204", reg["Wifi_RoleCap_BF"]);
        Assert.Equal("0", reg["phl_ap_ps"]);
    }

    [Fact]
    public void SecondRound_WritesNothing_AndKeepsTheOriginals()
    {
        var reg = new Dictionary<string, string> { ["WifiBeamform_phy0"] = "340" };
        var wanted = DriverTweaks.Wanted(With(true));
        var first = DriverTweaks.Plan(wanted, Key(reg), Nothing);
        Apply(reg, first);
        var second = DriverTweaks.Plan(wanted, Key(reg), first.Originals);
        Assert.Empty(second.Writes);
        Assert.Equal("340", second.Originals["WifiBeamform_phy0"]);   // not "476": the first original stays
    }

    [Fact]
    public void SwitchedOff_EveryValueGoesBackToWhatItWas()
    {
        var before = new Dictionary<string, string> { ["WifiBeamform_phy0"] = "340", ["Wifi_RoleCap_BF"] = "68", ["EnableAdaptivity"] = "2" };
        var reg = new Dictionary<string, string>(before);
        var p1 = DriverTweaks.Plan(DriverTweaks.Wanted(With(true, ("EnableAdaptivity", "0"), ("EnableTxPowerLimit", "0"))), Key(reg), Nothing);
        Apply(reg, p1);
        Assert.Equal("0", reg["EnableAdaptivity"]);
        Assert.Equal("0", reg["EnableTxPowerLimit"]);
        var p2 = DriverTweaks.Plan(DriverTweaks.Wanted(new TweakSettings()), Key(reg), p1.Originals);
        Apply(reg, p2);
        Assert.Empty(p2.Originals);
        Assert.Equal(before.OrderBy(p => p.Key), reg.OrderBy(p => p.Key));   // values that did not exist are gone again
    }

    [Fact]
    public void OneOfTwoSwitchedOff_OnlyItsValuesGoBack()
    {
        var reg = new Dictionary<string, string>();
        var p1 = DriverTweaks.Plan(DriverTweaks.Wanted(With(true, ("phl_ap_ps", "0"))), Key(reg), Nothing);
        Apply(reg, p1);
        var p2 = DriverTweaks.Plan(DriverTweaks.Wanted(With(false, ("phl_ap_ps", "0"))), Key(reg), p1.Originals);
        Assert.Equal(new[] { new DriverWrite("WifiBeamform_phy0", null), new DriverWrite("Wifi_RoleCap_BF", null) }, p2.Writes);
        Assert.DoesNotContain("WifiBeamform_phy0", p2.Originals.Keys);
        Assert.Contains("phl_ap_ps", p2.Originals.Keys);
    }

    // ---- the driver key as a whole: values and the note of what they replaced

    private sealed class FakeKey
    {
        public readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Order = new();
        public readonly HashSet<string> Refuse = new(StringComparer.OrdinalIgnoreCase);
        public string? Read(string name) => Values.TryGetValue(name, out var v) ? v : null;
        public string? Write(string name, string? value)
        {
            if (Refuse.Contains(name)) return "access denied";
            Order.Add(name);
            if (value == null) Values.Remove(name); else Values[name] = value;
            return null;
        }
        public DriverTweakResult Apply(TweakSettings t) => DriverTweaks.Apply(Read, Write, DriverTweaks.Wanted(t));
    }

    [Fact]
    public void Apply_RemembersInTheDriverKeyItself_BeforeTheFirstValueChanges()
    {
        var key = new FakeKey { Values = { ["WifiBeamform_phy0"] = "340" } };
        var r = key.Apply(With(true));
        Assert.True(r.Changed);
        Assert.Empty(r.Failed);
        Assert.Equal(DriverTweaks.OriginalsValue, key.Order[0]);
        Assert.Equal("WifiBeamform_phy0=340;Wifi_RoleCap_BF=", key.Values[DriverTweaks.OriginalsValue]);
        Assert.Equal("476", key.Values["WifiBeamform_phy0"]);
        Assert.False(key.Apply(With(true)).Changed);   // a second time: nothing to do
    }

    [Fact]
    public void Apply_SwitchedOff_PutsEverythingBack_AndTheNoteGoesLast()
    {
        var key = new FakeKey { Values = { ["WifiBeamform_phy0"] = "340", ["EnableAdaptivity"] = "2" } };
        key.Apply(With(true, ("EnableAdaptivity", "0")));
        key.Order.Clear();
        var r = key.Apply(new TweakSettings());
        Assert.True(r.Changed);
        Assert.Equal(DriverTweaks.OriginalsValue, key.Order[^1]);
        Assert.Equal(new[] { "EnableAdaptivity", "WifiBeamform_phy0" }, key.Values.Keys.OrderBy(k => k));
        Assert.Equal("340", key.Values["WifiBeamform_phy0"]);
        int writes = key.Order.Count;
        Assert.False(key.Apply(new TweakSettings()).Changed);
        Assert.Equal(writes, key.Order.Count);   // and that last call wrote nothing at all
    }

    [Fact]
    public void Apply_NoteCannotBeWritten_NothingIsChanged()
    {
        var key = new FakeKey { Values = { ["WifiBeamform_phy0"] = "340" } };
        key.Refuse.Add(DriverTweaks.OriginalsValue);
        var r = key.Apply(With(true));
        Assert.False(r.Changed);
        Assert.Equal(2, r.Failed.Count);
        Assert.Equal("340", key.Values["WifiBeamform_phy0"]);
        Assert.Single(key.Values);
    }

    [Fact]
    public void Apply_AValueThatCouldNotBePutBack_StaysInTheNote()
    {
        var key = new FakeKey { Values = { ["WifiBeamform_phy0"] = "340" } };
        key.Apply(With(true));
        key.Refuse.Add("WifiBeamform_phy0");
        var r = key.Apply(new TweakSettings());
        Assert.Single(r.Failed);
        Assert.Equal("WifiBeamform_phy0=340", key.Values[DriverTweaks.OriginalsValue]);
        Assert.Equal("476", key.Values["WifiBeamform_phy0"]);
        key.Refuse.Clear();
        key.Apply(new TweakSettings());
        Assert.Equal("340", Assert.Single(key.Values).Value);
    }

    [Fact]
    public void Originals_RoundTrip_AndOnlyPlainNamesCount()
    {
        var o = new Dictionary<string, string> { ["phl_ap_ps"] = "", ["AcUsbDmaTime"] = "10", ["Odd"] = "a=b;c" };
        var text = DriverTweaks.FormatOriginals(o);
        Assert.Equal("AcUsbDmaTime=10;Odd=a%3Db%3Bc;phl_ap_ps=", text);
        Assert.Equal(o.OrderBy(p => p.Key), DriverTweaks.ParseOriginals(text).OrderBy(p => p.Key));
        // names Windows itself uses in the key, and anything that is not a plain name, never come back
        var p = DriverTweaks.ParseOriginals("EnumPropPages32=evil.dll;CoInstallers32=x;Bad Name=1;=5;" + DriverTweaks.OriginalsValue + "=1;RALvl=3;Long=" + new string('9', 65) + ";junk");
        Assert.Equal(new[] { "Long", "RALvl" }, p.Keys.OrderBy(k => k));
        Assert.Equal("", p["Long"]);   // not a setting's value: back to the driver's default
        Assert.Empty(DriverTweaks.ParseOriginals(null));
    }

    [Fact]
    public void Plan_NeverWritesANameThatIsNotAPlainSetting()
    {
        var originals = new Dictionary<string, string> { ["EnumPropPages32"] = "evil.dll", ["UpperFilters"] = "x", ["RALvl"] = "3" };
        var plan = DriverTweaks.Plan(DriverTweaks.Wanted(new TweakSettings()), _ => "1", originals);
        Assert.Equal(new[] { new DriverWrite("RALvl", "3") }, plan.Writes);
    }

    [Fact]
    public void HandWrittenSettings_CountOnlyAfterTheResponsibilityWasAccepted()
    {
        var t = new TweakSettings();
        t.Extra["RxReorder_PendTime"] = "10";
        t.Extra["EnableTxPowerLimit"] = "0";
        Assert.Empty(DriverTweaks.Wanted(t));
        Assert.Equal("-", DriverTweaks.Describe(t));
        t.RiskAccepted = true;
        var w = DriverTweaks.Wanted(t);
        Assert.Equal("0", w["EnableTxPowerLimit"]);
        Assert.Equal("10", w["RxReorder_PendTime"]);
        Assert.Equal("EnableTxPowerLimit=0, RxReorder_PendTime=10", DriverTweaks.Describe(t));
    }

    [Fact]
    public void Beamforming_NeedsNoConsent_AndAHandWrittenValueWinsOverIt()
    {
        var w = DriverTweaks.Wanted(new TweakSettings { Beamforming = true });
        Assert.Equal("476", w["WifiBeamform_phy0"]);   // 340 (receive side) + VHT and HE beamformer
        Assert.Equal("204", w["Wifi_RoleCap_BF"]);     // 68 + the same two bits
        Assert.Equal(2, w.Count);
        Assert.Equal("340", DriverTweaks.Wanted(With(true, ("WifiBeamform_phy0", "340")))["WifiBeamform_phy0"]);
    }

    [Fact]
    public void ExperimentalOptions_CountOnlyWithTheUsersConsent()
    {
        var t = new TweakSettings { NoPowerLimit = true, NoAdaptivity = true, Dfs = true };
        Assert.Empty(DriverTweaks.Wanted(t));
        Assert.False(DriverTweaks.DfsAllowed(t));
        Assert.Equal("-", DriverTweaks.Describe(t));

        t.RiskAccepted = true;
        var w = DriverTweaks.Wanted(t);
        Assert.Equal("0", w["EnableTxPowerLimit"]);
        Assert.Equal("0", w["EnableAdaptivity"]);
        Assert.Equal(2, w.Count);                       // the radar channels are not a value of the driver key
        Assert.True(DriverTweaks.DfsAllowed(t));
        Assert.Equal("noPowerLimit, noAdaptivity, dfs", DriverTweaks.Describe(t));
        Assert.Equal("noPowerLimit, noAdaptivity", DriverTweaks.Describe(t, driverKeyOnly: true));
        Assert.Empty(DriverTweaks.ValuesOf(DriverTweaks.Dfs));
        Assert.All(DriverTweaks.Risky, r => Assert.Contains(r, DriverTweaks.All));
    }

    [Fact]
    public void ExperimentalOptions_SwitchedOff_TheDriverKeyIsAsBefore()
    {
        var before = new Dictionary<string, string> { ["EnableTxPowerLimit"] = "2" };   // the INF sets the power limit; adaptivity is not in the key
        var reg = new Dictionary<string, string>(before);
        var on = new TweakSettings { RiskAccepted = true, NoPowerLimit = true, NoAdaptivity = true };
        var p1 = DriverTweaks.Plan(DriverTweaks.Wanted(on), Key(reg), Nothing);
        Apply(reg, p1);
        Assert.Equal("0", reg["EnableTxPowerLimit"]);
        Assert.Equal("0", reg["EnableAdaptivity"]);
        on.RiskAccepted = false;                        // "Experimental options" off: both go back
        var p2 = DriverTweaks.Plan(DriverTweaks.Wanted(on), Key(reg), p1.Originals);
        Apply(reg, p2);
        Assert.Equal(before, reg);
        Assert.Empty(p2.Originals);
    }

    [Fact]
    public void EveryValue_IsAPlainNameAndANumber()
    {
        foreach (var tweak in DriverTweaks.All)
        {
            var values = DriverTweaks.ValuesOf(tweak);
            Assert.NotEmpty(values);
            foreach (var v in values) Assert.True(DriverTweaks.ValidExtra(v.Name, v.Value), tweak + ": " + v.Name);
        }
        Assert.Empty(DriverTweaks.ValuesOf("no such tweak"));
    }

    [Theory]
    [InlineData("RxReorder_PendTime", "10", true)]
    [InlineData("phl_ap_ps", "0", true)]
    [InlineData("ForcedUsbMode", "2", false)]          // the app's own USB mode setting
    [InlineData("UsbCurMode", "2", false)]             // the driver's own note, not a setting
    [InlineData("EnumPropPages32", "1", false)]        // not a driver setting: a DLL Windows loads
    [InlineData("UpperFilters", "1", false)]
    [InlineData("NetCfgInstanceId", "1", false)]
    [InlineData("*PhysicalMediaType", "9", false)]
    [InlineData("A", "1", false)]
    [InlineData("Some Name", "1", false)]
    [InlineData("Name\\Sub", "1", false)]
    [InlineData("TxPower", "evil.dll,Entry", false)]   // numbers only
    [InlineData("TxPower", "-1", false)]
    [InlineData("TxPower", "12345678901", false)]
    [InlineData("TxPower", "", false)]
    public void HandWrittenSettings_OnlyPlainNamesAndWholeNumbers(string name, string value, bool ok) =>
        Assert.Equal(ok, DriverTweaks.ValidExtra(name, value));

    [Fact]
    public void Settings_CopyAndCompare()
    {
        var a = new TweakSettings { RiskAccepted = true };
        a.Extra["RALvl"] = "3";
        var b = a.Copy();
        Assert.True(a.Same(b));
        b.Extra["RALvl"] = "4";
        Assert.False(a.Same(b));
        Assert.Equal("3", a.Extra["RALvl"]);   // a copy of its own
        b = a.Copy();
        b.Beamforming = true;
        Assert.False(a.Same(b));
    }

    // ---- the channel of the direct access point

    private static NeighborBss N(int ch, int dbm, int width = 80) =>
        new("net" + ch + dbm, $"AA-BB-CC-00-{ch:X2}-{Math.Abs(dbm):X2}", ch, 5000 + ch * 5, width, dbm, "802.11ax");

    [Fact]
    public void Emptiest_NoScan_LeavesTheChoiceToTheDriver()
    {
        Assert.Equal(0, ChannelPicker.Pick((IReadOnlyList<NeighborBss>?)null));
        Assert.Equal(0, ChannelPicker.Pick((ChannelReport?)null, DateTime.Now));
    }

    [Fact]
    public void Emptiest_EmptyAir_FirstChannelOfTheLowerBlock() =>
        Assert.Equal(36, ChannelPicker.Pick(Array.Empty<NeighborBss>()));

    [Fact]
    public void Emptiest_TakesTheBlockWithLessInIt()
    {
        var air = new[] { N(36, -48), N(44, -71), N(157, -84) };
        Assert.Equal(157, ChannelPicker.Pick(air));   // and sits on the primary channel of the network that is there
        var busyHigh = new[] { N(36, -80), N(149, -50), N(153, -60) };
        Assert.Equal(36, ChannelPicker.Pick(busyHigh));
    }

    [Fact]
    public void Emptiest_NeverARadarBlock()
    {
        // a radar channel is only ever the user's own fixed choice, however empty its block is
        var air = new[] { N(36, -48), N(149, -55) };
        Assert.Equal(36, ChannelPicker.Pick(air));    // equal load: the lower block
        Assert.DoesNotContain(ChannelPicker.Scores(air), x => x.Block.Dfs);
        Assert.False(ChannelInfo.IsDfs(ChannelPicker.Pick(new[] { N(36, -40), N(40, -40), N(149, -40), N(157, -40) })));
    }

    [Fact]
    public void Emptiest_TheHotspotsOwnNameFromAnEarlierScan_IsNotANeighbour()
    {
        var own = new NeighborBss("VR-AirBridge-Demo", "02-E0-4C-68-00-01", 36, 5180, 80, -30, "802.11ax");
        var air = new[] { own, N(149, -70) };
        Assert.Equal(149, ChannelPicker.Pick(air));                             // counted: 36 - 48 looks busier
        Assert.Equal(36, ChannelPicker.Pick(air, "VR-AirBridge-Demo"));          // left out: 36 - 48 is empty
    }

    [Fact]
    public void Emptiest_AStrongNetworkCountsMoreThanSeveralFaintOnes()
    {
        var air = new[] { N(36, -45), N(149, -88), N(153, -88), N(157, -90) };
        Assert.Equal("149–161", ChannelPicker.Scores(air)[0].Block.Name);
    }

    [Fact]
    public void Emptiest_AnOldOrFailedScan_IsNotUsed()
    {
        var now = new DateTime(2027, 1, 1, 20, 0, 0);
        ChannelReport R(DateTime t, string? error = null, string? scanner = "Wi-Fi") =>
            new(t, scanner, null, null, new[] { N(36, -50) }, ChannelInfo.Occupancy(new[] { N(36, -50) }), null, null, Array.Empty<PinCandidate>(), error);
        Assert.Equal(149, ChannelPicker.Pick(R(now.AddMinutes(-3)), now));
        Assert.Equal(0, ChannelPicker.Pick(R(now.AddMinutes(-11)), now));
        Assert.Equal(0, ChannelPicker.Pick(R(now, error: "no adapter"), now));
        Assert.Equal(0, ChannelPicker.Pick(R(now, scanner: null), now));
    }

    [Theory]
    [InlineData(-1, 157, 157)]   // "emptiest": what the app picked
    [InlineData(-1, 0, 0)]       // nothing picked: the driver's choice
    [InlineData(149, 36, 149)]   // a fixed channel stays
    [InlineData(52, 0, 0)]       // a radar channel, from a settings file written by hand: the driver's choice
    [InlineData(100, 0, 0)]
    [InlineData(0, 157, 0)]
    public void ChannelToUse(int setting, int picked, int expected) =>
        Assert.Equal(expected, DirectApFormat.ChannelToUse(setting, picked));

    [Theory]
    [InlineData(100, 0, 100)]    // the radar channels the driver's region has, as a fixed choice
    [InlineData(128, 0, 128)]
    [InlineData(52, 0, 0)]       // no region of the driver frees 52 - 64
    [InlineData(132, 0, 0)]      // no 80 MHz block there
    [InlineData(144, 0, 0)]
    [InlineData(-1, 100, 0)]     // "emptiest" never ends on a radar channel
    [InlineData(-1, 44, 44)]
    [InlineData(157, 0, 157)]
    public void ChannelToUse_WithTheRadarChannelsOn(int setting, int picked, int expected) =>
        Assert.Equal(expected, DirectApFormat.ChannelToUse(setting, picked, radar: true));

    [Fact]
    public void ChannelsOffered_RadarChannelsOnlyWithTheirOption()
    {
        Assert.Equal(DirectApFormat.Channels5, DirectApFormat.ChannelsOffered(false));
        var all = DirectApFormat.ChannelsOffered(true);
        Assert.Equal(new[] { 36, 40, 44, 48, 100, 104, 108, 112, 116, 120, 124, 128, 149, 153, 157, 161 }, all);
        Assert.All(DirectApFormat.Channels5Radar, c => Assert.True(ChannelInfo.IsDfs(c) && DirectApFormat.IsRadarOffered(c)));
        // whole 80 MHz blocks only
        Assert.All(DirectApFormat.Channels5Radar, c => Assert.All(Enumerable.Range(0, 4), i => Assert.True(DirectApFormat.IsRadarOffered(ChannelInfo.BlockOf(c)!.First + 4 * i))));
        Assert.False(DirectApFormat.IsRadarOffered(0));
        Assert.False(DirectApFormat.IsRadarOffered(44));
    }

    [Fact]
    public void Occupancy_WithTheRadarChannelsOn_ListsTheirBlocksAsUsable()
    {
        var occ = ChannelInfo.Occupancy(new[] { N(36, -50), N(100, -60), N(132, -70) });
        Assert.Equal(ChannelInfo.FormatOccupancy(occ), ChannelInfo.FormatOccupancy(occ, radarUsable: false));
        var line = ChannelInfo.FormatOccupancy(occ, radarUsable: true);
        var parts = line.Split(" · ");
        Assert.Equal(6, parts.Length);
        Assert.StartsWith("36–48", parts[0]);
        Assert.StartsWith("100–112", parts[1]);
        Assert.StartsWith("116–128", parts[2]);
        Assert.StartsWith("149–161", parts[3]);
        Assert.StartsWith("52–64", parts[4]);        // still not for the hotspot
        Assert.StartsWith("132–144", parts[5]);
        Assert.Contains(ChannelStrings.DfsBlock, parts[4]);
        Assert.Contains(ChannelStrings.DfsBlock, parts[5]);
        Assert.DoesNotContain(ChannelStrings.DfsBlock, parts[1]);
    }

    [Fact]
    public void ChannelSetting_KeepsEmptiestAndFiveGhzChannels()
    {
        Assert.Equal(-1, DirectApFormat.ChannelSetting(-1));
        Assert.Equal(149, DirectApFormat.ChannelSetting(149));
        Assert.Equal(100, DirectApFormat.ChannelSetting(100));
        Assert.Equal(0, DirectApFormat.ChannelSetting(6));
        Assert.Equal(0, DirectApFormat.ChannelSetting(-2));
        Assert.DoesNotContain(DirectApFormat.Channels5, ChannelInfo.IsDfs);   // none of the channels offered is a radar channel
    }

    // ---- latency test

    [Fact]
    public void Latency_Numbers()
    {
        var r = LatencyResult.From(new double?[] { 2, 4, null, 2, 10 });
        Assert.Equal(5, r.Sent);
        Assert.Equal(1, r.Lost);
        Assert.Equal(20, r.LossPercent);
        Assert.Equal(4.5, r.Average);
        Assert.Equal(4, r.Jitter);          // |4-2| + |2-4| + |10-2| over 3 steps
        Assert.Equal(10, r.Max);
        Assert.Equal(10, r.P99);
        Assert.True(r.Any);
    }

    [Fact]
    public void Latency_NoAnswerAtAll()
    {
        var r = LatencyResult.From(new double?[] { null, null });
        Assert.False(r.Any);
        Assert.Equal(100, r.LossPercent);
        Assert.Equal(0, LatencyResult.From(Array.Empty<double?>()).LossPercent);
    }

    [Fact]
    public void Latency_Poor_IsALostAnswerOrASlowOne()
    {
        Assert.False(LatencyResult.From(new double?[] { 2, 3, 49 }).Poor);
        Assert.True(LatencyResult.From(new double?[] { 2, 3, 50 }).Poor);
        Assert.True(LatencyResult.From(new double?[] { 2, null, 3 }).Poor);
    }

    [Fact]
    public void Latency_Idle_IsLittleTrafficOnTheHotspotAdapter()
    {
        // 10 seconds: 1 Mbit/s is 1 250 000 bytes
        Assert.True(LatencyProbe.IsIdle(1_000, 1_000 + 600, 10));            // a few pings
        Assert.True(LatencyProbe.IsIdle(0, 1_249_999, 10));
        Assert.False(LatencyProbe.IsIdle(0, 1_250_000, 10));
        Assert.False(LatencyProbe.IsIdle(0, 80_000_000, 10));                // streaming
        // counters not readable, or reset in between: not known to be idle
        Assert.False(LatencyProbe.IsIdle(null, 500, 10));
        Assert.False(LatencyProbe.IsIdle(500, null, 10));
        Assert.False(LatencyProbe.IsIdle(9_000, 100, 10));
        Assert.False(LatencyProbe.IsIdle(0, 100, 0));
        Assert.Null(LatencyProbe.AdapterBytes(null));
        Assert.Null(LatencyProbe.AdapterBytes("{00000000-0000-0000-0000-000000000000}"));
    }

    [Fact]
    public void Latency_P99_IgnoresTheOneOutlierInTwoHundred()
    {
        var samples = Enumerable.Repeat<double?>(2, 199).Append(80).ToList();
        var r = LatencyResult.From(samples);
        Assert.Equal(2, r.P99);
        Assert.Equal(80, r.Max);
    }
}
