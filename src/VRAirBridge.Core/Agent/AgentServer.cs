using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using VRAirBridge.Core.Logging;

namespace VRAirBridge.Core.Agent;

/// <summary>
/// Local control channel of the headless mode ("--agent"): a named pipe that takes one command line per connection and
/// answers with JSON text, then closes. Only the Windows account that runs the app may connect, and never over the network.
/// </summary>
public sealed class AgentServer : IDisposable
{
    public const string DefaultPipeName = "VRAirBridgeHotspot.Agent";
    private const int MaxRequestBytes = 8192;

    private readonly string _name;
    private readonly Func<string, CancellationToken, Task<string>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public AgentServer(string pipeName, Func<string, CancellationToken, Task<string>> handler)
    {
        _name = pipeName;
        _handler = handler;
    }

    public void Start() => _loop ??= Task.Run(() => AcceptLoopAsync(_cts.Token));

    private NamedPipeServerStream Create()
    {
        var sec = new PipeSecurity();
        using var id = WindowsIdentity.GetCurrent();
        sec.AddAccessRule(new PipeAccessRule(id.User!, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 65536, sec);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try { pipe = Create(); }
            catch (Exception ex)
            {
                Logger.Debug("agent pipe: " + ex.Message);
                try { await Task.Delay(2000, ct); } catch { break; }
                continue;
            }
            try { await pipe.WaitForConnectionAsync(ct); }
            catch
            {
                pipe.Dispose();
                if (ct.IsCancellationRequested) break;
                continue;
            }
            _ = Task.Run(() => ServeAsync(pipe, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                var line = await ReadLineAsync(pipe, ct);
                string reply;
                try { reply = await _handler(line, ct); }
                catch (OperationCanceledException) { reply = AgentJson.Error("cancelled"); }
                catch (Exception ex) { reply = AgentJson.Error(ex.GetType().Name + ": " + ex.Message); }
                var bytes = new UTF8Encoding(false).GetBytes(reply.TrimEnd() + "\n");
                await pipe.WriteAsync(bytes, CancellationToken.None);
                await pipe.FlushAsync(CancellationToken.None);
                try { pipe.WaitForPipeDrain(); } catch { }
            }
            catch { /* the client went away */ }
        }
    }

    private static async Task<string> ReadLineAsync(Stream s, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var buf = new byte[MaxRequestBytes];
        int n = 0;
        while (n < buf.Length)
        {
            int got = await s.ReadAsync(buf.AsMemory(n, buf.Length - n), timeout.Token);
            if (got <= 0) break;
            n += got;
            if (Array.IndexOf(buf, (byte)'\n', 0, n) >= 0) break;
        }
        var text = new UTF8Encoding(false).GetString(buf, 0, n);
        int nl = text.IndexOf('\n');
        return (nl >= 0 ? text[..nl] : text).Trim('\r', ' ', '\t', '\uFEFF');
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
    }
}
