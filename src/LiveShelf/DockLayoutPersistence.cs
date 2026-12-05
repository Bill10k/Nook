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
    bool HasCustomPosition);

internal static class DockLayoutGeometry
{
    internal const double IconSizeDip = 48;
    internal const double IconSpacingDip = 6;
    internal const double DockPaddingDip = 8;
    internal const double GripThicknessDip = 4;
    internal const double GripGapDip = 4;
    internal const double DockCrossAxisDip = 64;
    internal const double DefaultBottomMarginDip = 16;

    internal static (double WidthDip, double HeightDip) ComputeDockSizeDip(
        int itemCount,
        DockOrientation orientation,
        double maxWidthDip,
        double maxHeightDip)
    {
        var count = Math.Max(1, itemCount);
        var mainAxis = (DockPaddingDip * 2) +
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
