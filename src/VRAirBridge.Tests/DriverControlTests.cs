using VRAirBridge.Core.Hotspot;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>
/// The requests to the driver's control device. The driver trusts the lengths inside them, so the bytes are pinned down
/// here exactly as they were read from the driver file (devtools/re-driver-knobs.md).
/// </summary>
public class DriverControlTests
{
    private const string Adapter = "{9D67ABD4-2387-454F-8070-194D9A85360B}";

    [Theory]
    [InlineData("1.27.831.2023", true)]
    [InlineData(" 1.27.831.2023 ", true)]
    [InlineData("1.27.831.2024", false)]
    [InlineData("6001.16.129.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheKnownDriverVersion(string? version, bool supported) => Assert.Equal(supported, DriverControl.Supported(version));

    [Fact]
    public void DevicePath_CarriesTheAdaptersGuid()
    {
        Assert.Equal(@"\\.\Realtek_Wifi_Device{9d67abd4-2387-454f-8070-194d9a85360b}", DriverControl.DevicePath(Adapter));
        Assert.Equal(DriverControl.DevicePath(Adapter), DriverControl.DevicePath(Adapter.Trim('{', '}')));
        Assert.Null(DriverControl.DevicePath(""));
        Assert.Null(DriverControl.DevicePath(null));
        Assert.Null(DriverControl.DevicePath(@"x\..\PhysicalDrive0"));   // nothing but a GUID ever gets into the name
    }

    [Fact]
    public void Frame_IsRealteksHeaderTheDataAndTwoSpareBytes()
    {
        var f = DriverControl.Frame(0x11223344, 5, new byte[] { 0xA1, 0xA2, 0xA3 });
        Assert.Equal(new byte[] { 0x44, 0x33, 0x22, 0x11, 5, 0, 1, 0, 3, 0, 0xA1, 0xA2, 0xA3, 0, 0 }, f);
    }

    [Fact]
    public void InfoRequest_IsLongEnoughForTheDriver()
    {
        var f = DriverControl.InfoRequest(7);
        Assert.True(f.Length >= 0x20);          // the driver refuses anything shorter
        Assert.Equal(0, f[4] | f[5]);           // request type 0
        Assert.All(f.Skip(10), b => Assert.Equal(0, b));
    }

    [Fact]
    public void ParseInfo_ReadsTheBuildAndTheGuid()
    {
        var reply = new byte[0x20];
        reply[4] = 0x76; reply[5] = 0x42; reply[6] = 0x01; reply[7] = 0x10;
        reply[8] = 1;
        Guid.Parse(Adapter).ToByteArray().CopyTo(reply, 16);
        var info = DriverControl.ParseInfo(reply);
        Assert.NotNull(info);
        Assert.Equal(Guid.Parse(Adapter), info!.Adapter);
        Assert.Equal(0x10014276u, info.Build);
        Assert.Null(DriverControl.ParseInfo(reply.AsSpan(0, 0x1F)));
        Assert.Null(DriverControl.ParseInfo(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void RegionRequest_EveryLengthDescribesWhatIsSent()
    {
        var f = DriverControl.RegionRequest(0x1234, DriverControl.RadarRegion);
        uint U32(int at) => BitConverter.ToUInt32(f, at);
        int dataLength = BitConverter.ToUInt16(f, 8);

        Assert.Equal(0x1234u, U32(0));
        Assert.Equal(5, BitConverter.ToUInt16(f, 4));            // "query an OID"
        Assert.Equal(1, f[6]);
        Assert.Equal(10 + dataLength + 2, f.Length);             // header, data, two spare bytes
        Assert.Equal(0xFF0106A4u, U32(10));                       // the private OID
        int bufferLength = (int)U32(14);
        Assert.Equal(dataLength - 8, bufferLength);               // the OID's buffer is the rest of the data, to the byte
        Assert.True(bufferLength >= 0x18);                        // the handler reads up to byte 0x17 of it

        int c = 18;
        Assert.Equal(0x803Bu, U32(c));                            // regulatory domain
        Assert.Equal(4u, U32(c + 4));                             // customer: VR
        Assert.Equal(0u, U32(c + 8));                             // the driver's core layer
        Assert.Equal(8u, U32(c + 12));                            // payload length
        Assert.Equal(1u, U32(c + 16));                            // set
        Assert.Equal(0x50u, U32(c + 20));                         // the domain
        Assert.All(f.Skip(c + 24), b => Assert.Equal(0, b));
    }

    [Fact]
    public void NothingIsSentToAnUnknownDriver()
    {
        var (sent, error) = DriverControl.SetRegion(Adapter, "1.27.900.2024", DriverControl.RadarRegion);
        Assert.False(sent);
        Assert.Contains("1.27.900.2024", error);
        Assert.False(DriverControl.SetRegion(Adapter, null, DriverControl.RadarRegion).Sent);
    }
}
