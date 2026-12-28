using LoupixDeck.Plugin.HomeAssistant.HomeAssistant;
using LoupixDeck.PluginSdk;
using LoupixDeck.Plugin.HomeAssistant.Rendering;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

internal sealed class OpenEntityControlsCommand(HomeAssistantCommandAccess access,
    Func<IEnumerable<IPluginCommand>> commands) : EntityCommand(access), IParameterFormCommand
{
    public const string Name = "HomeAssistant.OpenEntityControls";
    public override CommandDescriptor Descriptor { get; } = Describe(Name, "Open entity controls", "Open live controls for this entity.");
    protected override string? DefaultLabel => "Controls";
    public Task<ParameterForm?> GetForm(ParameterFormRequest request) => Task.FromResult<ParameterForm?>(new()
    {
        Fields = [new() { Name = "iconSize", Label = "Icon size", Kind = FormFieldKind.Slider,
            Minimum = 50, Maximum = 100, Step = 1, Value = request.Values.GetValueOrDefault("iconSize", "100") },
            ..ButtonOffset.Fields(request, "Icon", "Label", "State")]
    });

    protected override ButtonDisplayOptions DisplayOptions(CommandContext ctx, HomeAssistantState? entity, string? status)
    {
        var options = base.DisplayOptions(ctx, entity, status);
        if (ctx.Parameters.Length < Descriptor.Parameters.Count) return options;
        var values = ParameterFormValues.Parse(ctx.Parameters[Descriptor.Parameters.Count - 1]);
        return options with
        {
            IconSizePercent = int.TryParse(values.GetValueOrDefault("iconSize"), out int size) && size is >= 50 and <= 100 ? size : 100,
            IconOffset = ButtonOffset.Read(values, "icon"),
            LabelOffset = ButtonOffset.Read(values, "label"),
            StateOffset = ButtonOffset.Read(values, "state")
        };
    }

    protected override Task CallAsync(HomeAssistantClient client, string entityId, string[] parameters) => Task.CompletedTask;
    public override Task Execute(CommandContext ctx)
    {
        if (ctx.Parameters.Length == 0 || !HomeAssistantIdentifiers.IsEntityId(ctx.Parameters[0])) return Task.CompletedTask;
        var options = ButtonDisplayOptions.FromParameters(ctx.Parameters.Take(6).ToArray());
        var folder = new EntityControlsFolder(ctx.Host, Access, commands, ctx.Parameters[0], options.LabelTextSize ?? 13);
        try { _ = folder.BuildEntries(); }
        catch (Exception ex)
        {
            ctx.Host.Logger.Warn($"{Name}: unable to build controls for {ctx.Parameters[0]} ({ex.GetType().Name}).");
            return Task.CompletedTask;
        }
        ctx.Host.OpenFolder(folder);
        return Task.CompletedTask;
    }
}

internal sealed class EntityControlsFolder(IPluginHost host, HomeAssistantCommandAccess access,
    Func<IEnumerable<IPluginCommand>> commands, string entityId, float labelSize, string? modeService = null) : IFolderProvider
{
    private int _page;
    public string Title => modeService switch
    {
        "set_hvac_mode" => "HVAC mode",
        "set_swing_mode" => "Vertical swing",
        "set_swing_horizontal_mode" => "Horizontal swing",
        _ => access.FindEntity(entityId)?.FriendlyName ?? entityId
    };
    public event Action EntriesChanged = delegate { };
    public IReadOnlyDictionary<int, RotaryOverride> RotaryOverrides => new Dictionary<int, RotaryOverride>();
    public void OnEnter() => access.Changed += Refresh;
    public void OnExit() => access.Changed -= Refresh;
    private void Refresh() => EntriesChanged();

    public IReadOnlyList<FolderEntry> BuildEntries()
    {
        HomeAssistantState? entity = access.FindEntity(entityId);
        if (entity is null) return [Tile(host.FolderGrid.SlotForIndex(0), "No state", "information")];
        string label = entity.Domain == "climate" && EntityCapabilities.Number(entity, "temperature") is { } temp
            ? $"{entity.State} · {temp:0.#}°" : entity.State;
        string? connectionStatus = access.Status;
        if (connectionStatus is { } status) label = status;
        IReadOnlyList<MenuNode> all = EntityMenu.Actions(entity, entity.FriendlyName, includeFolder: false);
        string[] modeServices = ["set_hvac_mode", "set_swing_mode", "set_swing_horizontal_mode"];
        List<MenuNode> actions = modeService is null ? all.ToList() : all.Where(node =>
            node.Parameters.TryGetValue("Service", out string? value) && value == modeService).ToList();
        if (modeService is null)
            foreach (string service in modeServices)
            {
                MenuNode[] modes = actions.Where(node => node.Parameters.TryGetValue("Service", out string? value) &&
                    value == service).ToArray();
                if (modes.Length == 0) continue;
                actions.RemoveAll(node => modes.Contains(node));
                actions.Insert(0, new MenuNode { Name = service, Children = modes });
            }
        int capacity = Math.Max(1, host.FolderGrid.TotalSlots - 4);
        int maxPage = actions.Count == 0 ? 0 : (actions.Count - 1) / capacity;
        _page = Math.Min(_page, maxPage);
        List<FolderEntry> entries = [Tile(host.FolderGrid.SlotForIndex(0),
            ShortLabel(entity.State == "off" && connectionStatus is null ? "State off" : label),
            connectionStatus is null ? "information" : "wifi-off")];
        int index = 1;
        foreach (MenuNode node in actions.Skip(_page * capacity).Take(capacity))
        {
            int slot = host.FolderGrid.SlotForIndex(index++);
            if (slot < 0) break;
            if (node.Children.Count > 0)
            {
                string title = node.Name switch
                {
                    "set_hvac_mode" => "HVAC mode",
                    "set_swing_mode" => "Swing ↕",
                    _ => "Swing ↔"
                };
                entries.Add(Tile(slot, title, "folder", folder:
                    new EntityControlsFolder(host, access, commands, entityId, labelSize, node.Name)));
            }
            else
            {
                string text = node.Name[(node.Name.LastIndexOf('·') + 1)..].Trim();
                if (modeService is "set_swing_mode" or "set_swing_horizontal_mode")
                    text = text[(text.IndexOf(':') + 1)..].Trim();
                entries.Add(Tile(slot, ShortLabel(text), IconFor(node, text), () => Execute(node)));
            }
        }
        if (_page > 0) entries.Add(Tile(host.FolderGrid.SlotForIndex(index++), "Prev", "arrow-left",
            () => { _page--; Refresh(); return Task.CompletedTask; }));
        if (_page < maxPage) entries.Add(Tile(host.FolderGrid.SlotForIndex(index), "Next", "arrow-right",
            () => { _page++; Refresh(); return Task.CompletedTask; }));
        return entries;
    }

    private FolderEntry Tile(int slot, string label, string symbol, Func<Task>? press = null,
        IFolderProvider? folder = null) => new()
    {
        SlotIndex = slot, Text = label, TextColor = PluginColor.Transparent, OnPress = press, OpensFolder = folder,
        Render = canvas =>
        {
            int side = Math.Min(canvas.Width, canvas.Height);
            int size = side / 2;
            SymbolRenderer.Draw(canvas, symbol, canvas.Width / 2, side / 12 + size / 2, size, PluginColor.White);
            int top = canvas.Height * 2 / 3;
            float font = side * 0.16f * (labelSize / 13f);
            float measured = canvas.MeasureText(label, font);
            if (measured > canvas.Width * 0.92f) font *= canvas.Width * 0.92f / measured;
            canvas.DrawText(label, 0, top, canvas.Width, canvas.Height - top, PluginColor.White, font,
                TextHAlign.Center, TextVAlign.Middle);
        }
    };

    private static string ShortLabel(string value)
    {
        if (value.StartsWith("Brightness ", StringComparison.Ordinal) ||
            value.StartsWith("Position ", StringComparison.Ordinal) ||
            value.StartsWith("Volume ", StringComparison.Ordinal) ||
            value.StartsWith("Speed ", StringComparison.Ordinal)) value = value[(value.IndexOf(' ') + 1)..];
        value = value switch { "Temperature +" => "Temp +", "Temperature −" => "Temp −",
            "Increase" => "More", "Decrease" => "Less", "Unavailable" => "Unavailable", _ => value };
        return value.Length <= 10 ? value : value[..9] + "…";
    }

    private static string IconFor(MenuNode node, string action) => node.CommandName switch
    {
        IncreaseTemperatureCommand.Name => "arrow-up",
        DecreaseTemperatureCommand.Name => "arrow-down",
        ToggleEntityCommand.Name => "power",
        TurnOnEntityCommand.Name => "power-on",
        TurnOffEntityCommand.Name => "power-off",
        ActivateSceneCommand.Name or RunScriptCommand.Name => "play",
        PressButtonCommand.Name => "gesture-tap",
        _ => action switch
        {
            "On" => "power-on", "Off" => "power-off", "Toggle" => "power",
            "Open" => "arrow-up", "Close" => "arrow-down", "Stop" => "stop",
            "Lock" => "lock", "Unlock" => "lock-open", "Press" => "gesture-tap",
            "Play" => "play", "Pause" => "pause", "Previous" => "skip-previous", "Next" => "skip-next",
            "Increase" => "arrow-up", "Decrease" => "arrow-down",
            "heat" => "fire", "cool" => "snowflake", "off" => "power-off",
            "auto" => "thermostat-auto", "fan_only" => "fan", "dry" => "water-off",
            _ when action.StartsWith("Brightness", StringComparison.Ordinal) => "brightness-6",
            _ when action.StartsWith("Volume", StringComparison.Ordinal) => "tune",
            _ when action.StartsWith("Position", StringComparison.Ordinal) => "tune",
            _ when action.StartsWith("Speed", StringComparison.Ordinal) => "tune",
            _ when action.EndsWith(" K", StringComparison.Ordinal) => "thermometer",
            _ => "cog"
        }
    };

    private Task Execute(MenuNode node)
    {
        IPluginCommand? command = commands().FirstOrDefault(item => item.Descriptor.CommandName == node.CommandName);
        if (command is null) return Task.CompletedTask;
        string[] parameters = command.Descriptor.Parameters.Select(parameter =>
            node.Parameters.TryGetValue(parameter.Name, out string? value) ? value : parameter.DefaultValue ?? "").ToArray();
        return command.Execute(new CommandContext { Parameters = parameters, Target = ButtonTargets.TouchButton, Host = host });
    }
}
