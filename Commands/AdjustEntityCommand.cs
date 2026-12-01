using System.Text.Json;
using LoupixDeck.Plugin.HomeAssistant.HomeAssistant;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

/// <summary>
/// Domain-aware rotary command: one binding that adjusts whatever the entity supports.
/// light → brightness, cover → position, media_player → volume, fan → speed, number/input_number → value.
/// Rotation steps the value, press toggles (or opens/closes) where the domain has such a service.
/// </summary>
internal sealed class AdjustEntityCommand(HomeAssistantCommandAccess access) : IAdjustmentCommand
{
    public const string Name = "HomeAssistant.AdjustEntity";
    private static readonly TimeSpan SendDelay = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan TargetLifetime = TimeSpan.FromSeconds(3);

    private readonly object _sync = new();
    private readonly Dictionary<string, (double Target, DateTimeOffset At, bool Sending)> _pending = new();

    public CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Name, DisplayName = "Adjust entity", Group = "Home Assistant",
        Description = "Rotary control for light brightness, cover position, media player volume, fan speed and number values.",
        ParameterTemplate = "({EntityId})", Parameters = [new CommandParameter("EntityId", typeof(string))], HiddenFromMenu = true
    };

    public ButtonTargets SupportedTargets => ButtonTargets.RotaryEncoder;
    public Task Execute(CommandContext ctx) => ApplyReset(ctx);

    /// <summary>Domains this command can adjust for the given entity, used to offer dial presets.</summary>
    public static bool CanAdjust(HomeAssistantState entity) => entity.Domain switch
    {
        "light" => EntityCapabilities.Brightness(entity),
        "cover" => EntityCapabilities.Has(entity, 4),
        "media_player" => EntityCapabilities.Has(entity, 4),
        "fan" => EntityCapabilities.Has(entity, 1),
        "number" or "input_number" => Range(entity) is not null,
        _ => false
    };

    public async Task ApplyReset(CommandContext ctx)
    {
        if (Resolve(ctx) is not { } entity || access.Client is not { State: HomeAssistantConnectionState.Connected } client) return;
        string? service = entity.Domain switch
        {
            "light" or "fan" or "media_player" => "toggle",
            "cover" => "toggle",
            _ => null
        };
        if (service is null) return;
        await Call(ctx, client, entity.Domain, service, new { entity_id = entity.EntityId }, null);
    }

    public async Task ApplyAdjustment(CommandContext ctx, int ticks)
    {
        if (ticks == 0 || Resolve(ctx) is not { } entity ||
            access.Client is not { State: HomeAssistantConnectionState.Connected } client) return;

        if (entity.Domain == "light")
        {
            if (!EntityCapabilities.Brightness(entity)) return;
            await Call(ctx, client, "light", "turn_on", new { entity_id = entity.EntityId },
                new { brightness_step_pct = Math.Clamp((long)ticks * 5, -100, 100) });
            return;
        }

        if (!TryGetScale(entity, out double min, out double max, out double step, out double current)) return;
        double target;
        bool schedule;
        lock (_sync)
        {
            double basis = _pending.TryGetValue(entity.EntityId, out var p) && DateTimeOffset.UtcNow - p.At < TargetLifetime ? p.Target : current;
            target = Math.Clamp(Math.Round((basis + ticks * step - min) / step) * step + min, min, max);
            bool sending = p.Sending;
            _pending[entity.EntityId] = (target, DateTimeOffset.UtcNow, true);
            schedule = !sending;
        }
        if (schedule) _ = SendDebounced(ctx, entity.EntityId);
    }

    private async Task SendDebounced(CommandContext ctx, string entityId)
    {
        await Task.Delay(SendDelay).ConfigureAwait(false);
        double target;
        lock (_sync)
        {
            if (!_pending.TryGetValue(entityId, out var p)) return;
            target = p.Target;
            _pending[entityId] = (target, DateTimeOffset.UtcNow, false);
        }
        HomeAssistantState? entity = access.FindEntity(entityId);
        if (entity is null || access.Client is not { State: HomeAssistantConnectionState.Connected } client) return;
        var (domain, service, data) = entity.Domain switch
        {
            "cover" => ("cover", "set_cover_position", (object)new { position = (int)Math.Round(target) }),
            "media_player" => ("media_player", "volume_set", new { volume_level = Math.Round(target / 100, 2) }),
            "fan" => ("fan", "set_percentage", new { percentage = (int)Math.Round(target) }),
            _ => (entity.Domain, "set_value", new { value = target })
        };
        await Call(ctx, client, domain, service, new { entity_id = entityId }, data);
    }

    public AdjustmentValue? GetValue(CommandContext ctx)
    {
        if (access.Client?.State != HomeAssistantConnectionState.Connected) return new(0, "Offline");
        var entity = access.FindEntity(ctx.Parameters.FirstOrDefault() ?? "");
        if (entity is null || entity.State is "unavailable" or "unknown") return new(0, entity?.State ?? "No state");

        if (entity.Domain == "light")
        {
            double? brightness = entity.State == "off" ? 0 : EntityCapabilities.Number(entity, "brightness");
            return brightness is { } b ? new(Math.Clamp(b / 255, 0, 1), $"{Math.Clamp(b / 255 * 100, 0, 100):0}%") : new(0, "No value");
        }
        if (!TryGetScale(entity, out double min, out double max, out _, out double current)) return new(0, "No value");
        lock (_sync)
            if (_pending.TryGetValue(entity.EntityId, out var p) && DateTimeOffset.UtcNow - p.At < TargetLifetime) current = p.Target;
        double fraction = max > min ? Math.Clamp((current - min) / (max - min), 0, 1) : 0;
        string unit = entity.Domain is "number" or "input_number" ? EntityCapabilities.Text(entity, "unit_of_measurement") ?? "" : "%";
        return new(fraction, $"{current:0.##}{unit}");
    }

    private HomeAssistantState? Resolve(CommandContext ctx)
    {
        var entity = access.FindEntity(ctx.Parameters.FirstOrDefault() ?? "");
        return entity is null || entity.State is "unavailable" or "unknown" ? null : entity;
    }

    private static (double Min, double Max, double Step)? Range(HomeAssistantState entity) =>
        EntityCapabilities.Number(entity, "min") is { } min && EntityCapabilities.Number(entity, "max") is { } max && max > min
            ? (min, max, EntityCapabilities.Number(entity, "step") is { } step and > 0 ? step : 1) : null;

    /// <summary>Scale and current value in the domain's native unit (percent for cover/media_player/fan).</summary>
    private static bool TryGetScale(HomeAssistantState entity, out double min, out double max, out double step, out double current)
    {
        min = 0; max = 100; step = 5; current = 0;
        switch (entity.Domain)
        {
            case "cover":
                if (!EntityCapabilities.Has(entity, 4)) return false;
                current = EntityCapabilities.Number(entity, "current_position") ?? (entity.State == "open" ? 100 : 0);
                return true;
            case "media_player":
                if (!EntityCapabilities.Has(entity, 4) || EntityCapabilities.Number(entity, "volume_level") is not { } volume) return false;
                step = 2; current = volume * 100;
                return true;
            case "fan":
                if (!EntityCapabilities.Has(entity, 1)) return false;
                current = entity.State == "off" ? 0 : EntityCapabilities.Number(entity, "percentage") ?? 0;
                return true;
            case "number" or "input_number":
                if (Range(entity) is not { } r || !double.TryParse(entity.State, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out current)) return false;
                (min, max, step) = r;
                return true;
            default:
                return false;
        }
    }

    private static async Task Call(CommandContext ctx, HomeAssistantClient client, string domain, string service, object target, object? data)
    {
        try
        {
            await client.CallServiceAsync(domain, service, JsonSerializer.SerializeToElement(target),
                data is null ? null : JsonSerializer.SerializeToElement(data));
        }
        catch (Exception ex) { ctx.Host.Logger.Warn($"{Name} failed ({ex.GetType().Name})."); }
    }
}
