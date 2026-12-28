using LoupixDeck.Plugin.HomeAssistant.HomeAssistant;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Rendering;

/// <summary>
/// Draws only the icon of one Home Assistant entity, in the upper part of the key. Name and state are the
/// host's own text layers. Reads cached state only and never waits for the network.
/// </summary>
internal static class EntityIconRenderer
{
    private static readonly PluginColor Active = new(255, 193, 7);
    private static readonly PluginColor Inactive = new(158, 158, 158);
    private static readonly PluginColor Unavailable = new(220, 95, 95);
    private static readonly PluginColor Unknown = new(100, 165, 220);
    private static readonly PluginColor Missing = new(110, 110, 110);
    public static bool Render(HomeAssistantState? state, string entityId, Commands.ButtonDisplayOptions options,
        bool offline, IRenderCanvas canvas)
    {
        if (string.IsNullOrWhiteSpace(entityId) || canvas.Width <= 0 || canvas.Height <= 0) return false;
        canvas.Clear(PluginColor.Transparent);
        if (!options.ShowIcon) return true;

        bool active = !offline && state is not null && IsActive(state.State);
        PluginColor color = options.IconColor ?? (offline ? Unavailable : state?.State switch
        {
            null => Missing,
            "unavailable" => Unavailable,
            "unknown" => Unknown,
            _ => active ? Active : Inactive
        });
        int size = Math.Min(canvas.Width, canvas.Height) * 40 / 90;
        int centerX = canvas.Width / 2, centerY = canvas.Height * 25 / 90;
        if (ResolveSymbol(state, options.Icon) is { } symbol) SymbolRenderer.Draw(canvas, symbol, centerX, centerY, size, color);
        else if (active) canvas.FillCircle(centerX, centerY, size / 3, color);
        else canvas.DrawCircle(centerX, centerY, size / 3, Math.Max(2, size / 12), color);
        return true;
    }

    /// <summary>The state as text, with the target temperature or the sensor's unit.</summary>
    public static string StateText(HomeAssistantState? state)
    {
        if (state is null) return "No state";
        string text = state.State.Trim();
        if (state.Domain == "climate")
        {
            if (Commands.EntityCapabilities.Number(state, "temperature") is { } target) return $"{text} · {target:0.#}°";
            if (Commands.EntityCapabilities.Number(state, "target_temp_low") is { } low &&
                Commands.EntityCapabilities.Number(state, "target_temp_high") is { } high) return $"{text} · {low:0.#}–{high:0.#}°";
        }
        else if (state.Domain == "sensor" && state.State is not ("unavailable" or "unknown") &&
            state.Attributes.ValueKind == System.Text.Json.JsonValueKind.Object &&
            state.Attributes.TryGetProperty("unit_of_measurement", out System.Text.Json.JsonElement unit) &&
            unit.ValueKind == System.Text.Json.JsonValueKind.String && unit.GetString() is { Length: > 0 } unitText)
            return $"{text} {unitText}";
        return text;
    }

    /// <summary>
    /// Resolves the symbol for the indicator zone without any network I/O: an explicit per-button
    /// icon wins, then the entity's own icon, device class and domain defaults.
    /// </summary>
    internal static string? ResolveSymbol(HomeAssistantState? state, string? iconOverride)
    {
        string? custom = SupportedSymbol(iconOverride);
        if (custom is not null) return custom;
        custom = SupportedSymbol(state?.RegistryIcon);
        if (custom is not null) return custom;
        if (state is not null &&
            state.Attributes.ValueKind == System.Text.Json.JsonValueKind.Object &&
            state.Attributes.TryGetProperty("icon", out System.Text.Json.JsonElement icon) &&
            icon.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            custom = SupportedSymbol(icon.GetString());
            if (custom is not null) return custom;
        }
        if (state is null) return null;
        if (SupportedSymbol(state.FrontendIcon) is { } resolved) return resolved;
        if (state.Attributes.ValueKind == System.Text.Json.JsonValueKind.Object &&
            state.Attributes.TryGetProperty("device_class", out System.Text.Json.JsonElement deviceClass) &&
            deviceClass.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            string? classified = (state.Domain, deviceClass.GetString()) switch
            {
                ("sensor", "temperature") => "thermometer",
                ("sensor", "humidity") => "water-percent",
                ("sensor", "battery") => "battery",
                ("binary_sensor", "motion") => "motion-sensor",
                ("binary_sensor", "door") => "door",
                ("binary_sensor", "window") => "window-closed",
                _ => null
            };
            if (classified is not null) return classified;
        }
        return state.Domain switch
        {
            "light" => state.State == "on" ? "lightbulb-on" : "lightbulb-off",
            "climate" => "thermostat",
            "fan" => "fan",
            "lock" => state.State == "unlocked" ? "lock-open" : "lock",
            "cover" => "window-shutter",
            "media_player" => "music",
            "switch" => "power",
            "binary_sensor" => "eye",
            "sensor" => "eye",
            "scene" => "palette",
            "script" => "play",
            "button" => "power",
            _ => null
        };
    }

    private static string? SupportedSymbol(string? icon)
    {
        string? id = Commands.ButtonDisplayOptions.StripMdiPrefix(icon);
        if (id is null || id.Length > 80 || id.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
        string name = id.StartsWith("mdil:", StringComparison.Ordinal) ? id[5..] : id;
        return name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? id.ToLowerInvariant() : null;
    }

    internal static bool IsActive(string state) =>
        state is "on" or "open" or "opening" or "playing" or "home" or "unlocked" or "cleaning"
            or "heat" or "cool" or "auto" or "dry" or "fan_only";
}
