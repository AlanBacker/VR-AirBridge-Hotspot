using System.Text.Encodings.Web;
using System.Text.Json;

namespace VRAirBridge.Core.Agent;

internal static class AgentJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Write(object value) => JsonSerializer.Serialize(value, Options);

    public static string Ok(object? data = null) =>
        Write(data == null ? new Dictionary<string, object?> { ["ok"] = true } : new Dictionary<string, object?> { ["ok"] = true, ["result"] = data });

    public static string Error(string message) => Write(new Dictionary<string, object?> { ["ok"] = false, ["error"] = message });
}
