using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

/// <summary>Per-button display overrides read from a command's positional parameters.</summary>
internal sealed record ButtonDisplayOptions(string? Label, string? Icon, bool ShowIcon = true, PluginColor? IconColor = null)
{
    /// <summary>
    /// Buttons from 1.0.0 save <c>EntityId,ShowIcon,Label,Icon,…</c>; newer ones <c>EntityId,Label,Icon,IconColor,…</c>.
    /// A saved button never changes by itself, so the old order has to stay readable.
    /// </summary>
    public static bool IsLegacy(string[] parameters) =>
        parameters.Length > 1 && (bool.TryParse(parameters[1], out _) || parameters[1] is "0" or "1");

    public static ButtonDisplayOptions FromParameters(string[] parameters)
    {
        bool showIcon = true;
        int index = 1;
        if (IsLegacy(parameters))
        {
            showIcon = parameters[1] == "1" || (bool.TryParse(parameters[1], out bool flag) && flag);
            index++;
        }

        // The host drops empty values, so a lone mdi: value is the icon and not the label.
        string? label = parameters.ElementAtOrDefault(index);
        string? icon = parameters.ElementAtOrDefault(index + 1);
        if (label?.Trim().StartsWith("mdi:", StringComparison.OrdinalIgnoreCase) == true) (label, icon) = (null, label);
        PluginColor? color = parameters.Skip(index + 1).Select(ParseIconColor).FirstOrDefault(value => value is not null);
        return new(NullIfAuto(label), NullIfAuto(StripMdiPrefix(icon)), showIcon, color);
    }

    internal static PluginColor? ParseIconColor(string? value)
    {
        if (value is null || !value.StartsWith('#') || value.Length != 7) return null;
        return byte.TryParse(value.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out byte red) &&
            byte.TryParse(value.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out byte green) &&
            byte.TryParse(value.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out byte blue)
            ? new PluginColor(red, green, blue) : null;
    }

    /// <summary>Strips the <c>mdi:</c> prefix Home Assistant uses and returns the bare symbol id.</summary>
    internal static string? StripMdiPrefix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        if (trimmed.StartsWith("mdi:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["mdi:".Length..].Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string? NullIfAuto(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? null : value.Trim();
}

/// <summary>The text layers a new button starts with. The plugin draws only the icon above them.</summary>
internal static class ButtonLayers
{
    public static ButtonLayoutDescriptor Create(string first = "Name", string second = "State", string? stateColor = null) => new()
    {
        Mode = ButtonLayoutMode.Custom,
        Layers =
        [
            new() { Kind = ButtonLayerKind.Text, Name = first, TextSource = ButtonTextSource.Value,
                TextSize = 12, BoxWidth = 86, BoxHeight = 30, OffsetY = 16 },
            new() { Kind = ButtonLayerKind.Text, Name = second, TextSource = ButtonTextSource.Detail,
                TextSize = 11, BoxWidth = 86, BoxHeight = 14, OffsetY = 37, Color = stateColor ?? "#BDBDBD" }
        ]
    };
}
