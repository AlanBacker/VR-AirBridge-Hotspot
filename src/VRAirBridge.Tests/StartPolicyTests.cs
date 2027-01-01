using VRAirBridge.Core;
using VRAirBridge.Core.Hotspot;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>When the hotspot may be started and how a start is judged (the timing rules behind the 1.0.5 fixes).</summary>
public class StartPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 24, 11, 34, 0, DateTimeKind.Utc);
    private static DateTime Ago(double s) => Now.AddSeconds(-s);

    [Fact]
    public void NothingHappenedLately_StartsAtOnce()
    {
        Assert.Equal(0, StartPolicy.WaitBeforeStart(Now, null, null, null));
        Assert.Equal(0, StartPolicy.WaitBeforeStart(Now, Ago(3600), Ago(600), Ago(86400)));
    }

    /// <summary>2026-12-24 11:33:55: the hotspot was started the moment the D-Link came back, and Wi-Fi Direct was moved while it re-enumerated.</summary>
    [Fact]
    public void DongleJustArrived_Waits()
    {
        Assert.Equal(StartPolicy.DongleStableSeconds - 1, StartPolicy.WaitBeforeStart(Now, Ago(1), null, null), 3);
        Assert.Equal(0, StartPolicy.WaitBeforeStart(Now, Ago(StartPolicy.DongleStableSeconds), null, null), 3);
    }

    /// <summary>2026-12-19 12:07:44: the hotspot was started right after "Repair network" restarted ICS, and the service crashed.</summary>
    [Fact]
    public void IcsJustStarted_Waits()
    {
        Assert.Equal(StartPolicy.SettleAfterIcsStartSeconds - 0.3, StartPolicy.WaitBeforeStart(Now, null, null, Ago(0.3)), 3);
    }

    [Fact]
    public void SeveralReasons_TheLongestWaitWins()
    {
        double w = StartPolicy.WaitBeforeStart(Now, Ago(7), Ago(1), Ago(100));
        Assert.Equal(StartPolicy.SettleAfterMoveSeconds - 1, w, 3);
    }

    [Fact]
    public void TimeInTheFuture_NeverWaitsLongerThanTheRule()
    {
        Assert.Equal(StartPolicy.DongleStableSeconds, StartPolicy.WaitBeforeStart(Now, Now.AddHours(2), null, null), 3);
    }

    /// <summary>2026-12-12: "Wi-Fi radio off" twice right after the move, then the hotspot came up by itself.</summary>
    [Fact]
    public void RadioOff_ShortlyAfterArrivalOrMove_IsNotAFailure()
    {
        Assert.True(StartPolicy.IsRadioOffTransient(Now, Ago(10), null, 0));
        Assert.True(StartPolicy.IsRadioOffTransient(Now, Ago(3600), Ago(20), 1));
        Assert.False(StartPolicy.IsRadioOffTransient(Now, Ago(3600), Ago(600), 0));
        Assert.False(StartPolicy.IsRadioOffTransient(Now, null, null, 0));
        Assert.False(StartPolicy.IsRadioOffTransient(Now, Ago(10), null, StartPolicy.RadioOffQuietRetries));
    }

    /// <summary>It used to be tried every four seconds for ever.</summary>
    [Fact]
    public void EnablingADisabledDongle_BacksOff()
    {
        Assert.Equal(new[] { 0, 8, 15, 30, 60, 60 }, new[] { 0, 1, 2, 3, 4, 9 }.Select(StartPolicy.EnableRetrySeconds));
    }

    private static async Task<(bool Result, int Samples)> Watch(params HotspotState[] states)
    {
        int i = 0, delays = 0;
        bool r = await StartPolicy.StaysOnAsync(() => states[Math.Min(i++, states.Length - 1)], _ => { delays++; return Task.CompletedTask; });
        return (r, delays);
    }

    [Fact]
    public async Task StaysOn_IsWatchedForTheWholeTime()
    {
        var (ok, samples) = await Watch(HotspotState.On);
        Assert.True(ok);
        Assert.Equal((int)Math.Ceiling(StartPolicy.VerifySeconds * 2), samples);
    }

    /// <summary>2026-12-19: every start reported success and the hosted network stopped again 1.5 to 2 seconds later.</summary>
    [Fact]
    public async Task OnThenOff_IsCaughtEarly()
    {
        var (ok, samples) = await Watch(HotspotState.On, HotspotState.On, HotspotState.Off);
        Assert.False(ok);
        Assert.True(samples < StartPolicy.VerifySeconds * 2);
    }

    [Fact]
    public async Task NeverOn_Fails()
    {
        Assert.False((await Watch(HotspotState.Off)).Result);
        Assert.False((await Watch(HotspotState.InTransition)).Result);
    }

    [Fact]
    public async Task OneOffSample_ThenOnAgain_IsFine()
    {
        Assert.True((await Watch(HotspotState.On, HotspotState.Off, HotspotState.On)).Result);
        Assert.True((await Watch(HotspotState.InTransition, HotspotState.InTransition, HotspotState.On)).Result);
    }

    [Fact]
    public void Tunables_CanBeReadAndChangedByName()
    {
        double before = StartPolicy.PinWatchSeconds;
        try
        {
            Assert.Equal(before, StartPolicy.Tunable("pinwatchseconds"));
            Assert.Equal(3, StartPolicy.Tunable(nameof(StartPolicy.PinWatchSeconds), 3));
            Assert.Equal(3, StartPolicy.PinWatchSeconds);
            Assert.Equal(3, StartPolicy.Tunable(nameof(StartPolicy.PinWatchSeconds), -1));   // out of range: unchanged
            Assert.Null(StartPolicy.Tunable("NoSuchThing", 1));
            foreach (var n in StartPolicy.TunableNames) Assert.NotNull(StartPolicy.Tunable(n));
        }
        finally { StartPolicy.PinWatchSeconds = before; }
    }

    [Fact]
    public void FallbackAddress_IsNotSetBeforeTwelveRealSeconds()
    {
        Assert.True(StartPolicy.GoIpFallbackSeconds >= 12);
    }
}
