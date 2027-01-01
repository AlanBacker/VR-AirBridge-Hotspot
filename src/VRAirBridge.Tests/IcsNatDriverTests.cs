using VRAirBridge.Core.SystemSetup;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>
/// 2026-12-24: Windows' sharing driver (ipnat.sys) was left half loaded by a start that failed. Every hotspot then started fine and was switched
/// off by Windows a second later, and the app retried for hours. It must see that state, stop retrying and say that only a
/// restart of Windows helps — and it must not mistake the instant of a normal load or unload for it.
/// </summary>
public class IcsNatDriverTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 14, 17, 0, DateTimeKind.Utc);
    private static DateTime At(double s) => T0.AddSeconds(s);

    [Theory]
    [InlineData(null, null, IcsNatDriverState.Unknown)]
    [InlineData(null, true, IcsNatDriverState.Unknown)]
    [InlineData(false, null, IcsNatDriverState.NotLoaded)]
    [InlineData(false, false, IcsNatDriverState.NotLoaded)]
    [InlineData(true, true, IcsNatDriverState.Loaded)]
    [InlineData(true, false, IcsNatDriverState.Stuck)]
    [InlineData(true, null, IcsNatDriverState.Unknown)]
    public void Classify_ImageInMemoryWithoutDriverObject_IsStuck(bool? image, bool? driverObject, IcsNatDriverState expected) =>
        Assert.Equal(expected, IcsNatDriver.Classify(image, driverObject));

    [Fact]
    public void Probe_NeverThrows_AndChangesNothing()
    {
        var a = IcsNatDriver.Probe();
        var b = IcsNatDriver.Probe();
        Assert.True(Enum.IsDefined(a));
        Assert.True(Enum.IsDefined(b));
    }

    [Fact]
    public void ObjectExists_UnknownDirectory_IsNotAnAnswer() =>
        Assert.Null(IcsNatDriver.ObjectExists(@"\NoSuchDirectory-VRAirBridge", "IPNAT"));

    [Fact]
    public void ObjectExists_ReadsTheKernelNamespace()
    {
        // the root directory can be listed without administrator rights and always holds "Device"
        Assert.True(IcsNatDriver.ObjectExists(@"\", "Device"));
        Assert.True(IcsNatDriver.ObjectExists(@"\", "device"));
        Assert.False(IcsNatDriver.ObjectExists(@"\", "NoSuchObject-VRAirBridge"));
    }

    [Fact]
    public void Watch_OneStuckReading_IsOnlyPending()
    {
        var w = new IcsNatDriverWatch();
        Assert.False(w.Update(IcsNatDriverState.Stuck, At(0)));
        Assert.True(w.Pending);
        Assert.False(w.Stuck);
    }

    [Fact]
    public void Watch_StuckForLongEnough_IsConfirmed()
    {
        var w = new IcsNatDriverWatch();
        w.Update(IcsNatDriverState.Stuck, At(0));
        Assert.False(w.Update(IcsNatDriverState.Stuck, At(IcsNatDriverWatch.ConfirmSeconds - 0.5)));
        Assert.True(w.Update(IcsNatDriverState.Stuck, At(IcsNatDriverWatch.ConfirmSeconds)));
        Assert.True(w.Stuck);
        Assert.False(w.Pending);
    }

    [Theory]
    [InlineData(IcsNatDriverState.Loaded)]
    [InlineData(IcsNatDriverState.NotLoaded)]
    public void Watch_LoadOrUnloadInProgress_IsNotStuck(IcsNatDriverState next)
    {
        // the instant between the image being mapped and the driver object existing, or the reverse on unload
        var w = new IcsNatDriverWatch();
        w.Update(IcsNatDriverState.Stuck, At(0));
        Assert.False(w.Update(next, At(1)));
        Assert.False(w.Pending);
        Assert.False(w.Update(IcsNatDriverState.Stuck, At(IcsNatDriverWatch.ConfirmSeconds + 1)));   // counted from the new sighting
        Assert.True(w.Pending);
    }

    [Fact]
    public void Watch_FailedReading_KeepsWhatWasKnown()
    {
        var w = new IcsNatDriverWatch();
        w.Update(IcsNatDriverState.Stuck, At(0));
        w.Update(IcsNatDriverState.Unknown, At(2));
        Assert.True(w.Pending);
        Assert.True(w.Update(IcsNatDriverState.Stuck, At(4)));
        Assert.True(w.Update(IcsNatDriverState.Unknown, At(6)));
        Assert.Equal(IcsNatDriverState.Unknown, w.Last);
    }

    [Fact]
    public void Watch_ClearsWhenTheDriverCameBack()
    {
        var w = new IcsNatDriverWatch();
        w.Update(IcsNatDriverState.Stuck, At(0));
        w.Update(IcsNatDriverState.Stuck, At(5));
        Assert.True(w.Stuck);
        Assert.False(w.Update(IcsNatDriverState.NotLoaded, At(60)));
        Assert.False(w.Stuck);
    }
}
