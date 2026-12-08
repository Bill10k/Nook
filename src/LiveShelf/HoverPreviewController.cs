using System.Windows;

namespace LiveShelf;

internal enum HoverPreviewState
{
    Idle,
    HoverPending,
    PreviewVisible,
    DismissalPending
}

internal sealed class HoverPreviewStateMachine
{
    private readonly Action _startShowTimer;
    private readonly Action _stopShowTimer;
    private readonly Action _startHideTimer;
    private readonly Action _stopHideTimer;

    internal HoverPreviewStateMachine(
        Action startShowTimer,
        Action stopShowTimer,
        Action startHideTimer,
        Action stopHideTimer)
    {
        _startShowTimer = startShowTimer;
        _stopShowTimer = stopShowTimer;
        _startHideTimer = startHideTimer;
        _stopHideTimer = stopHideTimer;
    }

    internal HoverPreviewState State { get; private set; } = HoverPreviewState.Idle;

    internal ShelvedWindow? PendingItem { get; private set; }

    internal ShelvedWindow? ActiveItem { get; private set; }

    internal void OnIconEnter(ShelvedWindow item)
    {
        if (ActiveItem is not null && ReferenceEquals(ActiveItem, item))
        {
            PendingItem = null;
            _stopShowTimer();
            _stopHideTimer();
            State = HoverPreviewState.PreviewVisible;
            return;
        }

        PendingItem = item;
        _stopShowTimer();
        _startShowTimer();

        if (ActiveItem is null)
        {
            State = HoverPreviewState.HoverPending;
        }
        else
        {
            // Keep the current preview up until this tile's own preview replaces it. A dismissal countdown
            // here would beat the show timer whenever the pointer crossed tiles, and the preview blinked.
            State = HoverPreviewState.DismissalPending;
            _stopHideTimer();
        }
    }

    internal void OnIconLeave(ShelvedWindow? item, bool pointerInActivePreview)
    {
        var abandonedPending = item is not null && ReferenceEquals(PendingItem, item);
        if (item is null || abandonedPending)
        {
            PendingItem = null;
            _stopShowTimer();
            if (ActiveItem is null)
            {
                State = HoverPreviewState.Idle;
            }
        }

        if (ActiveItem is not null && (item is null || abandonedPending || ReferenceEquals(ActiveItem, item)))
        {
            if (pointerInActivePreview)
            {
                _stopHideTimer();
                State = HoverPreviewState.PreviewVisible;
            }
            else
            {
                _stopHideTimer();
                _startHideTimer();
                State = HoverPreviewState.DismissalPending;
            }
        }
    }

    internal ShelvedWindow? OnShowTimerTick(Func<ShelvedWindow, bool> canActivate)
    {
        _stopShowTimer();
        var item = PendingItem;
        PendingItem = null;

        if (item is null || !canActivate(item))
        {
            if (ActiveItem is null)
            {
                State = HoverPreviewState.Idle;
            }
            else if (item is not null)
            {
                DismissAfterDelay();
            }

            return null;
        }

        _stopHideTimer();
        ActiveItem = item;
        State = HoverPreviewState.PreviewVisible;
        return item;
    }

    internal void OnPreviewEnter()
    {
        _stopHideTimer();
        _stopShowTimer();
        PendingItem = null;
        State = ActiveItem is not null
            ? HoverPreviewState.PreviewVisible
            : HoverPreviewState.Idle;
    }

    internal void OnPreviewLeave(bool pointerStillInsideIconOrPreview)
    {
        if (ActiveItem is null)
        {
            return;
        }

        if (pointerStillInsideIconOrPreview)
        {
            _stopHideTimer();
            State = HoverPreviewState.PreviewVisible;
            return;
        }

        _stopHideTimer();
        _startHideTimer();
        State = HoverPreviewState.DismissalPending;
    }

    internal bool OnHideTimerTick(Func<ShelvedWindow, bool> isPointerStillInside)
    {
        _stopHideTimer();
        if (ActiveItem is not { } active)
        {
            State = PendingItem is not null
                ? HoverPreviewState.HoverPending
                : HoverPreviewState.Idle;
            return false;
        }

        if (isPointerStillInside(active))
        {
            State = HoverPreviewState.PreviewVisible;
            return false;
        }

        return true;
    }

    internal void SetActiveDirectly(ShelvedWindow item)
    {
        _stopShowTimer();
        _stopHideTimer();
        PendingItem = null;
        ActiveItem = item;
        State = HoverPreviewState.PreviewVisible;
    }

    internal ShelvedWindow? CompleteDismiss()
    {
        _stopHideTimer();
        var previous = ActiveItem;
        ActiveItem = null;
        State = PendingItem is not null
            ? HoverPreviewState.HoverPending
            : HoverPreviewState.Idle;
        return previous;
    }

    internal ShelvedWindow? ResetAll()
    {
        _stopShowTimer();
        _stopHideTimer();
        PendingItem = null;
        var previous = ActiveItem;
        ActiveItem = null;
        State = HoverPreviewState.Idle;
        return previous;
    }

    internal ShelvedWindow? OnItemRemoved(ShelvedWindow item)
    {
        if (ReferenceEquals(PendingItem, item))
        {
            PendingItem = null;
            _stopShowTimer();
            if (ActiveItem is not null && !ReferenceEquals(ActiveItem, item))
            {
                DismissAfterDelay();
            }
        }

        ShelvedWindow? removedActive = null;
        if (ReferenceEquals(ActiveItem, item))
        {
            removedActive = ActiveItem;
            ActiveItem = null;
            _stopHideTimer();
        }

        State = ActiveItem is not null
            ? State
            : PendingItem is not null
                ? HoverPreviewState.HoverPending
                : HoverPreviewState.Idle;
        return removedActive;
    }

    private void DismissAfterDelay()
    {
        State = HoverPreviewState.DismissalPending;
        _stopHideTimer();
        _startHideTimer();
    }
}

internal static class HoverPreviewLayout
{
    internal const double DefaultCardWidthDip = 264;
    internal const double CardPaddingDip = 20;
    internal const double DefaultHostHeightDip = 148;
    internal const double CardGapDip = 6;

    internal static double SizeScale { get; set; } = 1.0;
    internal const double WorkAreaMarginDip = 8;

    internal static (double CardWidthDip, double HostHeightDip) ComputeAdaptiveCardSizeDip(
        ShelvedWindow item,
        DisplayMonitor monitor)
    {
        var workWidthDip = Math.Max(220, ScalePixelToDip(monitor.WorkArea.Width, monitor.DpiX) - (WorkAreaMarginDip * 2));
        var workHeightDip = Math.Max(180, ScalePixelToDip(monitor.WorkArea.Height, monitor.DpiY) - (WorkAreaMarginDip * 2));

        if (item.IsMediaCard)
        {
            return (Math.Min(DefaultCardWidthDip, workWidthDip), DefaultHostHeightDip);
        }

        double sourceWidth = item.LastThumbnailSourceSize.Width;
        double sourceHeight = item.LastThumbnailSourceSize.Height;
        if ((sourceWidth <= 0 || sourceHeight <= 0) &&
            item.OriginalSourceRect.Width > 0 &&
            item.OriginalSourceRect.Height > 0)
        {
            sourceWidth = item.OriginalSourceRect.Width;
            sourceHeight = item.OriginalSourceRect.Height;
        }

        var aspect = (sourceWidth > 0 && sourceHeight > 0)
            ? Math.Clamp(sourceWidth / sourceHeight, 0.45, 2.5)
            : 1.6;

        var maxCardWidthDip = Math.Max(180, workWidthDip);
        var maxSurfaceWidthDip = Math.Max(160, Math.Min(312 * SizeScale, maxCardWidthDip - CardPaddingDip));
        var maxSurfaceHeightDip = Math.Max(96, Math.Min(216 * SizeScale, workHeightDip - DockLayoutGeometry.DockCrossAxisDip - CardGapDip - 76));

        // Maintain exact source aspect ratio within taskbar-style bounds (~260x160 landscape, ~175x215 portrait).
        var targetArea = 256.0 * 160.0 * SizeScale * SizeScale;
        var surfaceWidthDip = Math.Sqrt(targetArea * aspect);
        var surfaceHeightDip = surfaceWidthDip / aspect;

        var scaleDown = Math.Min(
            maxSurfaceWidthDip / Math.Max(1, surfaceWidthDip),
            maxSurfaceHeightDip / Math.Max(1, surfaceHeightDip));
        if (scaleDown < 1.0)
        {
            surfaceWidthDip *= scaleDown;
            surfaceHeightDip *= scaleDown;
        }

        surfaceWidthDip = Math.Round(surfaceWidthDip);
        surfaceHeightDip = Math.Round(surfaceHeightDip);
        var cardWidthDip = Math.Clamp(surfaceWidthDip + CardPaddingDip, 172, maxCardWidthDip);
        return (cardWidthDip, Math.Clamp(surfaceHeightDip, 96, maxSurfaceHeightDip));
    }

    internal static Rect ComputePreviewRectDip(
        Rect dockRectDip,
        Point iconCenterScreenDip,
        double previewWidthDip,
        double previewHeightDip,
        DockOrientation orientation,
        DisplayMonitor monitor)
    {
        var workLeftDip = ScalePixelToDip(monitor.WorkArea.Left, monitor.DpiX);
        var workTopDip = ScalePixelToDip(monitor.WorkArea.Top, monitor.DpiY);
        var workRightDip = ScalePixelToDip(monitor.WorkArea.Right, monitor.DpiX);
        var workBottomDip = ScalePixelToDip(monitor.WorkArea.Bottom, monitor.DpiY);
        var maxWidthDip = Math.Max(180, (workRightDip - workLeftDip) - (WorkAreaMarginDip * 2));
        var maxHeightDip = Math.Max(120, (workBottomDip - workTopDip) - (WorkAreaMarginDip * 2));

        var width = Math.Min(previewWidthDip, maxWidthDip);
        var height = Math.Min(previewHeightDip, maxHeightDip);

        double left;
        double top;
        if (orientation == DockOrientation.Horizontal)
        {
            var aboveTop = dockRectDip.Top - CardGapDip - height;
            var belowTop = dockRectDip.Bottom + CardGapDip;
            var aboveRoom = dockRectDip.Top - CardGapDip - (workTopDip + WorkAreaMarginDip);
            var belowRoom = (workBottomDip - WorkAreaMarginDip) - belowTop;

            if (aboveRoom >= height)
            {
                top = aboveTop;
            }
            else if (belowRoom >= height)
            {
                top = belowTop;
            }
            else
            {
                top = aboveRoom >= belowRoom
                    ? Math.Max(workTopDip + WorkAreaMarginDip, aboveTop)
                    : Math.Min(workBottomDip - WorkAreaMarginDip - height, belowTop);
            }

            left = Math.Clamp(
                iconCenterScreenDip.X - (width / 2),
                workLeftDip + WorkAreaMarginDip,
                Math.Max(workLeftDip + WorkAreaMarginDip, workRightDip - WorkAreaMarginDip - width));
        }
        else
        {
            var leftSideX = dockRectDip.Left - CardGapDip - width;
            var rightSideX = dockRectDip.Right + CardGapDip;
            var leftRoom = dockRectDip.Left - CardGapDip - (workLeftDip + WorkAreaMarginDip);
            var rightRoom = (workRightDip - WorkAreaMarginDip) - rightSideX;
            var preferLeft = iconCenterScreenDip.X > (workLeftDip + workRightDip) / 2;

            if (preferLeft && leftRoom >= width)
            {
                left = leftSideX;
            }
            else if (!preferLeft && rightRoom >= width)
            {
                left = rightSideX;
            }
            else if (leftRoom >= width)
            {
                left = leftSideX;
            }
            else if (rightRoom >= width)
            {
                left = rightSideX;
            }
            else
            {
                left = leftRoom >= rightRoom
                    ? Math.Max(workLeftDip + WorkAreaMarginDip, leftSideX)
                    : Math.Min(workRightDip - WorkAreaMarginDip - width, rightSideX);
            }

            top = Math.Clamp(
                iconCenterScreenDip.Y - (height / 2),
                workTopDip + WorkAreaMarginDip,
                Math.Max(workTopDip + WorkAreaMarginDip, workBottomDip - WorkAreaMarginDip - height));
        }

        return new Rect(left, top, width, height);
    }

    private static double ScalePixelToDip(int pixel, double dpi) => pixel * 96.0 / Math.Max(96.0, dpi);
}
