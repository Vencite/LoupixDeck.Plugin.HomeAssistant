using LoupixDeck.Plugin.HomeAssistant.Rendering;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

internal sealed class ConnectionStatusCommand(HomeAssistantCommandAccess access, Func<Task> refresh) : IDisplayImageCommand, IValueDisplayCommand
{
    public const string Name = "HomeAssistant.ConnectionStatus";
    public CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Name, DisplayName = "Connection status", Group = "Home Assistant",
        ButtonLayout = ButtonLayers.Create("Status", "Last update"),
        Icon = "\U000F05A9",
        Description = "Show HA connection and the last entity update.", HiddenFromMenu = true
    };
    public ButtonTargets SupportedTargets => ButtonTargets.TouchButton;
    public TimeSpan UpdateInterval => TimeSpan.FromSeconds(30);
    public Task Execute(CommandContext ctx) => refresh();

    public AdjustmentValue? GetValue(CommandContext ctx) => new(double.NaN, access.Status ?? "Connected")
    {
        Detail = access.LastUpdatedAt?.ToLocalTime().ToString("dd.MM HH:mm") ?? "No sync"
    };

    public bool RenderImage(CommandContext ctx, IRenderCanvas canvas)
    {
        if (canvas.Width <= 0 || canvas.Height <= 0) return false;
        bool connected = access.Status is null;
        canvas.Clear(PluginColor.Transparent);
        int size = Math.Min(canvas.Width, canvas.Height) * 36 / 90;
        SymbolRenderer.Draw(canvas, connected ? "wifi" : "wifi-off", canvas.Width / 2, canvas.Height * 25 / 90, size,
            connected ? new PluginColor(75, 190, 126) : new PluginColor(220, 95, 95));
        return true;
    }
}
