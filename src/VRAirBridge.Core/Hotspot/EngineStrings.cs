namespace VRAirBridge.Core.Hotspot;

/// <summary>User-visible words for the hotspot engine setting (from the string table, they follow the interface language).</summary>
public static class EngineStrings
{
    public static string Label => Loc.T("engine.label");
    public static string Auto => Loc.T("engine.auto");
    public static string Windows => Loc.T("engine.windows");
    public static string Direct => Loc.T("engine.direct");
    public static string Tooltip => Loc.T("engine.tooltip");
    public static string ChannelLabel => Loc.T("engine.channelLabel");
    public static string ChannelAuto => Loc.T("direct.channelAuto");
    public static string ChannelEmptiest => Loc.T("direct.channelEmptiest");
    /// <summary>The channel setting in words: "Emptiest", "Auto" or the number.</summary>
    public static string ChannelName(int setting) =>
        setting == DirectApFormat.ChannelEmptiest ? ChannelEmptiest : setting > 0 ? setting.ToString() : ChannelAuto;
    public static string ChannelTooltip => Loc.T("engine.channelTooltip");
    public static string RunningDirect => Loc.T("engine.runningDirect");
    public static string RunningDirectFallback => Loc.T("engine.runningDirectFallback");

    public static string Name(string? setting) => EnginePolicy.Normalize(setting) switch
    {
        EnginePolicy.Windows => Windows,
        EnginePolicy.Direct => Direct,
        _ => Auto,
    };
}
