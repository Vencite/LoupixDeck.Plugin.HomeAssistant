using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Commands;

internal readonly record struct ButtonOffset(int X, int Y)
{
    private static bool Enabled(IReadOnlyDictionary<string, string> values) =>
        bool.TryParse(values.GetValueOrDefault("positioning"), out bool enabled) && enabled;

    public static ButtonOffset Read(IReadOnlyDictionary<string, string> values, string part)
    {
        int Axis(string key) => int.TryParse(values.GetValueOrDefault(key), out int n) ? Math.Clamp(n, -90, 90) : 0;
        return Enabled(values) ? new(Axis(part + "X"), Axis(part + "Y")) : default;
    }

    public static IEnumerable<FormField> Fields(ParameterFormRequest request, params string[] parts)
    {
        yield return new() { Name = "positioning", Label = "Advanced", Kind = FormFieldKind.Check,
            Description = "Positioning in pixels. Positive X moves right, positive Y moves down.",
            Value = request.Values.GetValueOrDefault("positioning", "false") };
        if (!Enabled(request.Values)) yield break;
        foreach (string part in parts)
        foreach (char axis in "XY")
        {
            string key = part.ToLowerInvariant() + axis;
            yield return new() { Name = key, Label = $"{part} {axis}", Kind = FormFieldKind.Slider,
                Minimum = -90, Maximum = 90, Step = 1, Value = request.Values.GetValueOrDefault(key, "0") };
        }
    }
}
