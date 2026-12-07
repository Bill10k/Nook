namespace LiveShelf;

internal static class MonitorGeometry
{
    internal static DisplayMonitor? FindBestMonitor(
        NativeMethods.RECT sourceRect,
        IReadOnlyList<DisplayMonitor> monitors)
    {
        if (monitors.Count == 0)
        {
            return null;
        }

        var best = monitors[0];
        var bestArea = -1L;
        foreach (var monitor in monitors)
        {
            var area = GetIntersectionArea(sourceRect, monitor.Bounds);
            if (area > bestArea ||
                area == bestArea && monitor.IsPrimary && !best.IsPrimary)
            {
                best = monitor;
                bestArea = area;
            }
        }

        return bestArea > 0
            ? best
            : monitors.FirstOrDefault(monitor => monitor.IsPrimary, monitors[0]);
    }

    internal static long GetIntersectionArea(
        NativeMethods.RECT first,
        NativeMethods.RECT second)
    {
        var left = Math.Max(first.Left, second.Left);
        var top = Math.Max(first.Top, second.Top);
        var right = Math.Min(first.Right, second.Right);
        var bottom = Math.Min(first.Bottom, second.Bottom);
        var width = Math.Max(0, right - left);
        var height = Math.Max(0, bottom - top);
        return width * (long)height;
    }

    internal static double GetHiddenShelfLeft(NativeMethods.RECT virtualScreen, double hiddenOffset)
    {
        return virtualScreen.Right + hiddenOffset;
    }

    internal static NativeMethods.RECT GetCompleteVirtualDesktopBounds(
        NativeMethods.RECT virtualScreen,
        IReadOnlyList<DisplayMonitor> monitors)
    {
        var hasBounds = virtualScreen.Width > 0 && virtualScreen.Height > 0;
        var left = hasBounds ? virtualScreen.Left : int.MaxValue;
        var top = hasBounds ? virtualScreen.Top : int.MaxValue;
        var right = hasBounds ? virtualScreen.Right : int.MinValue;
        var bottom = hasBounds ? virtualScreen.Bottom : int.MinValue;

        foreach (var monitor in monitors)
        {
            if (monitor.Bounds.Width > 0 && monitor.Bounds.Height > 0)
            {
                left = Math.Min(left, monitor.Bounds.Left);
                top = Math.Min(top, monitor.Bounds.Top);
                right = Math.Max(right, monitor.Bounds.Right);
                bottom = Math.Max(bottom, monitor.Bounds.Bottom);
            }

            if (monitor.WorkArea.Width > 0 && monitor.WorkArea.Height > 0)
            {
                left = Math.Min(left, monitor.WorkArea.Left);
                top = Math.Min(top, monitor.WorkArea.Top);
                right = Math.Max(right, monitor.WorkArea.Right);
                bottom = Math.Max(bottom, monitor.WorkArea.Bottom);
            }
        }

        if (left > right || top > bottom)
        {
            return virtualScreen;
        }

        return new NativeMethods.RECT(left, top, right, bottom);
    }

    internal static NativeMethods.RECT GetOffscreenParkingRect(
        NativeMethods.RECT currentRect,
        NativeMethods.RECT preferredBandRect,
        NativeMethods.RECT virtualScreen,
        IReadOnlyList<DisplayMonitor> monitors,
        int marginPx = 96)
    {
        var width = Math.Max(1, currentRect.Width);
        var height = Math.Max(1, currentRect.Height);
        var desktopBounds = GetCompleteVirtualDesktopBounds(virtualScreen, monitors);

        var parkedX = desktopBounds.Right + marginPx;
        var parkedY = preferredBandRect.Height > 0
            ? preferredBandRect.Top + marginPx
            : desktopBounds.Top + marginPx;

        // Defensive pass to guarantee zero overlap with any monitor bounds/work area.
        foreach (var monitor in monitors)
        {
            var candidate = new NativeMethods.RECT(parkedX, parkedY, parkedX + width, parkedY + height);
            if (GetIntersectionArea(candidate, monitor.Bounds) > 0 ||
                GetIntersectionArea(candidate, monitor.WorkArea) > 0)
            {
                parkedX = Math.Max(parkedX, Math.Max(monitor.Bounds.Right, monitor.WorkArea.Right) + marginPx);
            }
        }

        return new NativeMethods.RECT(
            parkedX,
            parkedY,
            parkedX + width,
            parkedY + height);
    }

    // A monitor key also holds the bounds and DPI, so it changes with the scaling or resolution. The
    // device name does not: it is still the same screen.
    internal static DisplayMonitor? FindByKey(string key, IReadOnlyList<DisplayMonitor> monitors)
    {
        var device = key.Split(':')[0];
        foreach (var monitor in monitors)
        {
            if (string.Equals(monitor.Key, key, StringComparison.Ordinal))
            {
                return monitor;
            }
        }

        foreach (var monitor in monitors)
        {
            if (string.Equals(monitor.DeviceName, device, StringComparison.Ordinal))
            {
                return monitor;
            }
        }

        return null;
    }

    // The bounds the monitor had when the key was made.
    internal static bool TryGetKeyBounds(string key, out NativeMethods.RECT bounds)
    {
        bounds = default;
        var parts = key.Split(':');
        var edges = parts.Length > 1 ? parts[1].Split(',') : [];
        if (edges.Length != 4 ||
            !int.TryParse(edges[0], out var left) || !int.TryParse(edges[1], out var top) ||
            !int.TryParse(edges[2], out var right) || !int.TryParse(edges[3], out var bottom))
        {
            return false;
        }

        bounds = new NativeMethods.RECT(left, top, right, bottom);
        return true;
    }

    // Nook is system-DPI aware, so rects on a monitor with another DPI are virtualized. Windows converts
    // them lossily when any edge hangs outside the monitor (maximized frames), so Peek converts them itself.
    internal static NativeMethods.RECT MapBetweenMonitorSpaces(
        NativeMethods.RECT rect,
        NativeMethods.RECT fromBounds,
        NativeMethods.RECT toBounds)
    {
        var scaleX = toBounds.Width / (double)Math.Max(1, fromBounds.Width);
        var scaleY = toBounds.Height / (double)Math.Max(1, fromBounds.Height);
        return new NativeMethods.RECT(
            toBounds.Left + (int)Math.Round((rect.Left - fromBounds.Left) * scaleX),
            toBounds.Top + (int)Math.Round((rect.Top - fromBounds.Top) * scaleY),
            toBounds.Left + (int)Math.Round((rect.Right - fromBounds.Left) * scaleX),
            toBounds.Top + (int)Math.Round((rect.Bottom - fromBounds.Top) * scaleY));
    }

    // Parking rect whose nearest monitor is the window's own monitor. Parking beside a monitor with a
    // different DPI makes Windows rescale the window (position and size) and, for per-monitor DPI
    // apps, costs 0.8s+ and lands the first attempt visibly on that other monitor.
    // Returns null when no side of the desktop is both off-screen and nearest to the home monitor.
    internal static NativeMethods.RECT? GetSameDpiParkingRect(
        NativeMethods.RECT currentRect,
        NativeMethods.RECT homeBounds,
        NativeMethods.RECT virtualScreen,
        IReadOnlyList<DisplayMonitor> monitors,
        int marginPx = 200)
    {
        var width = Math.Max(1, currentRect.Width);
        var height = Math.Max(1, currentRect.Height);
        var desktop = GetCompleteVirtualDesktopBounds(virtualScreen, monitors);

        var candidates = new[]
        {
            new NativeMethods.RECT(desktop.Left - width - marginPx, homeBounds.Top, desktop.Left - marginPx, homeBounds.Top + height),
            new NativeMethods.RECT(homeBounds.Left, desktop.Top - height - marginPx, homeBounds.Left + width, desktop.Top - marginPx),
            new NativeMethods.RECT(desktop.Right + marginPx, homeBounds.Top, desktop.Right + marginPx + width, homeBounds.Top + height),
            new NativeMethods.RECT(homeBounds.Left, desktop.Bottom + marginPx, homeBounds.Left + width, desktop.Bottom + marginPx + height)
        };

        foreach (var candidate in candidates)
        {
            if (HasVisibleMonitorOverlap(candidate, monitors))
            {
                continue;
            }

            var homeDistance = long.MaxValue;
            var otherDistance = long.MaxValue;
            foreach (var monitor in monitors)
            {
                var distance = GetRectDistanceSquared(candidate, monitor.Bounds);
                if (monitor.Bounds.Left == homeBounds.Left &&
                    monitor.Bounds.Top == homeBounds.Top &&
                    monitor.Bounds.Right == homeBounds.Right &&
                    monitor.Bounds.Bottom == homeBounds.Bottom)
                {
                    homeDistance = Math.Min(homeDistance, distance);
                }
                else
                {
                    otherDistance = Math.Min(otherDistance, distance);
                }
            }

            if (homeDistance < otherDistance)
            {
                return candidate;
            }
        }

        return null;
    }

    private static long GetRectDistanceSquared(NativeMethods.RECT first, NativeMethods.RECT second)
    {
        long dx = Math.Max(0, Math.Max(first.Left - second.Right, second.Left - first.Right));
        long dy = Math.Max(0, Math.Max(first.Top - second.Bottom, second.Top - first.Bottom));
        return (dx * dx) + (dy * dy);
    }

    internal static bool HasVisibleMonitorOverlap(
        NativeMethods.RECT rect,
        IReadOnlyList<DisplayMonitor> monitors)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return false;
        }

        foreach (var monitor in monitors)
        {
            if (GetIntersectionArea(rect, monitor.Bounds) > 0 ||
                GetIntersectionArea(rect, monitor.WorkArea) > 0)
            {
                return true;
            }
        }

        return false;
    }
}
