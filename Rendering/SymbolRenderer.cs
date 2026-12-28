using System.Collections.Concurrent;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant.Rendering;

internal static class SymbolRenderer
{
    private static readonly ConcurrentDictionary<string, double> Ratios = new();

    public static void Draw(IRenderCanvas canvas, string symbol, int centerX, int centerY, int size, PluginColor color)
    {
        double ratio = Ratios.GetOrAdd(symbol, Measure, canvas);
        int width = Math.Max(1, (int)Math.Round(size * Math.Min(1, ratio)));
        int height = Math.Max(1, (int)Math.Round(size / Math.Max(1, ratio)));
        canvas.DrawSymbol(symbol, centerX - width / 2, centerY - height / 2, width, height, color);
    }

    private static double Measure(string symbol, IRenderCanvas canvas)
    {
        // DrawSymbol stretches to its box. The host exposes glyph metrics outside the SDK.
        try
        {
            var library = canvas.GetType().Assembly.GetType("LoupixDeck.Utils.SymbolLibrary");
            object?[] args = [symbol, null];
            if (library?.GetMethod("TryGet")?.Invoke(null, args) is true &&
                library.GetMethod("GlyphAspectRatio")?.Invoke(null, [args[1]]) is double ratio &&
                double.IsFinite(ratio) && ratio > 0) return ratio;
        }
        catch (Exception ex) when (ex is System.Reflection.TargetInvocationException or
            System.Reflection.AmbiguousMatchException or System.Reflection.TargetParameterCountException or ArgumentException)
        {
            // Other host versions can have a different signature.
        }
        return symbol is "thermometer" or "flash" or "flash-outline" ? 0.5 : 1;
    }
}
