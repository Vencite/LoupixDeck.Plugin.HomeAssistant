using LoupixDeck.Plugin.HomeAssistant.HomeAssistant;
using LoupixDeck.Plugin.HomeAssistant.Rendering;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

internal sealed class CustomButtonCommand(HomeAssistantCommandAccess access, Func<IEnumerable<HomeAssistantState>> entities)
    : EntityCommand(access), IParameterFormCommand, IButtonStateCommand
{
    public const string Name = "HomeAssistant.CustomButton";
    public override ButtonTargets SupportedTargets => ButtonTargets.TouchButton;
    public override CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Name, DisplayName = "Custom button", Group = "Home Assistant",
        Icon = "\U000F0493", HiddenFromMenu = true,
        ButtonLayout = new() { Mode = ButtonLayoutMode.None },
        States =
        [
            new() { Name = "Off", Layout = ButtonLayers.Create() },
            new() { Name = "On", Layout = ButtonLayers.Create(stateColor: "#FFC107") },
            new() { Name = "Unavailable", Layout = ButtonLayers.Create(stateColor: "#DC5F5F") }
        ],
        ParameterTemplate = "({Options})",
        Parameters = [new("Options", typeof(string)) { IsForm = true, DefaultValue = "{}" }]
    };

    public Task<ParameterForm?> GetForm(ParameterFormRequest request)
    {
        var visible = entities().ToArray();
        var choices = visible.OrderBy(e => e.FriendlyName).ThenBy(e => e.EntityId)
            .Select(e => new FormChoice(e.EntityId, $"{e.FriendlyName} ({e.EntityId})")).ToList();
        string? selected = request.Values.GetValueOrDefault("entity");
        if (!string.IsNullOrEmpty(selected) && choices.All(c => c.Value != selected))
            choices.Add(new(selected, selected));

        var icons = new SortedSet<string>(StringComparer.Ordinal)
        {
            "lightbulb", "lightbulb-on", "lightbulb-off", "ceiling-light", "desk-lamp", "floor-lamp",
            "led-strip-variant", "power", "power-plug", "fan", "thermostat", "thermometer", "home",
            "window-shutter", "lock", "lock-open", "television", "speaker", "robot-vacuum"
        };
        foreach (var entity in visible)
            if (EntityIconRenderer.ResolveSymbol(entity, null) is { } symbol)
                icons.Add(symbol);
        foreach (string key in new[] { "onPick", "offPick" })
            if (request.Values.GetValueOrDefault(key) is { } saved && saved.StartsWith("mdi:", StringComparison.Ordinal))
                icons.Add(saved[4..]);

        IEnumerable<FormField> IconFields(string prefix, string label)
        {
            string mode = request.Values.GetValueOrDefault(prefix + "Pick",
                string.IsNullOrWhiteSpace(request.Values.GetValueOrDefault(prefix + "Icon")) ? "auto" : "custom");
            yield return new()
            {
                Name = prefix + "Pick", Label = label + " icon", Kind = FormFieldKind.Choice, Value = mode,
                Choices = [new("auto", "Home Assistant"), new("custom", "Custom MDI…"),
                    ..icons.Select(i => new FormChoice("mdi:" + i, i))]
            };
            if (mode == "custom")
                yield return new() { Name = prefix + "Icon", Label = label + " MDI", Placeholder = "mdi:lightbulb" };
        }
        FormField Check(string name, string label, string fallback = "true") => new()
        {
            Name = name, Label = label, Kind = FormFieldKind.Check, Value = request.Values.GetValueOrDefault(name, fallback)
        };
        return Task.FromResult<ParameterForm?>(new()
        {
            Fields =
            [
                new() { Name = "entity", Label = "Entity", Kind = FormFieldKind.Choice, Required = true, Choices = choices },
                Check("toggle", "Toggle on press", "false"),
                new() { Name = "label", Label = "Label", Placeholder = "Entity name" },
                Check("showIcon", "Show icon"),
                ..IconFields("on", "Active"),
                ..IconFields("off", "Inactive"),
                new() { Name = "onColor", Label = "Active color", Placeholder = "#RRGGBB" },
                new() { Name = "offColor", Label = "Inactive color", Placeholder = "#RRGGBB" }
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
        return EntityIconRenderer.IsActive(entity.State) ? "On" : "Off";
    }

    protected override ButtonDisplayOptions DisplayOptions(CommandContext ctx, HomeAssistantState? entity)
    {
        var values = Options(ctx.Parameters);
        string prefix = State(entity, Access.Status).ToLowerInvariant();
        string? icon = values.GetValueOrDefault(prefix + "Pick") switch
        {
            null or "custom" => values.GetValueOrDefault(prefix + "Icon"),
            "auto" => null,
            var picked => picked
        };
        string? label = values.GetValueOrDefault("label")?.Trim();
        return new(string.IsNullOrEmpty(label) ? null : label, icon,
            !bool.TryParse(values.GetValueOrDefault("showIcon"), out bool show) || show,
            ButtonDisplayOptions.ParseIconColor(values.GetValueOrDefault(prefix + "Color")));
    }
}
