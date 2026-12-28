using System.Text.Json;

namespace LoupixDeck.Plugin.HomeAssistant.HomeAssistant;

public sealed record HomeAssistantState(
    string EntityId,
    string State,
    JsonElement Attributes,
    DateTimeOffset LastChanged,
    DateTimeOffset LastUpdated)
{
    public string? FrontendIcon { get; init; }
    public string? RegistryIcon { get; init; }
    /// <summary>The domain part of <see cref="EntityId"/>, for example <c>light</c>.</summary>
    public string Domain
    {
        get
        {
            int dot = EntityId.IndexOf('.');
            return dot > 0 ? EntityId[..dot] : string.Empty;
        }
    }

    /// <summary>The <c>friendly_name</c> attribute, falling back to the entity id.</summary>
    public string FriendlyName
    {
        get
        {
            if (Attributes.ValueKind == JsonValueKind.Object &&
                Attributes.TryGetProperty("friendly_name", out JsonElement name) &&
                name.ValueKind == JsonValueKind.String &&
                name.GetString() is { Length: > 0 } value)
                return value;
            return EntityId;
        }
    }
}

public sealed record HomeAssistantMenuEntity(string? AreaId, string? DeviceId, string? Name,
    string? Icon, bool Hidden, bool Disabled, bool Auxiliary, string? Platform = null, string? TranslationKey = null);

public sealed record HomeAssistantMenuMetadata(
    IReadOnlyDictionary<string, HomeAssistantMenuEntity> Entities,
    IReadOnlyDictionary<string, string> DeviceAreas,
    IReadOnlyDictionary<string, string> AreaNames)
{
    internal JsonElement ComponentIcons { get; init; }
    internal JsonElement PlatformIcons { get; init; }

    internal string? IconFor(HomeAssistantState state, HomeAssistantMenuEntity? info)
    {
        static JsonElement Child(JsonElement parent, string? key) =>
            key is not null && parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var item)
                ? item : default;
        static string? Text(JsonElement item) => item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        string? Resolve(JsonElement icons)
        {
            if (Text(Child(Child(icons, "state"), state.State)) is { } exact) return exact;
            var range = Child(icons, "range");
            if (range.ValueKind == JsonValueKind.Object && Number(state.State, out double value))
            {
                double best = double.NegativeInfinity;
                string? match = null;
                foreach (var item in range.EnumerateObject())
                    if (Number(item.Name, out double limit) && limit <= value && limit > best)
                    {
                        best = limit;
                        match = Text(item.Value);
                    }
                if (match is not null) return match;
            }
            return Text(Child(icons, "default"));
        }
        static bool Number(string text, out double number) => double.TryParse(text,
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number);
        var platform = Child(Child(Child(PlatformIcons, info?.Platform), state.Domain), info?.TranslationKey);
        var component = Child(ComponentIcons, state.Domain);
        var deviceClass = Text(Child(state.Attributes, "device_class"));
        return Resolve(platform) ?? Resolve(Child(component, deviceClass)) ?? Resolve(Child(component, "_"));
    }

    public static HomeAssistantMenuMetadata Empty { get; } = new(
        new Dictionary<string, HomeAssistantMenuEntity>(),
        new Dictionary<string, string>(),
        new Dictionary<string, string>());
}

public sealed record HomeAssistantStateChangedEvent(
    string EntityId,
    HomeAssistantState? OldState,
    HomeAssistantState? NewState,
    DateTimeOffset TimeFired);

public enum HomeAssistantConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting
}

public sealed class HomeAssistantAuthenticationException()
    : Exception("Home Assistant rejected the access token.");

public sealed class HomeAssistantRequestException(string code, string message)
    : Exception($"Home Assistant request failed ({code}): {message}")
{
    public string Code { get; } = code;
}
