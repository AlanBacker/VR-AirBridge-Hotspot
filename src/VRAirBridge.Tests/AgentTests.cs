using System.IO.Pipes;
using System.Text;
using VRAirBridge.Core;
using VRAirBridge.Core.Agent;
using VRAirBridge.Core.Logging;
using VRAirBridge.Core.Settings;
using Xunit;

namespace VRAirBridge.Tests;

/// <summary>The headless mode's local pipe and its commands. Nothing here starts a hotspot or changes an adapter.</summary>
public class AgentTests
{
    private static async Task<string> Send(string pipe, string command)
    {
        using var c = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await c.ConnectAsync(5000);
        var req = Encoding.UTF8.GetBytes(command + "\n");
        await c.WriteAsync(req);
        await c.FlushAsync();
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            int n;
            try { n = await c.ReadAsync(buf); } catch (IOException) { break; }
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task Pipe_AnswersOneCommandPerConnection()
    {
        var name = "VRAirBridgeHotspot.Test." + Guid.NewGuid().ToString("N");
        using var server = new AgentServer(name, (line, _) => Task.FromResult("{\"echo\": \"" + line + "\"}"));
        server.Start();
        Assert.Equal("{\"echo\": \"ping\"}\n", await Send(name, "ping"));
        Assert.Equal("{\"echo\": \"status now\"}\n", await Send(name, "  status now \r"));
        Assert.Contains("热点", await Send(name, "热点"));
    }

    [Fact]
    public async Task Pipe_HandlerThrows_AnswersWithAnError()
    {
        var name = "VRAirBridgeHotspot.Test." + Guid.NewGuid().ToString("N");
        using var server = new AgentServer(name, (_, _) => throw new InvalidOperationException("boom"));
        server.Start();
        var reply = await Send(name, "x");
        Assert.Contains("\"ok\": false", reply);
        Assert.Contains("boom", reply);
    }

    [Fact]
    public void LogRing_KeepsTheNewest_AndNumbersThem()
    {
        var ring = new LogRing(5);
        for (int i = 1; i <= 8; i++) ring.Add(new LogEntry(DateTime.Now, LogLevel.Info, "line " + i));
        Assert.Equal(8, ring.LastSeq);
        var all = ring.Since(0, 100);
        Assert.Equal(new long[] { 4, 5, 6, 7, 8 }, all.Select(x => x.Seq));
        Assert.Equal(new long[] { 7, 8 }, ring.Since(6, 100).Select(x => x.Seq));
        Assert.Equal(new long[] { 7, 8 }, ring.Since(0, 2).Select(x => x.Seq));
        Assert.Equal("line 8", all[^1].Entry.Message);
    }

    private static (AgentCommands Commands, Watchdog Watchdog, string Dir, List<bool> Quits) Make(bool dev)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vrab-agent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new SettingsStore(dir);
        var s = new AppSettings { Ssid = "AirBridge-TEST", Password = "Demo-Pass-1234" };
        s.Channel.PinSsid = "DemoNet_5G";
        var wd = new Watchdog(store, s, Path.Combine(dir, "x.exe"), false);
        var quits = new List<bool>();
        return (new AgentCommands(wd, new LogRing(), "9.9.9", dev, quits.Add), wd, dir, quits);
    }

    private static void Cleanup(Watchdog wd, string dir)
    {
        wd.Dispose();
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public async Task Status_NeverContainsThePassword()
    {
        var (cmd, wd, dir, _) = Make(dev: true);
        try
        {
            var json = await cmd.HandleAsync("status", CancellationToken.None);
            Assert.Contains("\"ok\": true", json);
            Assert.Contains("DemoNet_5G", json);            // the pin setting is shown
            Assert.DoesNotContain("Demo-Pass-1234", json);
            Assert.DoesNotContain("assword", json);
            Assert.DoesNotContain("assphrase", json);
        }
        finally { Cleanup(wd, dir); }
    }

    [Fact]
    public async Task Ping_Help_AndUnknownCommands()
    {
        var (cmd, wd, dir, quits) = Make(dev: false);
        try
        {
            var ping = await cmd.HandleAsync("ping", CancellationToken.None);
            Assert.Contains("9.9.9", ping);
            Assert.Contains("\"dev\": false", ping);
            Assert.Contains("\"ok\": false", await cmd.HandleAsync("", CancellationToken.None));
            Assert.Contains("unknown command", await cmd.HandleAsync("frobnicate", CancellationToken.None));
            Assert.DoesNotContain("reload", await cmd.HandleAsync("help", CancellationToken.None));
            await cmd.HandleAsync("quit stop", CancellationToken.None);
            Assert.Equal(new[] { true }, quits);
        }
        finally { Cleanup(wd, dir); }
    }

    /// <summary>The single-step commands (switch an adapter, restart ICS, reload) do not exist outside development builds.</summary>
    [Theory]
    [InlineData("set DongleStableSeconds 1")]
    [InlineData("adapter disable dongle")]
    [InlineData("wfd move")]
    [InlineData("ics restart")]
    [InlineData("tether stop")]
    [InlineData("reload")]
    public async Task DevCommands_AreRefusedInReleaseBuilds(string line)
    {
        var (cmd, wd, dir, _) = Make(dev: false);
        try { Assert.Contains("unknown command", await cmd.HandleAsync(line, CancellationToken.None)); }
        finally { Cleanup(wd, dir); }
    }

    [Fact]
    public async Task Dev_Set_ListsAndChangesTimings()
    {
        var (cmd, wd, dir, _) = Make(dev: true);
        double before = StartPolicy.RadioOffGraceSeconds;
        try
        {
            Assert.Contains("DongleStableSeconds", await cmd.HandleAsync("set", CancellationToken.None));
            Assert.Contains("\"RadioOffGraceSeconds\": 33", await cmd.HandleAsync("set RadioOffGraceSeconds 33", CancellationToken.None));
            Assert.Contains("unknown timing", await cmd.HandleAsync("set Nope 1", CancellationToken.None));
            Assert.Contains("reload", await cmd.HandleAsync("help", CancellationToken.None));
        }
        finally
        {
            StartPolicy.RadioOffGraceSeconds = before;
            Cleanup(wd, dir);
        }
    }

    /// <summary>Only wireless adapters can be switched: the wired connection (the PC's own internet) cannot be named.</summary>
    [Theory]
    [InlineData("adapter disable 以太网")]
    [InlineData("adapter disable Ethernet")]
    [InlineData("adapter enable vEthernet (Default Switch) pnp")]
    public async Task Dev_Adapter_RefusesAnythingThatIsNotWireless(string line)
    {
        var (cmd, wd, dir, _) = Make(dev: true);
        try { Assert.Contains("not a wireless adapter", await cmd.HandleAsync(line, CancellationToken.None)); }
        finally { Cleanup(wd, dir); }
    }
}
