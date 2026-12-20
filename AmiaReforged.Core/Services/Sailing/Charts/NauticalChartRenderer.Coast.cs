using AmiaReforged.Core.Models.Sailing;
using Anvil.API;

namespace AmiaReforged.Core.Services.Sailing;

public enum ChartCoastKind { Coast, Shallow, Sounding }

/// <summary>One traced line in world units: x, y pairs. Bounds let the chart skip lines outside the view.</summary>
public sealed record ChartCoastLine(ChartCoastKind Kind, float MinX, float MinY, float MaxX, float MaxY, float[] Points);

/// <summary>Tactical mode at 2x, 4x and 8x (was 4x and 8x, briefly every zoom): dim the stretched map art and draw crisp traced coastlines over it.
/// Drawn under the fog, so uncharted cells still hide the coast.</summary>
public sealed partial class NauticalChartRenderer
{
    // public const int CoastlineZoom = 4;
    // public const int CoastlineZoom = 1;
    public const int CoastlineZoom = 2; // 2x and up; 1x shows the plain map.
    private static readonly Color CoastVeil = new(10, 20, 28, 150), CoastInk = Rgb(241, 219, 165),
        ShallowInk = new(160, 205, 215, 210), SoundingInk = new(120, 170, 190, 150);

    public static bool CoastlinesShown(SailingChartMode mode, int zoom) => mode == SailingChartMode.Tactical && zoom >= CoastlineZoom;

    public static bool InView(ChartCoastLine line, ChartViewport viewport) =>
        line.MaxX >= viewport.Left && line.MinX <= viewport.Left + viewport.Span &&
        line.MaxY >= viewport.Bottom && line.MinY <= viewport.Bottom + viewport.Span;

    private static void AddCoastlines(List<NuiDrawListItem> drawings, float size)
    {
        drawings.Add(new NuiDrawListPolyLine(CoastVeil, true, 0, [0, 0, size, 0, size, size, 0, size, 0, 0])
            { Enabled = new NuiBind<bool>("chart_coast_on") });
        var lines = ChartCoastlineData.Lines;
        // Outer lines first so the coastline is drawn on top.
        foreach (var kind in new[] { ChartCoastKind.Sounding, ChartCoastKind.Shallow, ChartCoastKind.Coast })
            for (int i = 0; i < lines.Length; i++)
                if (lines[i].Kind == kind)
                    drawings.Add(new ChartBoundPolyLine(kind switch
                        { ChartCoastKind.Coast => CoastInk, ChartCoastKind.Shallow => ShallowInk, _ => SoundingInk },
                        false, kind == ChartCoastKind.Coast ? 2 : 1, $"chart_c{i}_points") { Enabled = new NuiBind<bool>($"chart_c{i}_on") });
    }

    // Projected points per view. The 1x view never moves and every player shares it, so this avoids re-projecting
    // all coastlines on every refresh. Charts are refreshed on the main thread only.
    private static readonly Dictionary<ChartViewport, List<float>?[]> CoastCache = new();

    public static void CoastValues(SailingChartMode mode, ChartViewport viewport, Dictionary<string, object> values)
    {
        bool shown = CoastlinesShown(mode, viewport.Zoom);
        values["chart_coast_on"] = shown;
        var lines = ChartCoastlineData.Lines;
        if (!shown) { for (int i = 0; i < lines.Length; i++) values[$"chart_c{i}_on"] = false; return; }
        if (!CoastCache.TryGetValue(viewport, out var cached))
        {
            if (CoastCache.Count >= 64) CoastCache.Clear();
            cached = new List<float>?[lines.Length];
            for (int i = 0; i < lines.Length; i++)
            {
                if (!InView(lines[i], viewport)) continue;
                var points = new List<float>(lines[i].Points.Length);
                for (int p = 0; p + 1 < lines[i].Points.Length; p += 2)
                {
                    var point = viewport.Project(lines[i].Points[p], lines[i].Points[p + 1]);
                    points.Add(MathF.Round(point.X, 1)); points.Add(MathF.Round(point.Y, 1));
                }
                cached[i] = points;
            }
            CoastCache[viewport] = cached;
        }
        for (int i = 0; i < lines.Length; i++)
        {
            values[$"chart_c{i}_on"] = cached[i] != null;
            if (cached[i] != null) values[$"chart_c{i}_points"] = cached[i]!; // Hidden lines keep their last points.
        }
    }

    /// <summary>OFF: the uncached version, kept for reference.</summary>
    public static void CoastValuesUncached(SailingChartMode mode, ChartViewport viewport, Dictionary<string, object> values)
    {
        bool shown = CoastlinesShown(mode, viewport.Zoom);
        values["chart_coast_on"] = shown;
        var lines = ChartCoastlineData.Lines;
        for (int i = 0; i < lines.Length; i++)
        {
            bool on = shown && InView(lines[i], viewport);
            values[$"chart_c{i}_on"] = on;
            if (!on) continue; // Hidden lines keep their last points; nothing is sent for them.
            var points = new List<float>(lines[i].Points.Length);
            for (int p = 0; p + 1 < lines[i].Points.Length; p += 2)
            {
                var point = viewport.Project(lines[i].Points[p], lines[i].Points[p + 1]);
                points.Add(MathF.Round(point.X, 1)); points.Add(MathF.Round(point.Y, 1));
            }
            values[$"chart_c{i}_points"] = points;
        }
    }
}
