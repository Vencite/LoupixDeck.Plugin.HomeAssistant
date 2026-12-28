using LoupixDeck.Plugin.HomeAssistant.HomeAssistant;
using LoupixDeck.Plugin.HomeAssistant.Rendering;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

/// <summary>
/// Base for the per-entity commands. They are thin adapters: the entity id is the first parameter,
/// execution forwards to a service call and rendering reads the cached state of that same entity.
/// All of them share the stable parameters, so no command type or identifier is generated per
/// entity. The plugin draws the icon; name and state feed the text layers of the button.
/// </summary>
internal abstract class EntityCommand(HomeAssistantCommandAccess access) : IDisplayImageCommand, IValueDisplayCommand
{
    protected readonly HomeAssistantCommandAccess Access = access;
    public abstract CommandDescriptor Descriptor { get; }

    public virtual ButtonTargets SupportedTargets => ButtonTargets.All;

    /// <summary>The state is pushed through <see cref="EntityStore.EntityChanged"/>; the poll is a safety net.</summary>
    public TimeSpan UpdateInterval => TimeSpan.FromSeconds(5);

    public virtual async Task Execute(CommandContext ctx)
    {
        if (ctx.Parameters.Length < 1 || !HomeAssistantIdentifiers.IsEntityId(GetEntityId(ctx.Parameters)))
        {
            ctx.Host.Logger.Warn($"{Descriptor.CommandName} expects an entity_id as its first parameter such as light.office.");
            return;
        }

        HomeAssistantClient? client = Access.Client;
        if (client is null || client.State != HomeAssistantConnectionState.Connected)
        {
            return;
        }

        string entityId = GetEntityId(ctx.Parameters);
        try
        {
            await CallAsync(client, entityId, ctx.Parameters).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ctx.Host.Logger.Warn($"{Descriptor.CommandName} failed ({ex.GetType().Name}).");
        }
    }

    protected virtual string GetEntityId(string[] parameters) => parameters.FirstOrDefault() ?? string.Empty;

    protected abstract Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters);

    protected virtual string? DefaultLabel => null;

    public bool RenderImage(CommandContext ctx, IRenderCanvas canvas)
    {
        string entityId = GetEntityId(ctx.Parameters);
        var entity = Access.FindEntity(entityId);
        return EntityIconRenderer.Render(entity, entityId, DisplayOptions(ctx, entity), Access.Status is not null, canvas);
    }

    /// <summary>Text is the name, Detail the state; brightness or target temperature drives an indicator layer.</summary>
    public AdjustmentValue? GetValue(CommandContext ctx)
    {
        string entityId = GetEntityId(ctx.Parameters);
        if (string.IsNullOrWhiteSpace(entityId)) return null;
        var entity = Access.FindEntity(entityId);
        string? status = Access.Status;
        string name = DisplayOptions(ctx, entity).Label ?? DefaultLabel ?? Shorten(entity?.FriendlyName ?? entityId);
        double level = status is null && entity is not null ? EntityCapabilities.Level(entity) : double.NaN;
        return new(level, name) { Detail = status ?? EntityIconRenderer.StateText(entity) };
    }

    // A longer name wraps to a third line, over the icon and the state. A label the user typed is left alone.
    private static string Shorten(string name) => name.Length <= 24 ? name : name[..23].TrimEnd() + "…";

    protected virtual ButtonDisplayOptions DisplayOptions(CommandContext ctx, HomeAssistantState? entity) =>
        ButtonDisplayOptions.FromParameters(ctx.Parameters);

    protected static CommandDescriptor Describe(string commandName, string displayName, string description,
        params CommandParameter[] extra) => new()
    {
        CommandName = commandName,
        ButtonLayout = ButtonLayers.Create(),
        Icon = commandName switch
        {
            OpenEntityControlsCommand.Name => "\U000F0770",
            ToggleEntityCommand.Name => "\U000F0521",
            TurnOnEntityCommand.Name => "\U000F0425",
            TurnOffEntityCommand.Name => "\U000F0902",
            PressButtonCommand.Name => "\U000F0741",
            RunScriptCommand.Name => "\U000F040A",
            ActivateSceneCommand.Name => "\U000F03D8",
            IncreaseTemperatureCommand.Name => "\U000F0415",
            DecreaseTemperatureCommand.Name => "\U000F0374",
            ShowEntityCommand.Name => "\U000F0208",
            _ => "\U000F0493"
        },
        DisplayName = displayName,
        Group = "Home Assistant",
        Description = description,
        ParameterTemplate = "({EntityId},{Label},{Icon},{IconColor (#RRGGBB)}" +
            string.Concat(extra.Select(parameter => ",{" + parameter.Name + "}")) + ")",
        Parameters =
        [
            new CommandParameter("EntityId", typeof(string)),
            // Non-empty defaults keep later positional values aligned when the host reopens
            // the editor; its command parser discards empty pieces.
            new CommandParameter("Label", typeof(string)) { DefaultValue = "auto" },
            new CommandParameter("Icon", typeof(string)) { DefaultValue = "auto" },
            new CommandParameter("IconColor (#RRGGBB)", typeof(string)) { DefaultValue = "auto" },
            ..extra
        ],
        HiddenFromMenu = true
    };
}

internal sealed class ToggleEntityCommand(HomeAssistantCommandAccess access) : EntityCommand(access)
{
    public const string Name = "HomeAssistant.ToggleEntity";

    public override CommandDescriptor Descriptor { get; } =
        Describe(Name, "Toggle Entity", "Toggle a Home Assistant entity such as a light or a switch.");

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) =>
        client.CallServiceAsync("homeassistant", "toggle", entityId);
}

internal sealed class TurnOnEntityCommand(HomeAssistantCommandAccess access) : EntityCommand(access)
{
    public const string Name = "HomeAssistant.TurnOnEntity";

    public override CommandDescriptor Descriptor { get; } =
        Describe(Name, "Turn On Entity", "Turn a Home Assistant entity on.");

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) =>
        client.CallServiceAsync("homeassistant", "turn_on", entityId);
}

internal sealed class TurnOffEntityCommand(HomeAssistantCommandAccess access) : EntityCommand(access)
{
    public const string Name = "HomeAssistant.TurnOffEntity";

    public override CommandDescriptor Descriptor { get; } =
        Describe(Name, "Turn Off Entity", "Turn a Home Assistant entity off.");

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) =>
        client.CallServiceAsync("homeassistant", "turn_off", entityId);
}

internal sealed class ActivateSceneCommand(HomeAssistantCommandAccess access) : EntityCommand(access)
{
    public const string Name = "HomeAssistant.ActivateScene";

    public override CommandDescriptor Descriptor { get; } =
        Describe(Name, "Activate Scene", "Activate a Home Assistant scene.");

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) =>
        client.CallServiceAsync("scene", "turn_on", entityId);
}

internal sealed class RunScriptCommand(HomeAssistantCommandAccess access) : EntityCommand(access)
{
    public const string Name = "HomeAssistant.RunScript";

    public override CommandDescriptor Descriptor { get; } =
        Describe(Name, "Run Script", "Run a Home Assistant script.");

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) =>
        client.CallServiceAsync("script", "turn_on", entityId);
}

internal sealed class PressButtonCommand(HomeAssistantCommandAccess access) : EntityCommand(access)
{
    public const string Name = "HomeAssistant.PressButton";

    public override CommandDescriptor Descriptor { get; } =
        Describe(Name, "Press Button", "Press a Home Assistant button entity.");

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) =>
        client.CallServiceAsync("button", "press", entityId);
}

internal sealed class ShowEntityCommand(HomeAssistantCommandAccess access) : EntityCommand(access)
{
    public const string Name = "HomeAssistant.ShowEntity";

    public override CommandDescriptor Descriptor { get; } =
        Describe(Name, "Show Entity", "Display a Home Assistant entity state without controlling it.");

    public override Task Execute(CommandContext ctx) => Task.CompletedTask;

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) => Task.CompletedTask;
}

internal sealed class EntityServiceCommand(HomeAssistantCommandAccess access) : EntityCommand(access)
{
    public const string Name = "HomeAssistant.EntityService";
    public override CommandDescriptor Descriptor { get; } = Describe(Name, "Entity action",
        "Call a domain service for one entity, with live state and display options.",
        new CommandParameter("Service", typeof(string)) { DefaultValue = "auto" },
        new CommandParameter("ServiceData", typeof(string)) { DefaultValue = "none" });

    // Saved bindings from older hosts pack entity, service and data into the first parameter.
    protected override string GetEntityId(string[] parameters) => base.GetEntityId(parameters).Split('|', 2)[0];

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters)
    {
        string[] action = parameters[0].Split('|', 3);
        int index = ButtonDisplayOptions.IsLegacy(parameters) ? 6 : 4;
        string service = parameters.ElementAtOrDefault(index) ?? "auto";
        string payload = parameters.ElementAtOrDefault(index + 1) ?? "none";
        if (service == "auto" && action.Length == 3)
        {
            service = action[1];
            payload = action[2];
        }
        var data = payload == "none" ? (System.Text.Json.JsonElement?)null :
            System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(Uri.UnescapeDataString(payload));
        return client.CallServiceAsync(entityId[..entityId.IndexOf('.')], service,
            System.Text.Json.JsonSerializer.SerializeToElement(new { entity_id = entityId }), data);
    }
}
