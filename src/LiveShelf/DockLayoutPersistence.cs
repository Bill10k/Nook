using System.IO;
using System.Text.Json;

namespace LiveShelf;

internal enum DockOrientation
{
    Horizontal,
    Vertical
}

internal sealed record DockSavedState(
    string MonitorKey,
    int LeftPx,
    int TopPx,
    DockOrientation Orientation,
    bool HasCustomPosition,
    AxisAnchor? AnchorX = null,
    AxisAnchor? AnchorY = null);

internal enum DockEdge
{
    Near,
    Center,
    Far
}

// Where the user put the dock along one axis: an edge (or the middle) plus the distance from it.
// Only dragging changes it, so a dock that resizes keeps its edge and returns exactly when it shrinks.
internal sealed record AxisAnchor(DockEdge Edge, int OffsetPx)
{
    private const int CenterTolerancePx = 24;

    internal static AxisAnchor Capture(int position, int size, int start, int end)
    {
        var nearGap = position - start;
        var farGap = end - (position + size);
        if (Math.Abs(nearGap - farGap) <= CenterTolerancePx)
        {
            return new(DockEdge.Center, position - Centered(size, start, end));
        }

        return nearGap < farGap ? new(DockEdge.Near, nearGap) : new(DockEdge.Far, farGap);
    }

    internal int Resolve(int size, int start, int end) => Edge switch
    {
        DockEdge.Near => start + OffsetPx,
        DockEdge.Far => end - size - OffsetPx,
        _ => Centered(size, start, end) + OffsetPx
    };

    private static int Centered(int size, int start, int end) => start + ((end - start - size) / 2);
}

internal static class DockLayoutGeometry
{
    // Tile metrics follow the user's settings; the defaults match NookSettings.
    internal static double IconSizeDip { get; private set; } = 56; // tile, not the icon inside it
    internal static double IconSpacingDip { get; private set; } = 8;
    internal const double DockPaddingDip = 8;
    internal const double GripThicknessDip = 4;
    internal const double GripGapDip = 4;
    internal static double DockCrossAxisDip => IconSizeDip + (DockPaddingDip * 2) + 2; // 2 = border

    internal static double TileSizeFor(double iconSizeDip) => iconSizeDip + 16;

    internal static void SetTileMetrics(double iconSizeDip, double spacingDip)
    {
        IconSizeDip = TileSizeFor(iconSizeDip);
        IconSpacingDip = spacingDip;
    }
    internal const double DefaultBottomMarginDip = 16;

    internal static (double WidthDip, double HeightDip) ComputeDockSizeDip(
        int itemCount,
        DockOrientation orientation,
        double maxWidthDip,
        double maxHeightDip)
    {
        var count = Math.Max(1, itemCount);
        var mainAxis = (DockPaddingDip * 2) + 2 + // 2 = border
                       GripThicknessDip +
                       GripGapDip +
                       (count * IconSizeDip) +
                       (Math.Max(0, count - 1) * IconSpacingDip);

        if (orientation == DockOrientation.Horizontal)
        {
            var width = Math.Min(mainAxis, Math.Max(DockCrossAxisDip, maxWidthDip));
            var height = Math.Min(DockCrossAxisDip, Math.Max(DockCrossAxisDip, maxHeightDip));
            return (width, height);
        }

        var vWidth = Math.Min(DockCrossAxisDip, Math.Max(DockCrossAxisDip, maxWidthDip));
        var vHeight = Math.Min(mainAxis, Math.Max(DockCrossAxisDip, maxHeightDip));
        return (vWidth, vHeight);
    }

    internal static (int LeftPx, int TopPx) ClampOriginToWorkArea(
        int leftPx,
        int topPx,
        int widthPx,
        int heightPx,
        NativeMethods.RECT workArea)
    {
        var maxLeft = Math.Max(workArea.Left, workArea.Right - widthPx);
        var maxTop = Math.Max(workArea.Top, workArea.Bottom - heightPx);
        return (
            Math.Clamp(leftPx, workArea.Left, maxLeft),
            Math.Clamp(topPx, workArea.Top, maxTop));
    }

    internal static (int LeftPx, int TopPx) ComputeDefaultOriginPx(
        DisplayMonitor monitor,
        int widthPx,
        int heightPx,
        int bottomMarginPx)
    {
        var left = monitor.WorkArea.Left + Math.Max(0, (monitor.WorkArea.Width - widthPx) / 2);
        var top = monitor.WorkArea.Bottom - heightPx - bottomMarginPx;
        return ClampOriginToWorkArea(left, top, widthPx, heightPx, monitor.WorkArea);
    }

    internal static DisplayMonitor ResolveMonitorForPoint(
        int centerX,
        int centerY,
        IReadOnlyList<DisplayMonitor> monitors,
        DisplayMonitor fallback)
    {
        if (monitors.Count == 0)
        {
            return fallback;
        }

        foreach (var monitor in monitors)
        {
            if (centerX >= monitor.Bounds.Left &&
                centerX < monitor.Bounds.Right &&
                centerY >= monitor.Bounds.Top &&
                centerY < monitor.Bounds.Bottom)
            {
                return monitor;
            }
        }

        var best = fallback;
        var bestDist = long.MaxValue;
        foreach (var monitor in monitors)
        {
            var cx = Math.Clamp(centerX, monitor.Bounds.Left, monitor.Bounds.Right);
            var cy = Math.Clamp(centerY, monitor.Bounds.Top, monitor.Bounds.Bottom);
            long dx = centerX - cx;
            long dy = centerY - cy;
            var dist = (dx * dx) + (dy * dy);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = monitor;
            }
        }

        return best;
    }
}

internal static class DockLayoutPersistence
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    internal static DockSavedState? Load()
    {
        try
        {
            var path = GetStatePath();
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<DockSavedState>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    internal static void Save(DockSavedState state)
    {
        try
        {
            var path = GetStatePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(state, JsonOptions));
        }
        catch
        {
            // Persistence failure must never disrupt dock usage.
        }
    }

    private static string GetStatePath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LiveShelf",
            "dock-state.json");
    }
}
