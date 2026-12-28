using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

internal sealed class ConnectionStatusCommand(HomeAssistantCommandAccess access, Func<Task> refresh) : IDisplayImageCommand, IParameterFormCommand
{
    public const string Name = "HomeAssistant.ConnectionStatus";
    public CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Name, DisplayName = "Connection status", Group = "Home Assistant",
        ButtonLayout = new() { Mode = ButtonLayoutMode.None },
        Icon = "\U000F05A9",
        Description = "Show HA connection and the last entity update.",
        ParameterTemplate = "({Options})", HiddenFromMenu = true,
        Parameters = [new("Options", typeof(string)) { IsForm = true, DefaultValue = "{}" }]
    };
    public Task<ParameterForm?> GetForm(ParameterFormRequest request) => Task.FromResult<ParameterForm?>(new()
    {
        Fields =
        [
            new() { Name = "statusSize", Label = "Status size", Kind = FormFieldKind.Slider, Minimum = 8,
                Maximum = 18, Step = 1, Value = request.Values.GetValueOrDefault("statusSize", "11") },
            new() { Name = "timeSize", Label = "Time size", Kind = FormFieldKind.Slider, Minimum = 8,
                Maximum = 18, Step = 1, Value = request.Values.GetValueOrDefault("timeSize", "10") },
            ..ButtonOffset.Fields(request, "Icon", "Status", "Time")
        ]
    });

    public ButtonTargets SupportedTargets => ButtonTargets.TouchButton;
    public TimeSpan UpdateInterval => TimeSpan.FromSeconds(30);
    public Task Execute(CommandContext ctx) => refresh();

    public bool RenderImage(CommandContext ctx, IRenderCanvas canvas)
    {
        if (canvas.Width <= 0 || canvas.Height <= 0) return false;
        string status = access.Status ?? "Connected";
        bool connected = status == "Connected";
        PluginColor color = connected ? new PluginColor(75, 190, 126) : new PluginColor(220, 95, 95);
        int side = Math.Max(2, canvas.Width / 18);
        int width = canvas.Width - 2 * side;
        var options = ParameterFormValues.Parse(ctx.Parameters.FirstOrDefault());
        float Fit(string text, string key, int fallback, int height, bool bold = false)
        {
            int size = int.TryParse(options.GetValueOrDefault(key), out int n) && n is >= 8 and <= 18 ? n : fallback;
            float measured = canvas.MeasureText(text, size, bold);
            return Math.Min(height * 0.8f, size * Math.Min(1, width / Math.Max(1f, measured)));
        }
        var icon = ButtonOffset.Read(options, "icon");
        var line = ButtonOffset.Read(options, "status");
        var time = ButtonOffset.Read(options, "time");
        int radius = Math.Max(3, Math.Min(canvas.Width, canvas.Height) / 14);
        canvas.FillCircle(canvas.Width / 2 + icon.X, canvas.Height / 3 + icon.Y, radius, color);
        canvas.DrawText(status, side + line.X, canvas.Height / 2 + line.Y, width, canvas.Height / 5,
            color, Fit(status, "statusSize", 11, canvas.Height / 5, true), TextHAlign.Center, TextVAlign.Middle, bold: true);
        string updated = access.LastUpdatedAt?.ToLocalTime().ToString("dd.MM HH:mm") ?? "No sync";
        canvas.DrawText(updated, side + time.X, canvas.Height * 4 / 5 + time.Y, width, canvas.Height / 6,
            new PluginColor(200, 200, 200), Fit(updated, "timeSize", 10, canvas.Height / 6), TextHAlign.Center, TextVAlign.Middle);
        return true;
    }
}
