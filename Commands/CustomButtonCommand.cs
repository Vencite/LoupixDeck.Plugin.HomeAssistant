using LoupixDeck.Plugin.HomeAssistant.HomeAssistant;
using LoupixDeck.Plugin.HomeAssistant.Rendering;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

internal sealed class CustomButtonCommand(HomeAssistantCommandAccess access, Func<IEnumerable<HomeAssistantState>> entities)
    : EntityCommand(access), IParameterFormCommand, IButtonStateCommand, IValueDisplayCommand
{
    public const string Name = "HomeAssistant.CustomButton";
    public override ButtonTargets SupportedTargets => ButtonTargets.TouchButton;
    public override CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Name, DisplayName = "Custom button", Group = "Home Assistant",
        Icon = "\U000F0493", HiddenFromMenu = true,
        ButtonLayout = new() { Mode = ButtonLayoutMode.None },
        States = [new() { Name = "Off" }, new() { Name = "On" }, new() { Name = "Unavailable" }],
        ParameterTemplate = "({Options})",
        Parameters = [new("Options", typeof(string)) { IsForm = true, DefaultValue = "{}" }]
    };

    public Task<ParameterForm?> GetForm(ParameterFormRequest request)
    {
        var choices = entities().OrderBy(e => e.FriendlyName).ThenBy(e => e.EntityId)
            .Select(e => new FormChoice(e.EntityId, $"{e.FriendlyName} ({e.EntityId})")).ToList();
        string? selected = request.Values.GetValueOrDefault("entity");
        if (!string.IsNullOrEmpty(selected) && choices.All(c => c.Value != selected))
            choices.Add(new(selected, selected));

        FormField Check(string name, string label, string fallback = "true") => new()
        {
            Name = name, Label = label, Kind = FormFieldKind.Check, Value = request.Values.GetValueOrDefault(name, fallback)
        };
        FormField Size(string name, string label, string fallback) => new()
        {
            Name = name, Label = label, Kind = FormFieldKind.Slider, Minimum = 8, Maximum = 18, Step = 1,
            Value = request.Values.GetValueOrDefault(name, fallback)
        };
        return Task.FromResult<ParameterForm?>(new()
        {
            Fields =
            [
                new() { Name = "entity", Label = "Entity", Kind = FormFieldKind.Choice, Required = true, Choices = choices },
                Check("toggle", "Toggle on press (supported entities only)", "false"),
                new() { Name = "label", Label = "Label", Placeholder = "Entity name" },
                Check("showLabel", "Show label"), Size("labelSize", "Label size", "13"),
                Check("showState", "Show state"), Size("stateSize", "State size", "11"),
                new() { Name = "layout", Label = "Layout", Kind = FormFieldKind.Choice,
                    Choices = Enum.GetNames<ButtonLayout>().Select(n => new FormChoice(n, n)).ToArray(),
                    Value = request.Values.GetValueOrDefault("layout", "Auto") },
                Check("showIcon", "Show icon"),
                new() { Name = "onIcon", Label = "Active icon", Placeholder = "mdi:lightbulb-on" },
                new() { Name = "offIcon", Label = "Inactive icon", Placeholder = "mdi:lightbulb-off" },
                new() { Name = "onColor", Label = "Active icon color", Placeholder = "#RRGGBB" },
                new() { Name = "offColor", Label = "Inactive icon color", Placeholder = "#RRGGBB" }
            ]
        });
    }

    private static IReadOnlyDictionary<string, string> Options(string[] parameters) =>
        ParameterFormValues.Parse(parameters.FirstOrDefault());

    protected override string GetEntityId(string[] parameters) => Options(parameters).GetValueOrDefault("entity", "");

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) =>
        bool.TryParse(Options(parameters).GetValueOrDefault("toggle"), out bool toggle) && toggle &&
        Access.FindEntity(entityId)?.Domain is "light" or "switch" or "input_boolean" or "fan" or "group" or "automation" or "humidifier" or "siren"
            ? client.CallServiceAsync("homeassistant", "toggle", entityId) : Task.CompletedTask;

    public string GetButtonState(CommandContext ctx) => State(Access.FindEntity(GetEntityId(ctx.Parameters)), Access.Status);

    private static string State(HomeAssistantState? entity, string? status)
    {
        if (status is not null || entity is null || entity.State is "unknown" or "unavailable") return "Unavailable";
        return EntityButtonRenderer.IsActive(entity.State) ? "On" : "Off";
    }

    protected override ButtonDisplayOptions DisplayOptions(CommandContext ctx, HomeAssistantState? entity, string? status)
    {
        var values = Options(ctx.Parameters);
        bool Show(string key) => !bool.TryParse(values.GetValueOrDefault(key), out bool show) || show;
        int Size(string key, int fallback) => int.TryParse(values.GetValueOrDefault(key), out int size) && size is >= 8 and <= 18 ? size : fallback;
        string prefix = State(entity, status).ToLowerInvariant();
        return new(values.GetValueOrDefault("label"), values.GetValueOrDefault(prefix + "Icon"),
            Show("showIcon"), Size("stateSize", 11), Size("labelSize", 13), Show("showLabel"), Show("showState"),
            Enum.TryParse(values.GetValueOrDefault("layout"), out ButtonLayout layout) ? layout : ButtonLayout.Auto,
            ButtonDisplayOptions.ParseIconColor(values.GetValueOrDefault(prefix + "Color")));
    }

    public AdjustmentValue? GetValue(CommandContext ctx)
    {
        var entity = Access.FindEntity(GetEntityId(ctx.Parameters));
        if (Access.Status is not null || entity is null || entity.State is "unknown" or "unavailable") return null;
        if (EntityCapabilities.Brightness(entity))
        {
            double? brightness = entity.State == "off" ? 0 : EntityCapabilities.Number(entity, "brightness");
            if (brightness is not { } level) return null;
            double fraction = Math.Clamp(level / 255, 0, 1);
            return new(fraction, $"{fraction * 100:0}%");
        }
        if (entity.Domain == "climate" && EntityCapabilities.Number(entity, "temperature") is { } target &&
            EntityCapabilities.Number(entity, "min_temp") is { } min && EntityCapabilities.Number(entity, "max_temp") is { } max && max > min)
            return new(Math.Clamp((target - min) / (max - min), 0, 1), $"{target:0.#}°");
        return null;
    }
}
