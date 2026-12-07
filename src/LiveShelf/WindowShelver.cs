using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using MessageBox = System.Windows.MessageBox;

namespace LiveShelf;

internal sealed class WindowShelver
{
    private static readonly TimeSpan ContentProbeInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxIdleContentProbeInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AgentStableDoneDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan StableDoneDelay = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan MediaThumbnailRecoveryDelay = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan PreviewRecoveryCooldown = TimeSpan.FromMilliseconds(700);
    private const int BadPreviewSamplesBeforeRecovery = 3;
    private const int MaxPreviewRecoveryAttempts = 2;

    private readonly ObservableCollection<ShelvedWindow> _items;
    private readonly Func<IntPtr, NativeMethods.RECT, ShelfTarget?> _resolveShelfTarget;
    private readonly Action<ShelfTarget> _prepareShelfTarget;
    private readonly Action<ShelvedWindow, ShelfTarget> _addItemToShelf;
    private readonly Action<ShelvedWindow> _removeItemFromShelf;
    private readonly Func<IntPtr, bool> _isShelfWindow;
    private readonly DispatcherTimer _monitorTimer;
    private readonly Dispatcher _dispatcher;
    private readonly ShelfEventBridge _eventBridge;
    private readonly AgentEventService _agentEventService;
    private readonly AgentSessionRegistry _agentSessions;
    private readonly HookHealthDiagnostics _hookHealth = new();
    private readonly MediaSessionService _mediaSessionService;
    private readonly HashSet<ShelvedWindow> _inFlightContentProbes = [];
    private readonly BlockingCollection<(ShelvedWindow Item, string ExePath, string Aumid, IntPtr Hwnd, int PixelSize)> _iconQueue = [];
    private readonly Thread _iconWorkerThread;
    private readonly NativeMethods.WinEventDelegate? _foregroundWinEventDelegate;
    private IntPtr _foregroundWinEventHook;
    private IReadOnlyList<MediaSessionSnapshot> _latestMediaSessions = [];
    private IntPtr _lastForegroundWindow;
    private bool _isRestoringAll;

    public WindowShelver(
        ObservableCollection<ShelvedWindow> items,
        Func<IntPtr, NativeMethods.RECT, ShelfTarget?> resolveShelfTarget,
        Action<ShelfTarget> prepareShelfTarget,
        Action<ShelvedWindow, ShelfTarget> addItemToShelf,
        Action<ShelvedWindow> removeItemFromShelf,
        Func<IntPtr, bool> isShelfWindow)
    {
        _items = items;
        _resolveShelfTarget = resolveShelfTarget;
        _prepareShelfTarget = prepareShelfTarget;
        _addItemToShelf = addItemToShelf;
        _removeItemFromShelf = removeItemFromShelf;
        _isShelfWindow = isShelfWindow;
        _dispatcher = Dispatcher.CurrentDispatcher;

        _monitorTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _monitorTimer.Tick += MonitorTimer_Tick;
        _items.CollectionChanged += Items_CollectionChanged;

        _foregroundWinEventDelegate = OnForegroundChangedWinEvent;
        _foregroundWinEventHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _foregroundWinEventDelegate,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

        _iconWorkerThread = new Thread(RunIconExtractionLoop)
        {
            IsBackground = true,
            Name = "NookIconExtractor"
        };
        _iconWorkerThread.SetApartmentState(ApartmentState.STA);
        _iconWorkerThread.Start();

        _eventBridge = new ShelfEventBridge();
        _eventBridge.EventReceived += EventBridge_EventReceived;

        _agentSessions = new AgentSessionRegistry(() => _items.ToArray());
        _agentSessions.CardUpdateRequested += AgentSessions_CardUpdateRequested;
        _agentSessions.AmbiguousLinkDetected += AgentSessions_AmbiguousLinkDetected;

        _agentEventService = new AgentEventService();
        _agentEventService.EventReceived += AgentEventService_EventReceived;
        _agentEventService.PublishQueuedEvents();

        _mediaSessionService = new MediaSessionService();
        _mediaSessionService.SessionsChanged += MediaSessionService_SessionsChanged;
        _mediaSessionService.Start();

        UpdateMonitorTimerState();
    }

    public event EventHandler<string>? StatusChanged;

    public event EventHandler? ThumbnailRefreshRequested;

    public event EventHandler<ShelvedWindow>? AttentionRequested;

    public event EventHandler<ShelvedWindow>? AgentCompletionRequested;

    public ShelvedWindow ShelfForegroundWindow()
    {
        var log = new ShelvingAttemptLog();
        var sourceHwnd = NativeMethods.GetForegroundWindow();
        log.Add($"foreground.before={ShelvingAttemptLog.FormatHwnd(sourceHwnd)}");

        if (_isShelfWindow(sourceHwnd))
        {
            log.Add("foreground is LiveShelf; checking last real foreground");
            if (_lastForegroundWindow != IntPtr.Zero &&
                !_isShelfWindow(_lastForegroundWindow) &&
                NativeMethods.IsNormalAppWindow(_lastForegroundWindow, IntPtr.Zero, out _))
            {
                sourceHwnd = _lastForegroundWindow;
                log.Add($"using last real foreground={ShelvingAttemptLog.FormatHwnd(sourceHwnd)}");
            }
            else
            {
                log.Add("final=rollback reason=Foreground is OpenShelf; ignoring hotkey");
                log.Flush();
                throw new InvalidOperationException("Foreground is OpenShelf; ignoring hotkey");
            }
        }

        return ShelveWindowInternal(sourceHwnd, log);
    }

    internal ShelvedWindow ShelveWindow(IntPtr sourceHwnd)
    {
        var log = new ShelvingAttemptLog();
        log.Add($"shelve.target={ShelvingAttemptLog.FormatHwnd(sourceHwnd)}");
        return ShelveWindowInternal(sourceHwnd, log);
    }

    private ShelvedWindow ShelveWindowInternal(IntPtr sourceHwnd, ShelvingAttemptLog log)
    {
        ShelvedWindow? item = null;
        ShelfTarget? shelfTarget = null;
        var cardVisible = false;
        var sourceParked = false;
        var rollbackHandled = false;
        var finalResult = "rollback";
        var thumbnailHandle = IntPtr.Zero;

        try
        {
            if (_items.Any(existing => existing.SourceHwnd == sourceHwnd))
            {
                throw new InvalidOperationException("Window is already shelved");
            }

            if (!NativeMethods.IsNormalAppWindow(sourceHwnd, IntPtr.Zero, out var reason))
            {
                throw new InvalidOperationException(reason);
            }

            var title = NativeMethods.GetWindowTitle(sourceHwnd);
            var processName = NativeMethods.GetProcessName(sourceHwnd);
            var processId = NativeMethods.GetProcessId(sourceHwnd);
            if (!NativeMethods.GetWindowRect(sourceHwnd, out var currentRect))
            {
                NativeMethods.ThrowLastWin32Error("GetWindowRect");
            }

            log.Add(
                $"source hwnd={ShelvingAttemptLog.FormatHwnd(sourceHwnd)} title=\"{title}\" pid={processId} process=\"{processName}\" rect={ShelvingAttemptLog.FormatRect(currentRect)}");

            var placement = NativeMethods.WINDOWPLACEMENT.Create();
            if (!NativeMethods.GetWindowPlacement(sourceHwnd, ref placement))
            {
                NativeMethods.ThrowLastWin32Error("GetWindowPlacement");
            }

            log.Add(
                $"source.state visible={NativeMethods.IsWindowVisible(sourceHwnd)} showCmd={placement.ShowCmd} normalPos={ShelvingAttemptLog.FormatRect(placement.NormalPosition)}");

            if (IsBlockedShelvingProcess(processName))
            {
                throw new InvalidOperationException($"{FormatProcessDisplayName(processName, processName)} cannot be shelved");
            }

            var canModify = NativeMethods.CanManipulateProcessWindow(
                processId,
                out var selfRid,
                out var targetRid,
                out var integrityError,
                out var uipiDiagnostic);
            log.Add(
                $"uipi.check hwnd={ShelvingAttemptLog.FormatHwnd(sourceHwnd)} pid={processId} selfIL=0x{selfRid:X} targetIL=0x{targetRid:X} err={integrityError} canModify={canModify}");
            if (!canModify)
            {
                finalResult = "rejected-uipi";
                var displayName = FormatProcessDisplayName(processName, title);
                var message = $"Cannot shelve {displayName}: elevated window requires running Nook as administrator ({uipiDiagnostic})";
                log.Add($"uipi.reject message=\"{message}\"");
                StatusChanged?.Invoke(this, message);
                throw new InvalidOperationException(message);
            }

            shelfTarget = _resolveShelfTarget(sourceHwnd, currentRect)
                ?? throw new InvalidOperationException("No display is available for shelving");
            log.Add(
                $"monitor handle={ShelvingAttemptLog.FormatHwnd(shelfTarget.Monitor.Handle)} key=\"{shelfTarget.Monitor.Key}\" rcMonitor={ShelvingAttemptLog.FormatRect(shelfTarget.Monitor.Bounds)} rcWork={ShelvingAttemptLog.FormatRect(shelfTarget.Monitor.WorkArea)} dpi={shelfTarget.Monitor.DpiX}x{shelfTarget.Monitor.DpiY}");

            _prepareShelfTarget(shelfTarget);
            if (!shelfTarget.Window.ForceVisibleForShelving(out var shelfBounds, out var shelfReason))
            {
                throw new InvalidOperationException(shelfReason);
            }

            log.Add(
                $"shelf hwnd={ShelvingAttemptLog.FormatHwnd(shelfTarget.ShelfHwnd)} bounds={ShelvingAttemptLog.FormatRect(shelfBounds)} visible={NativeMethods.IsWindowVisible(shelfTarget.ShelfHwnd)} opacity={shelfTarget.Window.Opacity:0.###} cards.before={shelfTarget.Items.Count}");

            var identity = NativeMethods.ResolveApplicationIdentity(sourceHwnd, processId);
            var effectiveProcessName = identity.EffectivePid != processId
                ? NativeMethods.GetProcessName(identity.EffectiveHwnd)
                : processName;
            if (!string.IsNullOrWhiteSpace(effectiveProcessName) &&
                !string.Equals(effectiveProcessName, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                processName = effectiveProcessName;
            }

            var sourcePolicy = SourceWindowPolicyRules.Classify(processName, isMediaCard: false);
            item = new ShelvedWindow(
                sourceHwnd,
                IntPtr.Zero,
                placement,
                title,
                processName,
                processId,
                currentRect,
                sourcePolicy);
            item.MonitorHandle = shelfTarget.Monitor.Handle;
            item.OriginalMonitorKey = shelfTarget.Monitor.Key;
            item.CurrentShelfMonitorKey = shelfTarget.Monitor.Key;
            item.MonitorBounds = shelfTarget.Monitor.WorkArea;
            item.ThumbnailShelfHwnd = shelfTarget.ShelfHwnd;
            item.IsShelvingTransactionPending = true;
            item.EffectiveIconHwnd = identity.EffectiveHwnd;
            item.AppUserModelId = identity.AppUserModelId;
            item.ExePath = identity.ExePath;
            item.IconPixelSize = Math.Clamp((int)Math.Ceiling(48 * (shelfTarget.Monitor.DpiX / 96.0)), 48, 128);
            var cachedIcon = AppIconExtractor.TryGetCached(item.ExePath, item.AppUserModelId, item.IconPixelSize);
            if (cachedIcon is not null)
            {
                item.SetExtractedIcon(cachedIcon);
            }
            else if (!_iconQueue.IsAddingCompleted)
            {
                try
                {
                    _iconQueue.Add((item, item.ExePath, item.AppUserModelId, item.EffectiveIconHwnd, item.IconPixelSize));
                }
                catch (InvalidOperationException)
                {
                }
            }

            item.IsAgentLikeSession = LooksLikeAgentSession(processName, title, string.Empty);
            item.SuspectedAgent = InferSuspectedAgent(processName, title, item.ExePath, string.Empty);
            item.PossibleCwd = InferPossibleCwd(title, string.Empty);

            _items.Add(item);
            _addItemToShelf(item, shelfTarget);
            if (item.CurrentShelfMonitorKey != shelfTarget.Monitor.Key ||
                item.ThumbnailShelfHwnd != shelfTarget.ShelfHwnd)
            {
                throw new InvalidOperationException("Card was assigned to the wrong shelf HWND");
            }

            if (!shelfTarget.Window.ForceRenderShelvingCard(item, out var cardBounds, out var cardReason))
            {
                throw new InvalidOperationException(cardReason);
            }

            cardVisible = true;
            item.IsShelvingTransactionPending = false;
            log.Add(
                $"card id={item.Id} shelf={ShelvingAttemptLog.FormatHwnd(shelfTarget.ShelfHwnd)} bounds={ShelvingAttemptLog.FormatRect(cardBounds)} cards.after={shelfTarget.Items.Count}");

            var registerResult = NativeMethods.DwmRegisterThumbnail(shelfTarget.ShelfHwnd, sourceHwnd, out var probeThumbnailHandle);
            item.LastDwmRegisterResult = registerResult;
            log.Add(
                $"dwm.register destination={ShelvingAttemptLog.FormatHwnd(shelfTarget.ShelfHwnd)} source={ShelvingAttemptLog.FormatHwnd(sourceHwnd)} hr=0x{registerResult:X8} handle={ShelvingAttemptLog.FormatHwnd(probeThumbnailHandle)}");
            if (registerResult >= 0 && probeThumbnailHandle != IntPtr.Zero)
            {
                var queryResult = NativeMethods.DwmQueryThumbnailSourceSize(probeThumbnailHandle, out var initialSize);
                item.LastDwmQueryResult = queryResult;
                if (queryResult >= 0 && DwmThumbnailLayout.HasUsableSourceSize(initialSize))
                {
                    item.LastThumbnailSourceSize = initialSize;
                }

                log.Add(
                    $"dwm.query hr=0x{queryResult:X8} size={initialSize.Width}x{initialSize.Height}");
                // Keep dock HWND free of idle thumbnail registrations; live thumbnails are registered directly on the preview window when opened.
                NativeMethods.DwmUnregisterThumbnail(probeThumbnailHandle);
            }
            else
            {
                item.DowngradeToStatusOnlyPreview("Live preview unavailable");
                finalResult = "placeholder-only";
            }

            try
            {
                item.ParkedBounds = ParkSourceWindow(item);
                var monitors = MonitorService.GetMonitors();
                var virtualScreen = NativeMethods.GetVirtualScreenRect();
                var hasActualRect = NativeMethods.GetWindowRect(item.SourceHwnd, out var actualRect);

                // Some DPI-rescaling or Electron windows rescale/clamp coordinates when moved just past
                // a monitor edge (e.g. X/1.25 falling back onto a display). Retry once well outside
                // the virtual desktop before declaring parking failed.
                if (IsOnAnyMonitor(item.SourceHwnd))
                {
                    var farMarginPx = Math.Max(1920, virtualScreen.Width);
                    log.Add(
                        $"source.park.retry marginPx={farMarginPx} firstActual={ShelvingAttemptLog.FormatRect(actualRect)}");
                    item.ParkedBounds = ParkSourceWindow(item, extraMarginPx: farMarginPx);
                    hasActualRect = NativeMethods.GetWindowRect(item.SourceHwnd, out actualRect);
                }

                if (IsOnAnyMonitor(item.SourceHwnd))
                {
                    var actualPlacement = NativeMethods.WINDOWPLACEMENT.Create();
                    NativeMethods.GetWindowPlacement(item.SourceHwnd, ref actualPlacement);
                    log.Add(
                        $"source.park.verify=false hwnd={ShelvingAttemptLog.FormatHwnd(item.SourceHwnd)} orig={ShelvingAttemptLog.FormatRect(item.OriginalSourceRect)} req={ShelvingAttemptLog.FormatRect(item.ParkedBounds)} actual={ShelvingAttemptLog.FormatRect(actualRect)} vis={NativeMethods.IsWindowVisible(item.SourceHwnd)} showCmd={actualPlacement.ShowCmd}");
                    throw new InvalidOperationException(
                        $"{FormatProcessDisplayName(processName, title)} remained visible on screen after parking (actual={ShelvingAttemptLog.FormatRect(actualRect)})");
                }

                sourceParked = true;
                if (NativeMethods.DwmRegisterThumbnail(shelfTarget.ShelfHwnd, item.SourceHwnd, out var postParkProbe) >= 0 &&
                    postParkProbe != IntPtr.Zero)
                {
                    if (NativeMethods.DwmQueryThumbnailSourceSize(postParkProbe, out var parkedSourceSize) >= 0 &&
                        DwmThumbnailLayout.HasUsableSourceSize(parkedSourceSize))
                    {
                        item.LastThumbnailSourceSize = parkedSourceSize;
                    }

                    NativeMethods.DwmUnregisterThumbnail(postParkProbe);
                }

                ShelvedWindowRegistry.AddOrUpdate(item);
                var parkedActual = hasActualRect
                    ? ShelvingAttemptLog.FormatRect(actualRect)
                    : "unavailable";
                log.Add(
                    $"source.parked=true vscreen={ShelvingAttemptLog.FormatRect(virtualScreen)} calc={ShelvingAttemptLog.FormatRect(item.ParkedBounds)} actual={parkedActual}");
            }
            catch (Exception ex) when (ex is Win32InteropException or InvalidOperationException)
            {
                var actualRect = default(NativeMethods.RECT);
                var hasActualRect = NativeMethods.GetWindowRect(item.SourceHwnd, out actualRect);
                var actualPlacement = NativeMethods.WINDOWPLACEMENT.Create();
                NativeMethods.GetWindowPlacement(item.SourceHwnd, ref actualPlacement);
                var nativeCode = ex is Win32InteropException win32Ex ? win32Ex.NativeErrorCode : 0;
                var visibleNow = NativeMethods.IsWindowVisible(item.SourceHwnd);
                log.Add(
                    $"source.parked=false hwnd={ShelvingAttemptLog.FormatHwnd(item.SourceHwnd)} nativeErr={nativeCode} vis={visibleNow} showCmd={actualPlacement.ShowCmd} orig={ShelvingAttemptLog.FormatRect(item.OriginalSourceRect)} req={ShelvingAttemptLog.FormatRect(item.ParkedBounds)} actual={(hasActualRect ? ShelvingAttemptLog.FormatRect(actualRect) : "unavailable")} error=\"{ex.Message}\"");

                // Only attempt window restoration if the window was actually moved from its original location
                // and failure was not an access-denied UIPI rejection.
                if (nativeCode != NativeMethods.ERROR_ACCESS_DENIED &&
                    (!hasActualRect || !RectsEqual(actualRect, item.OriginalSourceRect)))
                {
                    RestoreSourceWindow(item, activate: false);
                }

                UnregisterThumbnail(item);
                thumbnailHandle = IntPtr.Zero;
                ShelvedWindowRegistry.Remove(item);
                _removeItemFromShelf(item);
                _items.Remove(item);
                cardVisible = false;
                rollbackHandled = true;
                shelfTarget.Window.ParkWhenEmpty();
                finalResult = "rollback";

                var displayName = FormatProcessDisplayName(processName, title);
                var userMessage = nativeCode == NativeMethods.ERROR_ACCESS_DENIED
                    ? $"Cannot shelve {displayName}: elevated window requires running Nook as administrator ({ex.Message})"
                    : $"Cannot shelve {displayName}: {ex.Message}";
                StatusChanged?.Invoke(this, userMessage);
                throw new InvalidOperationException(userMessage, ex);
            }

            _agentSessions.TryAutoLinkCard(item);
            if (ShouldProbeWindowContent(processName, title))
            {
                _ = ProbeInitialWindowContentAsync(item);
            }
            _mediaSessionService.RefreshSoon();
            StatusChanged?.Invoke(this, $"Shelved {item.ProcessName}");
            ThumbnailRefreshRequested?.Invoke(this, EventArgs.Empty);
            if (finalResult == "rollback")
            {
                finalResult = item.LastDwmRegisterResult < 0 || item.IsPreviewStatusOnly
                    ? "placeholder-only"
                    : "success";
            }

            return item;
        }
        catch
        {
            if (!rollbackHandled)
            {
                if (!cardVisible && item is not null)
                {
                    _removeItemFromShelf(item);
                    _items.Remove(item);
                    ShelvedWindowRegistry.Remove(item);
                }
                else if (!cardVisible && shelfTarget is not null)
                {
                    shelfTarget.Window.ParkWhenEmpty();
                }

                if (!sourceParked && item is not null)
                {
                    RestoreSourceWindow(item, activate: false);
                }

                if (!cardVisible && thumbnailHandle != IntPtr.Zero)
                {
                    NativeMethods.DwmUnregisterThumbnail(thumbnailHandle);
                }
            }

            throw;
        }
        finally
        {
            var foregroundAfter = NativeMethods.GetForegroundWindow();
            log.Add($"foreground.after={ShelvingAttemptLog.FormatHwnd(foregroundAfter)}");
            log.Add($"final={finalResult} cardVisible={cardVisible} sourceParked={sourceParked}");
            log.Flush();
        }
    }

    // Taskbar-style Peek: temporarily show the real window at its original place without activating it.
    internal bool BeginWindowPeek(ShelvedWindow item)
    {
        if (_isRestoringAll || !_items.Contains(item))
        {
            return false;
        }

        // A hide whose verification failed can leave the phase stale while the window actually settled
        // offscreen. Trust the real position, not the bookkeeping.
        if (item.PeekPhase != PeekPhase.Shelved &&
            NativeMethods.IsWindow(item.SourceHwnd) &&
            !IsOnAnyMonitor(item.SourceHwnd))
        {
            item.PeekPhase = PeekPhase.Shelved;
        }

        var next = WindowPeekRules.Next(item.PeekPhase, PeekEvent.PointerEnter, out var reveal, out _);
        if (!reveal)
        {
            item.PeekPhase = next;
            return true;
        }

        if (!item.IsSourceAlive || !NativeMethods.IsWindow(item.SourceHwnd))
        {
            return false;
        }

        if (!NativeMethods.CanManipulateProcessWindow(item.SourceProcessId, out _, out _, out _, out var uipiDetail))
        {
            StatusChanged?.Invoke(this, $"Peek unavailable: {uipiDetail}");
            return false;
        }

        try
        {
            RevealSourceForPeek(item);
        }
        catch (Exception ex)
        {
            // Never leave a half-revealed window behind: try to put it back and say what happened.
            var parked = TryParkVerified(item, out var parkError);
            StatusChanged?.Invoke(
                this,
                parked ? $"Peek failed: {ex.Message}" : $"Peek failed: {ex.Message}; window may be visible ({parkError})");
            return false;
        }

        item.PeekPhase = next;
        return true;
    }

    internal bool RequestPeekDismiss(ShelvedWindow item)
    {
        var next = WindowPeekRules.Next(item.PeekPhase, PeekEvent.PointerLeave, out _, out _);
        var changed = next != item.PeekPhase;
        item.PeekPhase = next;
        return changed;
    }

    internal bool EndWindowPeek(ShelvedWindow item, bool force = false)
    {
        var next = WindowPeekRules.Next(
            item.PeekPhase,
            force ? PeekEvent.ForceEnd : PeekEvent.DismissElapsed,
            out _,
            out var park);
        if (!park)
        {
            return false;
        }

        if (!_items.Contains(item) || !NativeMethods.IsWindow(item.SourceHwnd))
        {
            item.PeekPhase = PeekPhase.Shelved;
            return false;
        }

        if (!TryParkVerified(item, out var error))
        {
            // Phase stays PeekVisible-ish so the window is not reported as shelved while it is still visible.
            StatusChanged?.Invoke(this, $"Peek hide failed: {error}");
            return false;
        }

        item.PeekPhase = next;
        return true;
    }

    // Permanent restore/removal: drop Peek bookkeeping without moving the window.
    internal void ResetPeekState(ShelvedWindow item)
    {
        item.PeekPhase = PeekPhase.Shelved;
    }

    private static void RevealSourceForPeek(ShelvedWindow item)
    {
        var previousForeground = NativeMethods.GetForegroundWindow();

        // Maximized windows are shown at their saved maximized rectangle but stay in the normal state the
        // parked window already has. A real maximize/un-maximize costs ~1.5s inside the app, un-maximizing
        // via SetWindowPlacement is clamped back onto the desktop (visible), and neither is needed for a
        // transient preview. Permanent restore still applies OriginalPlacement (real maximize).
        var rect = GetSafeRestoreRect(item);
        var deviceName = item.OriginalMonitorKey.Split(':')[0];
        var virtualMonitor = MonitorService.GetMonitors()
            .FirstOrDefault(m => m.Key.Split(':')[0] == deviceName);
        var previousContext = NativeMethods.SetThreadDpiAwarenessContext(
            NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try
        {
            var physicalMonitor = MonitorService.GetMonitors()
                .FirstOrDefault(m => m.Key.Split(':')[0] == deviceName);
            if (virtualMonitor.Key is not null && physicalMonitor.Key is not null)
            {
                rect = MonitorGeometry.MapBetweenMonitorSpaces(rect, virtualMonitor.Bounds, physicalMonitor.Bounds);
            }

            const int flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_SHOWWINDOW;
            if (!NativeMethods.SetWindowPos(item.SourceHwnd, NativeMethods.HWND_TOP, rect.Left, rect.Top, rect.Width, rect.Height, flags))
            {
                NativeMethods.ThrowLastWin32Error("SetWindowPos");
            }

            // Crossing a DPI boundary makes the target app rescale itself after the move. A second,
            // same-DPI placement makes the requested size stick.
            if (NativeMethods.GetWindowRect(item.SourceHwnd, out var actual) &&
                (actual.Left != rect.Left || actual.Top != rect.Top || actual.Width != rect.Width || actual.Height != rect.Height))
            {
                NativeMethods.SetWindowPos(item.SourceHwnd, NativeMethods.HWND_TOP, rect.Left, rect.Top, rect.Width, rect.Height, flags);
            }
        }
        finally
        {
            if (previousContext != IntPtr.Zero)
            {
                NativeMethods.SetThreadDpiAwarenessContext(previousContext);
            }
        }

        // Without this only the window that still holds focus (the last one shelved) appears; every other
        // one is revealed behind whatever the user is working in.
        if (!NativeMethods.RaiseWithoutActivating(item.SourceHwnd))
        {
            Trace.WriteLine(
                $"LiveShelf peek raise failed card={item.Id} hwnd=0x{item.SourceHwnd.ToInt64():X} win32={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        }

        // Defensive: if the OS activated the peeked window anyway, hand focus straight back.
        if (previousForeground != IntPtr.Zero &&
            previousForeground != item.SourceHwnd &&
            NativeMethods.GetForegroundWindow() == item.SourceHwnd)
        {
            NativeMethods.SetForegroundWindow(previousForeground);
        }
    }

    // First choice for hiding a peeked window: one direct SetWindowPos to a spot beside the window's own
    // monitor, so no cross-DPI rescale, no intermediate on-screen position and no retry is needed.
    private bool TryParkBesideHomeMonitor(ShelvedWindow item, IReadOnlyList<DisplayMonitor> monitors)
    {
        if (NativeMethods.IsZoomed(item.SourceHwnd))
        {
            return false;
        }

        var target = MonitorGeometry.GetSameDpiParkingRect(
            item.OriginalSourceRect,
            item.MonitorBounds,
            NativeMethods.GetVirtualScreenRect(),
            monitors);
        if (target is not { } rect)
        {
            return false;
        }

        var preserveSize = SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy);
        var moved = NativeMethods.SetWindowPos(
            item.SourceHwnd,
            NativeMethods.HWND_BOTTOM,
            rect.Left,
            rect.Top,
            preserveSize ? 0 : rect.Width,
            preserveSize ? 0 : rect.Height,
            preserveSize
                ? SourceWindowPolicyRules.GetLivePreviewParkFlags()
                : SourceWindowPolicyRules.GetNormalParkFlags());
        if (!moved)
        {
            Trace.WriteLine(
                $"LiveShelf peek hide SetWindowPos failed card={item.Id} hwnd=0x{item.SourceHwnd.ToInt64():X} win32={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            return false;
        }

        if (!NativeMethods.GetWindowRect(item.SourceHwnd, out var actual) ||
            IsOnAnyMonitor(item.SourceHwnd))
        {
            Trace.WriteLine(
                $"LiveShelf peek hide beside-home park not verified card={item.Id} requested={ShelvingAttemptLog.FormatRect(rect)} actual={ShelvingAttemptLog.FormatRect(actual)}");
            return false;
        }

        item.ParkedBounds = rect;
        return true;
    }

    // Judged in real pixels: Nook's DPI-virtualized view misreports positions beside a scaled monitor.
    private static bool IsOnAnyMonitor(IntPtr hwnd)
    {
        var previousContext = NativeMethods.SetThreadDpiAwarenessContext(
            NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try
        {
            return NativeMethods.GetWindowRect(hwnd, out var rect) &&
                   MonitorGeometry.HasVisibleMonitorOverlap(rect, MonitorService.GetMonitors());
        }
        finally
        {
            if (previousContext != IntPtr.Zero)
            {
                NativeMethods.SetThreadDpiAwarenessContext(previousContext);
            }
        }
    }

    // Same park + overlap verification (with far-margin retry) that shelving uses, without throwing.
    private bool TryParkVerified(ShelvedWindow item, out string error)
    {
        error = string.Empty;
        try
        {
            var monitors = MonitorService.GetMonitors();
            if (TryParkBesideHomeMonitor(item, monitors))
            {
                return true;
            }

            item.ParkedBounds = ParkSourceWindow(item);
            if (IsOnAnyMonitor(item.SourceHwnd))
            {
                var farMarginPx = Math.Max(1920, NativeMethods.GetVirtualScreenRect().Width);
                item.ParkedBounds = ParkSourceWindow(item, extraMarginPx: farMarginPx);
                if (IsOnAnyMonitor(item.SourceHwnd))
                {
                    NativeMethods.GetWindowRect(item.SourceHwnd, out var actual);
                    error = $"window remained visible after parking (actual={ShelvingAttemptLog.FormatRect(actual)})";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Restore(ShelvedWindow item)
    {
        if (!_items.Contains(item))
        {
            return;
        }

        item.PeekPhase = PeekPhase.Shelved;
        _inFlightContentProbes.Remove(item);
        _agentSessions.UnlinkCard(item);
        UnregisterThumbnail(item);

        RestoreSourceWindow(item, activate: true);
        ShelvedWindowRegistry.Remove(item);

        _removeItemFromShelf(item);
        _items.Remove(item);
        StatusChanged?.Invoke(this, "Ready");
    }

    public void Remove(ShelvedWindow item, bool restoreIfAlive)
    {
        if (!_items.Contains(item))
        {
            return;
        }

        item.PeekPhase = PeekPhase.Shelved;

        _inFlightContentProbes.Remove(item);
        _agentSessions.UnlinkCard(item);
        UnregisterThumbnail(item);

        if (restoreIfAlive && NativeMethods.IsWindow(item.SourceHwnd))
        {
            RestoreSourceWindow(item, activate: false);
        }

        ShelvedWindowRegistry.Remove(item);

        _removeItemFromShelf(item);
        _items.Remove(item);
        StatusChanged?.Invoke(this, "Ready");
    }

    public void CloseSource(ShelvedWindow item)
    {
        if (!_items.Contains(item))
        {
            return;
        }

        item.PeekPhase = PeekPhase.Shelved;

        _inFlightContentProbes.Remove(item);
        _agentSessions.UnlinkCard(item);
        UnregisterThumbnail(item);

        if (NativeMethods.IsWindow(item.SourceHwnd))
        {
            NativeMethods.PostMessageW(item.SourceHwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        ShelvedWindowRegistry.Remove(item);

        _removeItemFromShelf(item);
        _items.Remove(item);
        StatusChanged?.Invoke(this, "Ready");
    }

    public void ToggleMediaPlayback(ShelvedWindow item)
    {
        if (!_items.Contains(item) || string.IsNullOrWhiteSpace(item.MediaSessionId))
        {
            return;
        }

        _ = _mediaSessionService.TogglePlayPauseAsync(item.MediaSessionId);
    }

    // User-triggered "restore everything": Nook keeps running, so nothing is torn down.
    // RestoreAll() below is the shutdown path and permanently disables this shelver.
    public void RestoreAllWindows()
    {
        if (_isRestoringAll)
        {
            return;
        }

        var failure = string.Empty;
        foreach (var item in _items.ToArray())
        {
            try
            {
                RestoreForShutdown(item);
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }
        }

        StatusChanged?.Invoke(this, failure.Length == 0 ? "Restored shelved windows" : $"Restore failed: {failure}");
    }

    public void RestoreAll()
    {
        if (_isRestoringAll)
        {
            return;
        }

        _isRestoringAll = true;
        _inFlightContentProbes.Clear();
        _monitorTimer.Stop();
        _items.CollectionChanged -= Items_CollectionChanged;
        if (_foregroundWinEventHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundWinEventHook);
            _foregroundWinEventHook = IntPtr.Zero;
        }
        try { _iconQueue.CompleteAdding(); } catch { }
        _eventBridge.Dispose();
        _agentEventService.Dispose();
        _mediaSessionService.Dispose();

        foreach (var item in _items.ToArray())
        {
            RestoreForShutdown(item);
        }

        StatusChanged?.Invoke(this, "Ready");
    }

    public void SetThumbnailVisible(ShelvedWindow item, bool visible)
    {
        if (!_items.Contains(item))
        {
            return;
        }

        item.IsThumbnailVisible = visible;
        UpdateThumbnailVisibility(item, visible);

        if (visible)
        {
            ThumbnailRefreshRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public void HideThumbnail(ShelvedWindow item)
    {
        HideThumbnailPreview(item);
    }

    internal void RefreshSourceMetadataForPreview(ShelvedWindow item, IntPtr probeHwnd)
    {
        if (!_items.Contains(item))
        {
            return;
        }

        if (!NativeMethods.IsWindow(item.SourceHwnd))
        {
            item.IsSourceAlive = false;
            SetBadgeAndAlert(item, ShelfBadgeKind.Closed);
            UnregisterThumbnail(item);
            return;
        }

        item.IsSourceAlive = true;
        UpdateWindowTitleIfChanged(item);
        NudgeSourceWindowRepaint(item);

        if (item.IsMediaCard || item.IsPreviewStatusOnly)
        {
            return;
        }

        if (item.ThumbnailHandle != IntPtr.Zero)
        {
            if (NativeMethods.DwmQueryThumbnailSourceSize(item.ThumbnailHandle, out var activeSize) >= 0 &&
                DwmThumbnailLayout.HasUsableSourceSize(activeSize))
            {
                item.LastThumbnailSourceSize = activeSize;
            }

            return;
        }

        if (probeHwnd != IntPtr.Zero &&
            NativeMethods.DwmRegisterThumbnail(probeHwnd, item.SourceHwnd, out var tempProbe) >= 0 &&
            tempProbe != IntPtr.Zero)
        {
            if (NativeMethods.DwmQueryThumbnailSourceSize(tempProbe, out var queriedSize) >= 0 &&
                DwmThumbnailLayout.HasUsableSourceSize(queriedSize))
            {
                item.LastThumbnailSourceSize = queriedSize;
            }

            NativeMethods.DwmUnregisterThumbnail(tempProbe);
        }
    }

    internal void PrepareHoverPreview(ShelvedWindow item, IntPtr shelfHwnd)
    {
        if (!_items.Contains(item))
        {
            return;
        }

        if (!NativeMethods.IsWindow(item.SourceHwnd))
        {
            item.IsSourceAlive = false;
            SetBadgeAndAlert(item, ShelfBadgeKind.Closed);
            UnregisterThumbnail(item);
            return;
        }

        item.IsSourceAlive = true;
        UpdateWindowTitleIfChanged(item);

        if (item.IsMediaCard || item.IsPreviewStatusOnly || shelfHwnd == IntPtr.Zero)
        {
            return;
        }

        // Reuse the existing shared DWM thumbnail registration when already bound to this shelf HWND.
        if (item.ThumbnailHandle != IntPtr.Zero && item.ThumbnailShelfHwnd == shelfHwnd)
        {
            var queryResult = NativeMethods.DwmQueryThumbnailSourceSize(item.ThumbnailHandle, out var sourceSize);
            item.LastDwmQueryResult = queryResult;
            if (queryResult < 0 || !DwmThumbnailLayout.HasUsableSourceSize(sourceSize))
            {
                RefreshThumbnailRegistration(item, unregisterFirst: true);
                if (item.ThumbnailHandle != IntPtr.Zero)
                {
                    queryResult = NativeMethods.DwmQueryThumbnailSourceSize(item.ThumbnailHandle, out sourceSize);
                    item.LastDwmQueryResult = queryResult;
                }
            }

            if (item.ThumbnailHandle == IntPtr.Zero || queryResult < 0 || !DwmThumbnailLayout.HasUsableSourceSize(sourceSize))
            {
                item.SetHoverFallback(true, "Live preview unavailable");
            }
            else
            {
                item.LastThumbnailSourceSize = sourceSize;
                item.SetHoverFallback(false, string.Empty);
            }
        }
        else
        {
            // No shared handle on this shelf HWND yet: register a preview-specific handle.
            item.ThumbnailShelfHwnd = shelfHwnd;
            RefreshThumbnailRegistration(item, unregisterFirst: item.ThumbnailHandle != IntPtr.Zero);
            item.IsThumbnailPreviewOwned = item.ThumbnailHandle != IntPtr.Zero;
            if (item.ThumbnailHandle == IntPtr.Zero)
            {
                item.SetHoverFallback(true, "Live preview unavailable");
            }
            else
            {
                var queryResult = NativeMethods.DwmQueryThumbnailSourceSize(item.ThumbnailHandle, out var sourceSize);
                item.LastDwmQueryResult = queryResult;
                if (queryResult >= 0 && DwmThumbnailLayout.HasUsableSourceSize(sourceSize))
                {
                    item.LastThumbnailSourceSize = sourceSize;
                    item.SetHoverFallback(false, string.Empty);
                }
                else
                {
                    item.SetHoverFallback(true, "Live preview paused while parked");
                }
            }
        }

        NudgeSourceWindowRepaint(item);
    }

    internal bool RefreshLivePreviewState(ShelvedWindow item)
    {
        if (!_items.Contains(item))
        {
            return false;
        }

        if (!NativeMethods.IsWindow(item.SourceHwnd))
        {
            if (item.IsSourceAlive)
            {
                item.IsSourceAlive = false;
                SetBadgeAndAlert(item, ShelfBadgeKind.Closed);
            }

            UnregisterThumbnail(item);
            return false;
        }

        item.IsSourceAlive = true;
        UpdateWindowTitleIfChanged(item);

        if (!item.IsMediaCard && !item.IsPreviewStatusOnly)
        {
            if (item.ThumbnailHandle == IntPtr.Zero ||
                item.LastDwmQueryResult < 0 ||
                item.LastDwmUpdateResult < 0)
            {
                var hadSharedHandle = item.ThumbnailHandle != IntPtr.Zero && !item.IsThumbnailPreviewOwned;
                RefreshThumbnailRegistration(item, unregisterFirst: item.ThumbnailHandle != IntPtr.Zero);
                if (!hadSharedHandle && item.ThumbnailHandle != IntPtr.Zero)
                {
                    item.IsThumbnailPreviewOwned = true;
                }
            }

            if (item.ThumbnailHandle == IntPtr.Zero)
            {
                item.SetHoverFallback(true, "Live preview unavailable");
            }
            else
            {
                var queryResult = NativeMethods.DwmQueryThumbnailSourceSize(item.ThumbnailHandle, out var sourceSize);
                item.LastDwmQueryResult = queryResult;
                if (queryResult >= 0 && DwmThumbnailLayout.HasUsableSourceSize(sourceSize))
                {
                    item.LastThumbnailSourceSize = sourceSize;
                    if (item.LastDwmUpdateResult >= 0)
                    {
                        item.SetHoverFallback(false, string.Empty);
                    }
                }
                else
                {
                    item.SetHoverFallback(true, "Live preview paused while parked");
                }
            }

            NudgeSourceWindowRepaint(item);
        }

        return true;
    }

    internal void SetThumbnailOpacity(ShelvedWindow item, byte opacity, bool visible)
    {
        if (!_items.Contains(item) ||
            item.ThumbnailHandle == IntPtr.Zero ||
            !item.IsSourceAlive ||
            !ShouldShowThumbnail(item))
        {
            return;
        }

        var properties = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_VISIBLE | NativeMethods.DWM_TNP_OPACITY,
            opacity = visible ? opacity : (byte)0,
            fVisible = visible
        };

        NativeMethods.DwmUpdateThumbnailProperties(item.ThumbnailHandle, ref properties);
    }

    internal void ReleaseHoverPreviewThumbnail(ShelvedWindow item)
    {
        item.IsThumbnailVisible = false;
        item.SetHoverFallback(false, string.Empty);
        HideThumbnailPreview(item);

        // Unregister only preview-specific registrations; preserve shared shelved-window handles.
        if (item.IsThumbnailPreviewOwned)
        {
            UnregisterThumbnail(item);
        }
    }

    private void UpdateWindowTitleIfChanged(ShelvedWindow item)
    {
        var title = NativeMethods.GetWindowTitle(item.SourceHwnd);
        var nextTitle = string.IsNullOrWhiteSpace(title) ? item.ProcessName : title;
        if (!string.Equals(item.Title, nextTitle, StringComparison.Ordinal))
        {
            item.Title = nextTitle;
        }
    }

    private static void NudgeSourceWindowRepaint(ShelvedWindow item)
    {
        if (item.SourceHwnd == IntPtr.Zero || !NativeMethods.IsWindow(item.SourceHwnd))
        {
            return;
        }

        // Non-blocking invalidate so parked apps that pause painting while offscreen
        // still queue a repaint for DWM thumbnail capture when hovered.
        NativeMethods.InvalidateRect(item.SourceHwnd, IntPtr.Zero, false);
    }

    public int UpdateThumbnailDestination(
        ShelvedWindow item,
        NativeMethods.RECT hostBounds,
        NativeMethods.RECT visibleBounds,
        byte targetOpacity = 255)
    {
        if (!item.IsSourceAlive)
        {
            return unchecked((int)0x80004005);
        }

        if (item.ThumbnailHandle == IntPtr.Zero)
        {
            RecordBadPreviewSample(item, "Live preview unavailable");
            return unchecked((int)0x80004005);
        }

        if (item.IsPreviewStatusOnly)
        {
            HideThumbnailPreview(item);
            return unchecked((int)0x80004005);
        }

        if (item.IsMediaCard)
        {
            HideThumbnailPreview(item);
            return unchecked((int)0x80004005);
        }

        var queryResult = NativeMethods.DwmQueryThumbnailSourceSize(item.ThumbnailHandle, out var sourceSize);
        item.LastDwmQueryResult = queryResult;
        var hasSourceSize = queryResult >= 0 && DwmThumbnailLayout.HasUsableSourceSize(sourceSize);
        if (hasSourceSize)
        {
            ObserveThumbnailSourceSize(item, sourceSize);
        }
        else
        {
            RecordBadPreviewSample(item, "Live preview source unavailable");
        }

        var destination = hostBounds;
        var sourceRect = default(NativeMethods.RECT);
        if (hasSourceSize)
        {
            var placement = DwmThumbnailLayout.ComputeVisiblePlacement(hostBounds, visibleBounds, sourceSize);
            if (placement is null)
            {
                HideThumbnailPreview(item);
                return unchecked((int)0x80004005);
            }

            destination = placement.Value.Destination;
            sourceRect = placement.Value.Source;
        }
        else if (!DwmThumbnailLayout.TryIntersect(hostBounds, visibleBounds, out destination))
        {
            HideThumbnailPreview(item);
            return unchecked((int)0x80004005);
        }

        var flags =
            NativeMethods.DWM_TNP_RECTDESTINATION |
            NativeMethods.DWM_TNP_VISIBLE |
            NativeMethods.DWM_TNP_OPACITY |
            NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY;

        if (hasSourceSize)
        {
            flags |= NativeMethods.DWM_TNP_RECTSOURCE;
        }

        var properties = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = flags,
            rcDestination = destination,
            rcSource = sourceRect,
            opacity = item.IsThumbnailVisible && ShouldShowThumbnail(item) ? targetOpacity : (byte)0,
            fVisible = item.IsThumbnailVisible && ShouldShowThumbnail(item),
            fSourceClientAreaOnly = false
        };

        var updateResult = NativeMethods.DwmUpdateThumbnailProperties(item.ThumbnailHandle, ref properties);
        item.LastDwmUpdateResult = updateResult;
        item.LastThumbnailDestination = destination;
        if (updateResult < 0)
        {
            item.IsSourceAlive = NativeMethods.IsWindow(item.SourceHwnd);
            if (item.IsThumbnailVisible)
            {
                item.SetHoverFallback(true, "Live preview refresh failed");
            }

            RecordBadPreviewSample(item, "Live preview refresh failed");
        }
        else if (item.IsThumbnailVisible)
        {
            item.SetHoverFallback(!hasSourceSize, hasSourceSize ? string.Empty : "Live preview paused while parked");
        }

        return updateResult;
    }

    private static void UpdateThumbnailVisibility(ShelvedWindow item, bool visible)
    {
        if (item.ThumbnailHandle == IntPtr.Zero || !item.IsSourceAlive)
        {
            return;
        }

        visible &= ShouldShowThumbnail(item);
        var properties = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_VISIBLE | NativeMethods.DWM_TNP_OPACITY,
            opacity = visible ? (byte)255 : (byte)0,
            fVisible = visible
        };

        NativeMethods.DwmUpdateThumbnailProperties(item.ThumbnailHandle, ref properties);
    }

    private static void HideThumbnailPreview(ShelvedWindow item)
    {
        if (item.ThumbnailHandle == IntPtr.Zero || !item.IsSourceAlive)
        {
            return;
        }

        var properties = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_VISIBLE | NativeMethods.DWM_TNP_OPACITY,
            opacity = 0,
            fVisible = false
        };

        NativeMethods.DwmUpdateThumbnailProperties(item.ThumbnailHandle, ref properties);
    }

    private static bool ShouldShowThumbnail(ShelvedWindow item)
    {
        if (item.IsPreviewStatusOnly || item.IsMediaCard)
        {
            return false;
        }

        return !item.IsMediaCard;
    }

    private static NativeMethods.RECT ParkSourceWindow(
        ShelvedWindow item,
        bool allowLivePreviewMoveToOriginal = false,
        int extraMarginPx = 96)
    {
        return SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy)
            ? ParkLivePreviewSourceWindow(item, allowLivePreviewMoveToOriginal, extraMarginPx)
            : ParkNormalSourceWindow(item.SourceHwnd, item.OriginalSourceRect, extraMarginPx);
    }

    private static NativeMethods.RECT ParkNormalSourceWindow(
        IntPtr sourceHwnd,
        NativeMethods.RECT currentRect,
        int marginPx = 96)
    {
        // Work in real (physical) pixels. In Nook's own DPI-virtualized space a point past a monitor with
        // different scaling is converted wrongly: the window lands visibly on screen and needs a retry.
        var deviceName = MonitorGeometry.FindBestMonitor(currentRect, MonitorService.GetMonitors())!.Value.Key.Split(':')[0];
        var virtualHome = MonitorService.GetMonitors().First(m => m.Key.Split(':')[0] == deviceName);
        var previousContext = NativeMethods.SetThreadDpiAwarenessContext(
            NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try
        {
            var monitors = MonitorService.GetMonitors();
            var home = monitors.First(m => m.Key.Split(':')[0] == deviceName);
            var physicalRect = MonitorGeometry.MapBetweenMonitorSpaces(currentRect, virtualHome.Bounds, home.Bounds);
            var virtualScreen = NativeMethods.GetVirtualScreenRect();

            // First choice keeps the window nearest its own monitor, so the app never has to rescale.
            var sameDpi = marginPx == 96
                ? MonitorGeometry.GetSameDpiParkingRect(physicalRect, home.Bounds, virtualScreen, monitors)
                : null;
            var parkedRect = sameDpi ?? MonitorGeometry.GetOffscreenParkingRect(
                physicalRect, home.WorkArea, virtualScreen, monitors, marginPx);

            var placement = NativeMethods.WINDOWPLACEMENT.Create();
            if (NativeMethods.GetWindowPlacement(sourceHwnd, ref placement) &&
                (placement.ShowCmd == NativeMethods.SW_SHOWMAXIMIZED ||
                 placement.ShowCmd == NativeMethods.SW_SHOWMINIMIZED))
            {
                // Windows pulls an offscreen restore rectangle back onto the primary monitor, so a maximized
                // window is un-maximized exactly where it already is (no jump, no rescale) and moved away below.
                // A minimized window is restored straight to the parking rect.
                placement.NormalPosition =
                    placement.ShowCmd == NativeMethods.SW_SHOWMAXIMIZED &&
                    NativeMethods.GetWindowRect(sourceHwnd, out var maximizedRect)
                        ? maximizedRect
                        : parkedRect;
                placement.ShowCmd = NativeMethods.SW_SHOWNOACTIVATE;
                NativeMethods.SetWindowPlacement(sourceHwnd, ref placement);
            }

            if (!NativeMethods.SetWindowPos(
                    sourceHwnd,
                    NativeMethods.HWND_BOTTOM,
                    parkedRect.Left,
                    parkedRect.Top,
                    parkedRect.Width,
                    parkedRect.Height,
                    SourceWindowPolicyRules.GetNormalParkFlags()))
            {
                NativeMethods.ThrowLastWin32Error("SetWindowPos");
            }

            return parkedRect;
        }
        finally
        {
            if (previousContext != IntPtr.Zero)
            {
                NativeMethods.SetThreadDpiAwarenessContext(previousContext);
            }
        }
    }

    private static NativeMethods.RECT ParkLivePreviewSourceWindow(
        ShelvedWindow item,
        bool allowMoveToOriginal = false,
        int marginPx = 96)
    {
        Trace.WriteLine(
            $"LiveShelf source demote once card={item.Id} hwnd=0x{item.SourceHwnd.ToInt64():X} policy={item.SourceWindowPolicy} moveToOriginal={allowMoveToOriginal}");
        var parkedRect = GetParkedSourceRect(item.OriginalSourceRect, item.MonitorBounds, marginPx);
        if (!allowMoveToOriginal)
        {
            var placement = NativeMethods.WINDOWPLACEMENT.Create();
            if (NativeMethods.GetWindowPlacement(item.SourceHwnd, ref placement) &&
                (placement.ShowCmd == NativeMethods.SW_SHOWMAXIMIZED ||
                 placement.ShowCmd == NativeMethods.SW_SHOWMINIMIZED))
            {
                placement.NormalPosition = parkedRect;
                placement.ShowCmd = NativeMethods.SW_SHOWNOACTIVATE;
                NativeMethods.SetWindowPlacement(item.SourceHwnd, ref placement);
            }
        }

        NativeMethods.SetWindowPos(
            item.SourceHwnd,
            NativeMethods.HWND_NOTOPMOST,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE);

        var flags = SourceWindowPolicyRules.GetLivePreviewParkFlags();
        var x = parkedRect.Left;
        var y = parkedRect.Top;
        if (allowMoveToOriginal)
        {
            flags = SourceWindowPolicyRules.GetLivePreviewMoveToOriginalFlags();
            x = item.OriginalSourceRect.Left;
            y = item.OriginalSourceRect.Top;
        }

        if (!NativeMethods.SetWindowPos(
                item.SourceHwnd,
                NativeMethods.HWND_BOTTOM,
                x,
                y,
                0,
                0,
                flags))
        {
            NativeMethods.ThrowLastWin32Error("SetWindowPos");
        }

        return allowMoveToOriginal ? item.OriginalSourceRect : parkedRect;
    }

    private static NativeMethods.RECT GetParkedSourceRect(
        NativeMethods.RECT currentRect,
        NativeMethods.RECT monitorBounds,
        int marginPx = 96)
    {
        return MonitorGeometry.GetOffscreenParkingRect(
            currentRect,
            monitorBounds,
            NativeMethods.GetVirtualScreenRect(),
            MonitorService.GetMonitors(),
            marginPx);
    }

    private static bool RectsEqual(NativeMethods.RECT first, NativeMethods.RECT second)
    {
        return first.Left == second.Left &&
               first.Top == second.Top &&
               first.Right == second.Right &&
               first.Bottom == second.Bottom;
    }

    private void RestoreForShutdown(ShelvedWindow item)
    {
        try
        {
            item.PeekPhase = PeekPhase.Shelved;
            _inFlightContentProbes.Remove(item);
            _agentSessions.UnlinkCard(item);
            UnregisterThumbnail(item);
            RestoreSourceWindow(item, activate: false);
            ShelvedWindowRegistry.Remove(item);
        }
        finally
        {
            _removeItemFromShelf(item);
            _items.Remove(item);
        }
    }

    private static void RestoreSourceWindow(ShelvedWindow item, bool activate)
    {
        if (!NativeMethods.IsWindow(item.SourceHwnd))
        {
            return;
        }

        var placement = item.OriginalPlacement;
        placement.Length = NativeMethods.WINDOWPLACEMENT.Create().Length;
        var safeRestoreRect = GetSafeRestoreRect(item);
        if (placement.ShowCmd != NativeMethods.SW_SHOWMAXIMIZED)
        {
            placement.NormalPosition = safeRestoreRect;
        }
        else
        {
            placement.NormalPosition = GetSafeMonitorRect(placement.NormalPosition, item.OriginalMonitorKey);
        }

        RestoreLivePreviewSourceBounds(item, activate);

        var placementApplied = NativeMethods.SetWindowPlacement(item.SourceHwnd, ref placement);
        NativeMethods.ShowWindow(
            item.SourceHwnd,
            placementApplied ? GetRestoreShowCommand(placement.ShowCmd) : NativeMethods.SW_RESTORE);

        if (placement.ShowCmd != NativeMethods.SW_SHOWMAXIMIZED &&
            safeRestoreRect.Width > 0 &&
            safeRestoreRect.Height > 0)
        {
            var flags = NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOOWNERZORDER;
            if (!activate)
            {
                flags |= NativeMethods.SWP_NOACTIVATE;
            }

            NativeMethods.SetWindowPos(
                item.SourceHwnd,
                activate ? NativeMethods.HWND_TOP : NativeMethods.HWND_NOTOPMOST,
                safeRestoreRect.Left,
                safeRestoreRect.Top,
                safeRestoreRect.Width,
                safeRestoreRect.Height,
                flags);
        }

        if (activate)
        {
            Trace.WriteLine(
                $"LiveShelf SetForegroundWindow restore hwnd=0x{item.SourceHwnd.ToInt64():X} card={item.Id}");
            NativeMethods.SetForegroundWindow(item.SourceHwnd);
        }
    }

    private static void RestoreLivePreviewSourceBounds(ShelvedWindow item, bool activate)
    {
        if (!SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy) ||
            item.OriginalSourceRect.Width <= 0 ||
            item.OriginalSourceRect.Height <= 0)
        {
            return;
        }

        var flags = NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOOWNERZORDER;
        if (!activate)
        {
            flags |= NativeMethods.SWP_NOACTIVATE;
        }

        var restoreRect = GetSafeRestoreRect(item);
        NativeMethods.SetWindowPos(
            item.SourceHwnd,
            activate ? NativeMethods.HWND_TOP : NativeMethods.HWND_NOTOPMOST,
            restoreRect.Left,
            restoreRect.Top,
            restoreRect.Width,
            restoreRect.Height,
            flags);
    }

    private static NativeMethods.RECT GetSafeRestoreRect(ShelvedWindow item)
    {
        return GetSafeMonitorRect(item.OriginalSourceRect, item.OriginalMonitorKey);
    }

    private static NativeMethods.RECT GetSafeMonitorRect(NativeMethods.RECT rect, string monitorKey)
    {
        var monitors = MonitorService.GetMonitors();
        var found = MonitorGeometry.FindByKey(monitorKey, monitors);
        var monitor = found ?? monitors.FirstOrDefault(candidate => candidate.IsPrimary, monitors.FirstOrDefault());
        // Same screen at another scale or resolution: keep the window's relative place on it.
        if (found is not null && MonitorGeometry.TryGetKeyBounds(monitorKey, out var boundsThen))
        {
            rect = MonitorGeometry.MapBetweenMonitorSpaces(rect, boundsThen, monitor.Bounds);
        }

        if (monitor.Key is null || rect.Width <= 0 || rect.Height <= 0)
        {
            return rect;
        }

        // Preserve exact bounds when already meaningfully on the target monitor (allows DWM invisible shadow frame).
        const int shadowTolerancePx = 16;
        var onTarget =
            MonitorGeometry.GetIntersectionArea(rect, monitor.WorkArea) > 0 &&
            rect.Left >= monitor.Bounds.Left - shadowTolerancePx &&
            rect.Top >= monitor.Bounds.Top - shadowTolerancePx &&
            rect.Right <= monitor.Bounds.Right + shadowTolerancePx &&
            rect.Bottom <= monitor.Bounds.Bottom + shadowTolerancePx &&
            rect.Width <= monitor.Bounds.Width + (shadowTolerancePx * 2) &&
            rect.Height <= monitor.Bounds.Height + (shadowTolerancePx * 2);

        return onTarget
            ? rect
            : MonitorService.FitRectIntoWorkArea(rect, monitor.WorkArea);
    }

    private static int GetRestoreShowCommand(int originalShowCommand)
    {
        return originalShowCommand switch
        {
            NativeMethods.SW_SHOWMAXIMIZED => NativeMethods.SW_SHOWMAXIMIZED,
            NativeMethods.SW_SHOWMINIMIZED or NativeMethods.SW_MINIMIZE or NativeMethods.SW_SHOWMINNOACTIVE => NativeMethods.SW_RESTORE,
            NativeMethods.SW_SHOWNORMAL or NativeMethods.SW_SHOW or NativeMethods.SW_SHOWNA or NativeMethods.SW_SHOWNOACTIVATE => originalShowCommand,
            _ => NativeMethods.SW_RESTORE
        };
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateMonitorTimerState();
    }

    private void OnForegroundChangedWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd != IntPtr.Zero &&
            !_isShelfWindow(hwnd) &&
            NativeMethods.IsNormalAppWindow(hwnd, IntPtr.Zero, out _))
        {
            _lastForegroundWindow = hwnd;
        }
    }

    private void UpdateMonitorTimerState()
    {
        if (_isRestoringAll)
        {
            _monitorTimer.Stop();
            return;
        }

        if (_items.Count > 0)
        {
            _monitorTimer.Interval = TimeSpan.FromSeconds(1);
            if (!_monitorTimer.IsEnabled)
            {
                _monitorTimer.Start();
            }

            return;
        }

        if (_agentSessions.Sessions.Count > 0)
        {
            _monitorTimer.Interval = TimeSpan.FromSeconds(5);
            if (!_monitorTimer.IsEnabled)
            {
                _monitorTimer.Start();
            }

            return;
        }

        _monitorTimer.Stop();
    }

    private void RunIconExtractionLoop()
    {
        try
        {
            foreach (var request in _iconQueue.GetConsumingEnumerable())
            {
                if (_isRestoringAll)
                {
                    break;
                }

                var icon = AppIconExtractor.ExtractForWindow(
                    request.ExePath,
                    request.Aumid,
                    request.Hwnd,
                    request.PixelSize);
                try
                {
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (!_isRestoringAll && _items.Contains(request.Item))
                        {
                            request.Item.SetExtractedIcon(icon);
                        }
                    }, DispatcherPriority.Background);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void MonitorTimer_Tick(object? sender, EventArgs e)
    {
        if (_items.Count == 0 && _agentSessions.Sessions.Count == 0)
        {
            UpdateMonitorTimerState();
            return;
        }

        var now = DateTime.UtcNow;
        if (_items.Count > 0)
        {
            var virtualScreen = NativeMethods.GetVirtualScreenRect();
            foreach (var item in _items.ToArray())
            {
                if (!NativeMethods.IsWindow(item.SourceHwnd))
                {
                    // A destroyed HWND never comes back (an app that recreates its window gets a new,
                    // unshelved one). First sighting marks the card; still gone on a later tick drops it.
                    item.PeekPhase = PeekPhase.Shelved;
                    if (item.IsSourceAlive)
                    {
                        item.IsSourceAlive = false;
                        SetBadgeAndAlert(item, ShelfBadgeKind.Closed);
                        UnregisterThumbnail(item);
                    }
                    else
                    {
                        Remove(item, restoreIfAlive: false);
                    }

                    continue;
                }

                item.IsSourceAlive = true;
                ObserveLivePreviewSourceWindow(item, virtualScreen);

                var title = NativeMethods.GetWindowTitle(item.SourceHwnd);
                var nextTitle = string.IsNullOrWhiteSpace(title) ? item.ProcessName : title;
                if (!string.Equals(item.Title, nextTitle, StringComparison.Ordinal))
                {
                    item.Title = nextTitle;
                    item.LastObservedChangeUtc = now;
                    item.HasDetectedChange = true;
                    item.HasReportedStable = false;
                    item.IsAgentLikeSession |= LooksLikeAgentSession(item.ProcessName, item.Title);
                    if (!item.IsMediaCard && !item.HasLinkedAgentSession)
                    {
                        SetBadgeAndAlert(item, GetTitleChangeBadge(item));
                    }

                    ApplyMediaSessions(_latestMediaSessions);
                }

                ObserveWindowContent(item, now);
            }
        }

        _agentSessions.SweepStaleSessions();
        _agentSessions.PruneOldUnlinkedSessions(now);
        _hookHealth.WriteSnapshot(_agentSessions.Sessions, _items);
        UpdateMonitorTimerState();

        if (_foregroundWinEventHook == IntPtr.Zero)
        {
            var foregroundWindow = NativeMethods.GetForegroundWindow();
            if (foregroundWindow != IntPtr.Zero &&
                !_isShelfWindow(foregroundWindow) &&
                NativeMethods.IsNormalAppWindow(foregroundWindow, IntPtr.Zero, out _))
            {
                _lastForegroundWindow = foregroundWindow;
            }
        }
    }

    private void EventBridge_EventReceived(object? sender, ShelfBridgeEvent bridgeEvent)
    {
        _dispatcher.InvokeAsync(() => ApplyBridgeEvent(bridgeEvent));
    }

    private async Task RefreshThumbnailAfterAsync(ShelvedWindow item, TimeSpan delay, bool reRegister)
    {
        try
        {
            await Task.Delay(delay);
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_items.Contains(item) || !item.IsSourceAlive || !NativeMethods.IsWindow(item.SourceHwnd))
                {
                    return;
                }

                if (reRegister)
                {
                    RefreshThumbnailRegistration(item);
                }

                ThumbnailRefreshRequested?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (TaskCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ObserveThumbnailSourceSize(ShelvedWindow item, NativeMethods.SIZE sourceSize)
    {
        if (DwmThumbnailLayout.IsSeverelyWrongSourceSize(sourceSize, item.OriginalSourceRect))
        {
            RecordBadPreviewSample(item, "Live preview source resized unexpectedly");
            return;
        }

        item.LastThumbnailSourceSize = sourceSize;
        if (!SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy))
        {
            return;
        }

        item.LivePreviewFailureCount = 0;
    }

    private void ObserveLivePreviewSourceWindow(
        ShelvedWindow item,
        NativeMethods.RECT virtualScreen)
    {
        if (!SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy) ||
            item.IsPreviewStatusOnly ||
            !NativeMethods.GetWindowRect(item.SourceHwnd, out var sourceRect))
        {
            return;
        }

        if (DwmThumbnailLayout.IsSeverelyWrongSourceSize(
                new NativeMethods.SIZE { Width = sourceRect.Width, Height = sourceRect.Height },
                item.OriginalSourceRect))
        {
            RecordBadPreviewSample(item, "Live preview source rect changed unexpectedly");
            return;
        }
    }

    private void RecordBadPreviewSample(ShelvedWindow item, string reason)
    {
        if (!SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy) ||
            item.IsPreviewStatusOnly)
        {
            return;
        }

        item.LivePreviewFailureCount++;
        if (item.LivePreviewFailureCount < BadPreviewSamplesBeforeRecovery)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (item.LivePreviewRecoveryAttempts < MaxPreviewRecoveryAttempts &&
            now - item.LastPreviewRecoveryUtc >= PreviewRecoveryCooldown)
        {
            item.LivePreviewFailureCount = 0;
            item.LivePreviewRecoveryAttempts++;
            item.LastPreviewRecoveryUtc = now;
            RefreshThumbnailRegistration(
                item,
                unregisterFirst: item.SourceWindowPolicy == SourceWindowPolicy.Media);
            ThumbnailRefreshRequested?.Invoke(this, EventArgs.Empty);
            _ = RefreshThumbnailAfterAsync(item, MediaThumbnailRecoveryDelay, reRegister: false);
            return;
        }

        var fallbackReason = item.IsMediaCard && item.BadgeKind == ShelfBadgeKind.Playing
            ? "Live preview stalled while media is playing"
            : reason;
        item.DowngradeToStatusOnlyPreview(fallbackReason);
        UpdateThumbnailVisibility(item, visible: false);
        ThumbnailRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RequestMediaThumbnailRecovery(ShelvedWindow item)
    {
        if (!item.IsSourceAlive || !NativeMethods.IsWindow(item.SourceHwnd))
        {
            return;
        }

        item.LivePreviewFailureCount = 0;
        if (item.ThumbnailHandle == IntPtr.Zero ||
            item.ThumbnailShelfHwnd == IntPtr.Zero ||
            !item.IsThumbnailVisible)
        {
            ThumbnailRefreshRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        RefreshThumbnailRegistration(
            item,
            unregisterFirst: item.SourceWindowPolicy == SourceWindowPolicy.Media);
        ThumbnailRefreshRequested?.Invoke(this, EventArgs.Empty);
        _ = RefreshThumbnailAfterAsync(item, MediaThumbnailRecoveryDelay, reRegister: false);
    }

    private void AgentEventService_EventReceived(object? sender, AgentEvent agentEvent)
    {
        _hookHealth.RecordEvent(agentEvent);
        _dispatcher.InvokeAsync(() =>
        {
            _agentSessions.ApplyEvent(agentEvent);
            _hookHealth.WriteSnapshot(_agentSessions.Sessions, _items);
            UpdateMonitorTimerState();
        });
    }

    private void AgentSessions_CardUpdateRequested(object? sender, AgentCardUpdate update)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (!string.Equals(update.Card.LinkedAgentKey, update.Session.Key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            update.Card.AgentDisplayTitle = FormatAgentDisplayTitle(update.Session.Source);
            if (IsFinalBadge(update.Badge.Kind) && update.Card.IsAcknowledgedAgentSignal(update.Badge.Kind, update.Badge.Detail))
            {
                return;
            }

            if (IsRunningBadge(update.Badge.Kind) || update.Badge.Kind == ShelfBadgeKind.WaitingForApproval)
            {
                update.Card.ClearAgentSignalAcknowledgement();
            }

            update.Card.SetHookedAgentStatus(update.Badge.Kind, update.Badge.Label, update.Badge.Detail);
            if (update.Badge.Notify)
            {
                AttentionRequested?.Invoke(this, update.Card);
            }

            if (ShouldRevealShelfForAgentCompletion(update))
            {
                AgentCompletionRequested?.Invoke(this, update.Card);
            }
        });
    }

    private void AgentSessions_AmbiguousLinkDetected(object? sender, AgentLinkAmbiguousEventArgs e)
    {
        _dispatcher.InvokeAsync(() =>
        {
            var first = e.Candidates.FirstOrDefault();
            if (first is null)
            {
                return;
            }

            var second = e.Candidates.Skip(1).FirstOrDefault();
            var cwd = string.IsNullOrWhiteSpace(e.Session.Cwd) ? e.Session.SessionId : e.Session.Cwd;
            var agentName = FormatAgentDisplayTitle(e.Session.Source);
            var message = second is null
                ? $"{agentName} session detected in:{Environment.NewLine}{cwd}{Environment.NewLine}{Environment.NewLine}Link it to {first.Card.Title}?"
                : $"{agentName} session detected in:{Environment.NewLine}{cwd}{Environment.NewLine}{Environment.NewLine}Yes: {first.Card.Title}{Environment.NewLine}No: {second.Card.Title}{Environment.NewLine}Cancel: Ignore";

            var buttons = second is null ? MessageBoxButton.YesNo : MessageBoxButton.YesNoCancel;
            var result = MessageBox.Show(message, "Link coding agent session", buttons, MessageBoxImage.Question);
            if (result == MessageBoxResult.Yes)
            {
                _agentSessions.LinkSessionToCard(e.Session, first.Card);
            }
            else if (result == MessageBoxResult.No && second is not null)
            {
                _agentSessions.LinkSessionToCard(e.Session, second.Card);
            }
            else
            {
                StatusChanged?.Invoke(this, $"{agentName} session left unlinked");
            }
        });
    }

    private void MediaSessionService_SessionsChanged(
        object? sender,
        IReadOnlyList<MediaSessionSnapshot> sessions)
    {
        _dispatcher.InvokeAsync(() => ApplyMediaSessions(sessions));
    }

    private void ApplyBridgeEvent(ShelfBridgeEvent bridgeEvent)
    {
        var item = FindBridgeTarget(bridgeEvent);
        if (item is null)
        {
            return;
        }

        if (item.HasLinkedAgentSession)
        {
            return;
        }

        var isAgentEvent = IsAgentBridgeEvent(bridgeEvent) ||
                           item.IsAgentLikeSession ||
                           LooksLikeAgentSession(item.ProcessName, item.Title);
        if (isAgentEvent)
        {
            item.IsAgentLikeSession = true;
        }

        var badge = GetBridgeBadge(bridgeEvent, item);
        if (badge is ShelfBadgeKind.None)
        {
            return;
        }

        var now = DateTime.UtcNow;
        item.LastObservedChangeUtc = now;
        item.HasDetectedChange = true;

        if (IsRunningBadge(badge))
        {
            item.ClearAgentSignalAcknowledgement();
            item.HasObservedBusySignal = true;
            item.HasReportedStable = false;
        }

        if (IsFinalBadge(badge))
        {
            item.HasReportedStable = true;
        }

        SetBadgeAndAlert(item, badge, force: true, BuildBridgeDetail(bridgeEvent));
    }

    private ShelvedWindow? FindBridgeTarget(ShelfBridgeEvent bridgeEvent)
    {
        if (bridgeEvent.Hwnd is > 0)
        {
            var hwnd = new IntPtr(bridgeEvent.Hwnd.Value);
            var byHwnd = _items.FirstOrDefault(item => item.SourceHwnd == hwnd);
            if (byHwnd is not null)
            {
                return byHwnd;
            }
        }

        if (bridgeEvent.EffectiveProcessId > 0)
        {
            var byProcessId = _items.FirstOrDefault(item => item.SourceProcessId == bridgeEvent.EffectiveProcessId);
            if (byProcessId is not null)
            {
                return byProcessId;
            }
        }

        if (!string.IsNullOrWhiteSpace(bridgeEvent.ProcessName))
        {
            var byProcessName = _items
                .Where(item => item.ProcessName.Contains(bridgeEvent.ProcessName, StringComparison.OrdinalIgnoreCase) ||
                               bridgeEvent.ProcessName.Contains(item.ProcessName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.LastObservedChangeUtc)
                .FirstOrDefault();

            if (byProcessName is not null)
            {
                return byProcessName;
            }
        }

        if (!string.IsNullOrWhiteSpace(bridgeEvent.EffectiveTitle))
        {
            var byTitle = _items
                .Where(item => item.Title.Contains(bridgeEvent.EffectiveTitle, StringComparison.OrdinalIgnoreCase) ||
                               bridgeEvent.EffectiveTitle.Contains(item.Title, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.LastObservedChangeUtc)
                .FirstOrDefault();

            if (byTitle is not null)
            {
                return byTitle;
            }
        }

        if (IsAgentBridgeEvent(bridgeEvent))
        {
            return _items
                .Where(item => item.IsAgentLikeSession || LooksLikeAgentSession(item.ProcessName, item.Title))
                .OrderByDescending(item => item.LastObservedChangeUtc)
                .FirstOrDefault();
        }

        return null;
    }

    private void ApplyMediaSessions(IReadOnlyList<MediaSessionSnapshot> sessions)
    {
        _latestMediaSessions = sessions;

        if (_items.Count == 0)
        {
            return;
        }

        var assignedSessionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in _items)
        {
            if (!CanBecomeMediaCard(item))
            {
                ClearMediaStatus(item);
                continue;
            }

            var match = FindBestMediaSessionMatch(item, sessions, assignedSessionIds);
            if (match is null)
            {
                ClearMediaStatus(item);
                continue;
            }

            assignedSessionIds.Add(match.SessionId);
            ApplyMediaStatus(item, match);
        }
    }

    private MediaSessionSnapshot? FindBestMediaSessionMatch(
        ShelvedWindow item,
        IReadOnlyList<MediaSessionSnapshot> sessions,
        HashSet<string> assignedSessionIds)
    {
        if (!CanBecomeMediaCard(item))
        {
            return null;
        }

        MediaSessionSnapshot? bestSession = null;
        var bestScore = 0;

        foreach (var session in sessions)
        {
            if (assignedSessionIds.Contains(session.SessionId) || !IsUsableMediaSession(session))
            {
                continue;
            }

            var score = ScoreMediaSessionMatch(item, session);
            if (score <= bestScore)
            {
                continue;
            }

            bestSession = session;
            bestScore = score;
        }

        if (bestSession is null)
        {
            return null;
        }

        var isBrowser = IsBrowserProcess(item.ProcessName);
        var threshold = isBrowser ? 48 : 32;
        if (isBrowser &&
            bestScore >= 34 &&
            CountShelvedBrowserWindowsForSession(bestSession) == 1 &&
            CountBrowserSessionsForSource(bestSession) == 1)
        {
            threshold = 34;
        }

        return bestScore >= threshold ? bestSession : null;
    }

    private static bool CanBecomeMediaCard(ShelvedWindow item)
    {
        return !item.HasLinkedAgentSession &&
               !item.IsAgentLikeSession &&
               !IsTerminalProcess(item.ProcessName);
    }

    private int CountShelvedBrowserWindowsForSession(MediaSessionSnapshot session)
    {
        return _items.Count(item =>
            IsBrowserProcess(item.ProcessName) &&
            DoesSourceLookLikeProcess(session, item.ProcessName));
    }

    private int CountBrowserSessionsForSource(MediaSessionSnapshot session)
    {
        return _latestMediaSessions.Count(candidate =>
            IsSameMediaSource(candidate, session) &&
            (DoesSourceLookLikeProcess(candidate, "chrome") ||
             DoesSourceLookLikeProcess(candidate, "msedge") ||
             DoesSourceLookLikeProcess(candidate, "firefox") ||
             DoesSourceLookLikeProcess(candidate, "brave") ||
             DoesSourceLookLikeProcess(candidate, "opera")));
    }

    private static bool IsUsableMediaSession(MediaSessionSnapshot session)
    {
        return !session.IsStopped &&
               (!string.IsNullOrWhiteSpace(session.Title) ||
                session.IsPlaying ||
                session.IsPaused ||
                session.Duration > TimeSpan.FromSeconds(1));
    }

    private static int ScoreMediaSessionMatch(ShelvedWindow item, MediaSessionSnapshot session)
    {
        var score = 0;
        var processToken = NormalizeToken(item.ProcessName);
        var titleToken = NormalizeToken(item.Title);
        var sourceToken = NormalizeToken($"{session.SourceAppUserModelId} {session.SourceDisplayName}");
        var mediaTitleToken = NormalizeToken(session.Title);
        var artistToken = NormalizeToken(session.Artist);

        if (!string.IsNullOrWhiteSpace(processToken) &&
            (sourceToken.Contains(processToken, StringComparison.Ordinal) ||
             processToken.Contains(sourceToken, StringComparison.Ordinal) ||
             DoesSourceLookLikeProcess(session, item.ProcessName)))
        {
            score += 34;
        }

        if (!string.IsNullOrWhiteSpace(mediaTitleToken) &&
            titleToken.Contains(mediaTitleToken, StringComparison.Ordinal))
        {
            score += IsBrowserProcess(item.ProcessName) ? 52 : 36;
        }
        else if (!string.IsNullOrWhiteSpace(mediaTitleToken) &&
                 mediaTitleToken.Contains(titleToken, StringComparison.Ordinal) &&
                 titleToken.Length >= 12)
        {
            score += 28;
        }

        if (!string.IsNullOrWhiteSpace(artistToken) &&
            titleToken.Contains(artistToken, StringComparison.Ordinal))
        {
            score += 12;
        }

        if (item.IsMediaCard && item.MediaSessionId == session.SessionId)
        {
            score += 16;
        }

        if (session.IsCurrentSession)
        {
            score += 8;
        }

        if (IsBrowserProcess(item.ProcessName) &&
            ContainsKnownMediaSite(item.Title, session.Title))
        {
            score += 14;
        }

        if (IsLikelyTransientBrowserAd(item, session))
        {
            score -= 42;
        }

        return score;
    }

    private static bool DoesSourceLookLikeProcess(MediaSessionSnapshot session, string processName)
    {
        var source = NormalizeToken($"{session.SourceAppUserModelId} {session.SourceDisplayName}");
        var process = NormalizeToken(processName);
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(process))
        {
            return false;
        }

        return source.Contains(process, StringComparison.Ordinal) ||
               process.Contains(source, StringComparison.Ordinal) ||
               (process == "msedge" && source.Contains("edge", StringComparison.Ordinal)) ||
               (process == "chrome" && source.Contains("chrome", StringComparison.Ordinal)) ||
               (process == "brave" && source.Contains("brave", StringComparison.Ordinal)) ||
               (process == "spotify" && source.Contains("spotify", StringComparison.Ordinal)) ||
               (process == "vlc" && source.Contains("vlc", StringComparison.Ordinal));
    }

    private static bool IsSameMediaSource(MediaSessionSnapshot first, MediaSessionSnapshot second)
    {
        var firstSource = NormalizeToken($"{first.SourceAppUserModelId} {first.SourceDisplayName}");
        var secondSource = NormalizeToken($"{second.SourceAppUserModelId} {second.SourceDisplayName}");
        return firstSource == secondSource;
    }

    private static bool ContainsKnownMediaSite(string windowTitle, string mediaTitle)
    {
        var text = $"{windowTitle} {mediaTitle}";
        return text.Contains("YouTube", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Netflix", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Twitch", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Vimeo", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("SoundCloud", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyMediaStatus(ShelvedWindow item, MediaSessionSnapshot session)
    {
        var previousPolicy = item.SourceWindowPolicy;
        var wasMediaCard = item.IsMediaCard;
        var kind = session.IsPlaying
            ? ShelfBadgeKind.Playing
            : session.IsPaused
                ? ShelfBadgeKind.Paused
                : ShelfBadgeKind.Changed;
        var hasReliableProgress = HasReliableMediaProgress(item, session);
        var progressText = hasReliableProgress ? FormatProgressText(session) : string.Empty;
        var sourceTitle = ResolveMediaSourceTitle(item, session);
        var mediaDetail = FormatMediaDetail(session, sourceTitle);

        item.SetMediaStatus(
            session.SessionId,
            sourceTitle,
            kind,
            progressText,
            mediaDetail,
            session.Progress,
            hasReliableProgress,
            session.CanTogglePlayPause);
        HideThumbnailPreview(item);

        item.SetSourceWindowPolicy(SourceWindowPolicyRules.Classify(item.ProcessName, item.IsMediaCard));
        if (item.SourceWindowPolicy != previousPolicy)
        {
            ApplySourceWindowPolicyTransition(item, previousPolicy);
        }

        if (!wasMediaCard && item.SourceWindowPolicy == previousPolicy)
        {
            RequestMediaThumbnailRecovery(item);
        }
    }

    private void ClearMediaStatus(ShelvedWindow item)
    {
        if (!item.IsMediaCard)
        {
            return;
        }

        var previousPolicy = item.SourceWindowPolicy;
        item.ClearMediaStatus();
        item.SetSourceWindowPolicy(SourceWindowPolicyRules.Classify(item.ProcessName, item.IsMediaCard));

        if (!SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy))
        {
            item.ClearStatusOnlyPreview();
        }

        if (item.SourceWindowPolicy != previousPolicy)
        {
            ApplySourceWindowPolicyTransition(item, previousPolicy);
        }
    }

    private void ApplySourceWindowPolicyTransition(
        ShelvedWindow item,
        SourceWindowPolicy previousPolicy)
    {
        if (!item.IsSourceAlive || !NativeMethods.IsWindow(item.SourceHwnd))
        {
            return;
        }

        item.ParkedBounds = ParkSourceWindow(
            item,
            allowLivePreviewMoveToOriginal: SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy));

        if (SourceWindowPolicyRules.RequiresSourceSizePreservation(item.SourceWindowPolicy) ||
            SourceWindowPolicyRules.RequiresSourceSizePreservation(previousPolicy))
        {
            RequestMediaThumbnailRecovery(item);
        }
    }

    private static bool HasReliableMediaProgress(ShelvedWindow item, MediaSessionSnapshot session)
    {
        return session.Duration > TimeSpan.FromSeconds(1) &&
               !IsLikelyTransientBrowserAd(item, session);
    }

    private static string ResolveMediaSourceTitle(ShelvedWindow item, MediaSessionSnapshot session)
    {
        var title = item.Title;
        if (title.Contains("YouTube", StringComparison.OrdinalIgnoreCase))
        {
            return "YouTube";
        }

        if (title.Contains("Netflix", StringComparison.OrdinalIgnoreCase))
        {
            return "Netflix";
        }

        if (title.Contains("Twitch", StringComparison.OrdinalIgnoreCase))
        {
            return "Twitch";
        }

        if (title.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
        {
            return "Spotify";
        }

        return IsBrowserProcess(item.ProcessName)
            ? session.SourceDisplayName
            : FormatProcessDisplayName(item.ProcessName, session.SourceDisplayName);
    }

    private static string FormatProcessDisplayName(string processName, string fallback)
    {
        if (processName.Contains("spotify", StringComparison.OrdinalIgnoreCase))
        {
            return "Spotify";
        }

        if (processName.Contains("vlc", StringComparison.OrdinalIgnoreCase))
        {
            return "VLC";
        }

        if (processName.Contains("msedge", StringComparison.OrdinalIgnoreCase))
        {
            return "Edge";
        }

        if (processName.Contains("chrome", StringComparison.OrdinalIgnoreCase))
        {
            return "Chrome";
        }

        return string.IsNullOrWhiteSpace(fallback) ? processName : fallback;
    }

    private static string FormatMediaDetail(MediaSessionSnapshot session, string sourceTitle)
    {
        if (string.IsNullOrWhiteSpace(session.Title))
        {
            return string.Empty;
        }

        if (sourceTitle.Contains("Spotify", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(session.Artist))
        {
            return $"{session.Title} - {session.Artist}";
        }

        return string.IsNullOrWhiteSpace(session.Artist)
            ? session.Title
            : $"{session.Artist} - {session.Title}";
    }

    private static string FormatProgressText(MediaSessionSnapshot session)
    {
        if (session.Duration <= TimeSpan.FromSeconds(1))
        {
            return string.Empty;
        }

        return $"{FormatDuration(session.Position)} / {FormatDuration(session.Duration)}";
    }

    private static string FormatDuration(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }

        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{(int)value.TotalMinutes}:{value.Seconds:00}";
    }

    private static bool IsLikelyTransientBrowserAd(ShelvedWindow item, MediaSessionSnapshot session)
    {
        if (!IsBrowserProcess(item.ProcessName))
        {
            return false;
        }

        if (!ContainsKnownMediaSite(item.Title, session.Title))
        {
            return false;
        }

        if (LooksLikeAdText(session.Title) || LooksLikeAdText(session.Artist))
        {
            return true;
        }

        if (session.Duration <= TimeSpan.Zero || session.Duration > TimeSpan.FromSeconds(90))
        {
            return false;
        }

        return !HasMediaTitleMatch(item.Title, session.Title);
    }

    private static bool HasMediaTitleMatch(string windowTitle, string mediaTitle)
    {
        var windowToken = NormalizeToken(windowTitle);
        var mediaToken = NormalizeToken(mediaTitle);

        return !string.IsNullOrWhiteSpace(mediaToken) &&
               mediaToken.Length >= 8 &&
               (windowToken.Contains(mediaToken, StringComparison.Ordinal) ||
                mediaToken.Contains(windowToken, StringComparison.Ordinal));
    }

    private static bool LooksLikeAdText(string text)
    {
        return text.Contains("advertisement", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("sponsored", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("ad", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ProbeInitialWindowContentAsync(ShelvedWindow item)
    {
        var sourceHwnd = item.SourceHwnd;
        if (sourceHwnd == IntPtr.Zero || _isRestoringAll)
        {
            return;
        }

        WindowContentSnapshot? snapshot;
        try
        {
            snapshot = await Task.Run(() => WindowContentProbe.TryCapture(sourceHwnd));
        }
        catch
        {
            return;
        }

        if (snapshot is null || _isRestoringAll)
        {
            return;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            if (_isRestoringAll || !_items.Contains(item))
            {
                return;
            }

            var text = snapshot.Text;
            item.IsAgentLikeSession |= LooksLikeAgentSession(item.ProcessName, item.Title, text);
            if (string.IsNullOrWhiteSpace(item.SuspectedAgent))
            {
                item.SuspectedAgent = InferSuspectedAgent(item.ProcessName, item.Title, item.ExePath, text);
            }

            if (string.IsNullOrWhiteSpace(item.PossibleCwd))
            {
                item.PossibleCwd = InferPossibleCwd(item.Title, text);
            }

            if (!item.HasContentSnapshot)
            {
                item.HasContentSnapshot = true;
                item.LastContentHash = snapshot.Hash;
            }

            _agentSessions.TryAutoLinkCard(item);
        });
    }

    private void ObserveWindowContent(ShelvedWindow item, DateTime now)
    {
        if (item.IsMediaCard || item.HasLinkedAgentSession || _inFlightContentProbes.Contains(item))
        {
            return;
        }

        if (!ShouldProbeWindowContent(item.ProcessName, item.Title, item.IsAgentLikeSession))
        {
            return;
        }

        if (now - item.LastStateProbeUtc < GetContentProbeInterval(item))
        {
            return;
        }

        item.LastStateProbeUtc = now;
        _inFlightContentProbes.Add(item);
        var sourceHwnd = item.SourceHwnd;
        _ = ObserveWindowContentAsync(item, sourceHwnd);
    }

    private async Task ObserveWindowContentAsync(ShelvedWindow item, IntPtr sourceHwnd)
    {
        WindowContentSnapshot? snapshot = null;
        try
        {
            if (!_isRestoringAll && sourceHwnd != IntPtr.Zero)
            {
                snapshot = await Task.Run(() => WindowContentProbe.TryCapture(sourceHwnd));
            }
        }
        catch
        {
        }

        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                _inFlightContentProbes.Remove(item);
                if (_isRestoringAll || !_items.Contains(item))
                {
                    return;
                }

                ApplyWindowContentSnapshot(item, snapshot, DateTime.UtcNow);
            });
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ApplyWindowContentSnapshot(ShelvedWindow item, WindowContentSnapshot? snapshot, DateTime now)
    {
        if (snapshot is null)
        {
            item.ConsecutiveUnchangedContentProbeCount = Math.Min(
                item.ConsecutiveUnchangedContentProbeCount + 1,
                32);
            return;
        }

        var text = snapshot.Text;
        item.IsAgentLikeSession |= LooksLikeAgentSession(item.ProcessName, item.Title, text);

        var looksBusy = LooksBusy(text);
        if (looksBusy)
        {
            item.ClearAgentSignalAcknowledgement();
            item.ConsecutiveUnchangedContentProbeCount = 0;
            item.HasObservedBusySignal = true;
            item.HasDetectedChange = true;
            item.HasReportedStable = false;
            item.LastObservedChangeUtc = now;
        }

        if (!item.HasContentSnapshot)
        {
            item.HasContentSnapshot = true;
            item.LastContentHash = snapshot.Hash;
            item.ConsecutiveUnchangedContentProbeCount = 0;

            return;
        }

        if (snapshot.Hash != item.LastContentHash)
        {
            item.LastContentHash = snapshot.Hash;
            item.ConsecutiveUnchangedContentProbeCount = 0;
            var contentBadge = GetContentChangeBadge(item, text);
            if (item.IsAgentLikeSession && contentBadge is ShelfBadgeKind.None)
            {
                return;
            }

            item.LastObservedChangeUtc = now;
            item.HasDetectedChange = true;
            item.HasReportedStable = false;
            if (item.IsAgentLikeSession)
            {
                item.ClearAgentSignalAcknowledgement();
            }

            if (contentBadge is not ShelfBadgeKind.None)
            {
                SetBadgeAndAlert(item, contentBadge);
            }

            return;
        }

        item.ConsecutiveUnchangedContentProbeCount = Math.Min(
            item.ConsecutiveUnchangedContentProbeCount + 1,
            32);

        var doneDelay = item.IsAgentLikeSession ? AgentStableDoneDelay : StableDoneDelay;
        if (!item.HasDetectedChange ||
            item.HasReportedStable ||
            now - item.LastObservedChangeUtc < doneDelay)
        {
            return;
        }

        var stableBadge = GetStableContentBadge(item, text);
        if (stableBadge is ShelfBadgeKind.None)
        {
            return;
        }

        item.HasReportedStable = true;
        SetBadgeAndAlert(item, stableBadge);
    }

    private static TimeSpan GetContentProbeInterval(ShelvedWindow item)
    {
        if (item.HasObservedBusySignal || item.BadgeKind is ShelfBadgeKind.Running or
            ShelfBadgeKind.EditingFiles or
            ShelfBadgeKind.RunningCommand or
            ShelfBadgeKind.WaitingForApproval)
        {
            return ContentProbeInterval;
        }

        if (!item.HasContentSnapshot)
        {
            return ContentProbeInterval;
        }

        var seconds = Math.Min(
            MaxIdleContentProbeInterval.TotalSeconds,
            Math.Pow(2, Math.Min(item.ConsecutiveUnchangedContentProbeCount, 5)));
        return TimeSpan.FromSeconds(seconds);
    }

    private void SetBadgeAndAlert(
        ShelvedWindow item,
        ShelfBadgeKind badgeKind,
        bool force = false,
        string detail = "")
    {
        if (item.BadgeKind == badgeKind && string.IsNullOrWhiteSpace(detail))
        {
            return;
        }

        if (item.IsAcknowledgedAgentSignal(badgeKind, detail))
        {
            return;
        }

        if (item.BadgeKind != badgeKind && !force && !ShouldReplaceBadge(item.BadgeKind, badgeKind))
        {
            return;
        }

        item.SetBadge(badgeKind, detail);
        AttentionRequested?.Invoke(this, item);
    }

    private static ShelfBadgeKind GetTitleChangeBadge(ShelvedWindow item)
    {
        if (item.IsAgentLikeSession || LooksLikeAgentSession(item.ProcessName, item.Title))
        {
            return GetAgentTextBadge(item.Title);
        }

        return GetSmartTextBadge(item.ProcessName, item.Title);
    }

    private static ShelfBadgeKind GetContentChangeBadge(ShelvedWindow item, string text)
    {
        var recentText = Tail(text, 1800);

        if (item.IsAgentLikeSession || LooksLikeAgentSession(item.ProcessName, item.Title, text))
        {
            return GetAgentTextBadge(recentText);
        }

        return GetSmartTextBadge(item.ProcessName, recentText);
    }

    private static ShelfBadgeKind GetStableContentBadge(ShelvedWindow item, string text)
    {
        var recentText = Tail(text, 1800);
        var isAgent = item.IsAgentLikeSession || LooksLikeAgentSession(item.ProcessName, item.Title, text);

        if (isAgent)
        {
            if (LooksLikeApproval(recentText))
            {
                return ShelfBadgeKind.WaitingForApproval;
            }

            if (LooksExplicitAgentStopFailure(recentText))
            {
                return ShelfBadgeKind.Failed;
            }

            return !LooksBusy(text) && (LooksDone(text) || (item.HasObservedBusySignal && LooksPromptReady(text)))
                ? ShelfBadgeKind.DoneNeedsReview
                : ShelfBadgeKind.None;
        }

        if (LooksError(recentText))
        {
            return ShelfBadgeKind.Error;
        }

        if (LooksUploadComplete(recentText))
        {
            return ShelfBadgeKind.UploadComplete;
        }

        if (LooksResponseFinished(recentText))
        {
            return ShelfBadgeKind.ResponseFinished;
        }

        return LooksDone(recentText) ? ShelfBadgeKind.Done : ShelfBadgeKind.None;
    }

    private static ShelfBadgeKind GetBridgeBadge(ShelfBridgeEvent bridgeEvent, ShelvedWindow? target = null)
    {
        var isAgentEvent = IsAgentBridgeEvent(bridgeEvent) ||
                           target?.IsAgentLikeSession == true ||
                           (target is not null && LooksLikeAgentSession(target.ProcessName, target.Title));
        var explicitStatus = MapStatusToken(bridgeEvent.Status);
        if (explicitStatus is not ShelfBadgeKind.None)
        {
            if (!isAgentEvent)
            {
                return explicitStatus;
            }

            return explicitStatus switch
            {
                ShelfBadgeKind.Done => ShelfBadgeKind.DoneNeedsReview,
                ShelfBadgeKind.Failed or ShelfBadgeKind.Error when IsAgentFinalEvent(bridgeEvent.EventName) => ShelfBadgeKind.Failed,
                ShelfBadgeKind.Failed or ShelfBadgeKind.Error => ShelfBadgeKind.Running,
                _ => explicitStatus
            };
        }

        var eventName = NormalizeToken(bridgeEvent.EventName);
        var tool = NormalizeToken(bridgeEvent.Tool);
        var text = $"{bridgeEvent.EventName} {bridgeEvent.Tool} {bridgeEvent.Message} {bridgeEvent.Details}";

        if (isAgentEvent)
        {
            if (eventName.Contains("permissionrequest", StringComparison.Ordinal) || LooksLikeApproval(text))
            {
                return ShelfBadgeKind.WaitingForApproval;
            }

            if (eventName.Contains("stopfailure", StringComparison.Ordinal) ||
                (eventName == "stop" && bridgeEvent.Success == false))
            {
                return ShelfBadgeKind.Failed;
            }

            if (eventName == "stop")
            {
                return ShelfBadgeKind.DoneNeedsReview;
            }

            if (eventName.Contains("agentturncomplete", StringComparison.Ordinal))
            {
                return ShelfBadgeKind.DoneNeedsReview;
            }

            if (eventName.Contains("pretooluse", StringComparison.Ordinal))
            {
                if (IsFileEditingTool(tool, text))
                {
                    return ShelfBadgeKind.EditingFiles;
                }

                if (IsCommandTool(tool, text))
                {
                    return ShelfBadgeKind.RunningCommand;
                }

                return ShelfBadgeKind.Running;
            }

            if (eventName.Contains("userpromptsubmit", StringComparison.Ordinal) ||
                eventName.Contains("posttooluse", StringComparison.Ordinal))
            {
                return ShelfBadgeKind.Running;
            }

            if (eventName.Contains("notification", StringComparison.Ordinal))
            {
                return LooksLikeApproval(text) ? ShelfBadgeKind.WaitingForApproval : ShelfBadgeKind.NeedsAttention;
            }
        }

        var smartEventStatus = MapStatusToken(bridgeEvent.EventName);
        if (smartEventStatus is not ShelfBadgeKind.None)
        {
            return smartEventStatus;
        }

        if (LooksError(text))
        {
            return ShelfBadgeKind.Error;
        }

        if (LooksLikeNeedsInput(text))
        {
            return ShelfBadgeKind.NeedsInput;
        }

        if (LooksUploadComplete(text))
        {
            return ShelfBadgeKind.UploadComplete;
        }

        if (LooksPlaying(text))
        {
            return ShelfBadgeKind.Playing;
        }

        if (LooksPaused(text))
        {
            return ShelfBadgeKind.Paused;
        }

        if (LooksLoading(text))
        {
            return ShelfBadgeKind.Loading;
        }

        return LooksResponseFinished(text)
            ? ShelfBadgeKind.ResponseFinished
            : LooksDone(text)
                ? ShelfBadgeKind.Done
                : ShelfBadgeKind.Changed;
    }

    private static ShelfBadgeKind GetAgentTextBadge(string text)
    {
        if (LooksLikeApproval(text))
        {
            return ShelfBadgeKind.WaitingForApproval;
        }

        if (LooksPromptReady(text))
        {
            return ShelfBadgeKind.None;
        }

        if (LooksAgentEditing(text))
        {
            return ShelfBadgeKind.EditingFiles;
        }

        if (LooksAgentRunningCommand(text))
        {
            return ShelfBadgeKind.RunningCommand;
        }

        if (LooksBusy(text))
        {
            return ShelfBadgeKind.Running;
        }

        return ShelfBadgeKind.None;
    }

    private static ShelfBadgeKind GetSmartTextBadge(string processName, string text)
    {
        if (IsTerminalProcess(processName) && LooksPromptReady(text))
        {
            return ShelfBadgeKind.Changed;
        }

        if (LooksError(text))
        {
            return ShelfBadgeKind.Error;
        }

        if (LooksLikeNeedsInput(text))
        {
            return ShelfBadgeKind.NeedsInput;
        }

        if (LooksUploadComplete(text))
        {
            return ShelfBadgeKind.UploadComplete;
        }

        if (LooksPlaying(text))
        {
            return ShelfBadgeKind.Playing;
        }

        if (LooksPaused(text))
        {
            return ShelfBadgeKind.Paused;
        }

        if (LooksLoading(text))
        {
            return ShelfBadgeKind.Loading;
        }

        if (LooksResponseFinished(text))
        {
            return ShelfBadgeKind.ResponseFinished;
        }

        if (LooksDone(text))
        {
            return ShelfBadgeKind.Done;
        }

        return IsBrowserProcess(processName)
            ? ShelfBadgeKind.Updated
            : ShelfBadgeKind.Changed;
    }

    private static ShelfBadgeKind MapStatusToken(string status)
    {
        return NormalizeToken(status) switch
        {
            "loading" or "pageloading" => ShelfBadgeKind.Loading,
            "updated" or "pageloaded" or "loaded" or "complete" => ShelfBadgeKind.Updated,
            "changed" => ShelfBadgeKind.Changed,
            "done" or "finished" => ShelfBadgeKind.Done,
            "responsefinished" => ShelfBadgeKind.ResponseFinished,
            "doneneedsreview" or "readyforreview" => ShelfBadgeKind.DoneNeedsReview,
            "needsreview" => ShelfBadgeKind.NeedsReview,
            "running" or "working" => ShelfBadgeKind.Running,
            "editingfiles" or "editing" => ShelfBadgeKind.EditingFiles,
            "runningcommand" or "commandrunning" => ShelfBadgeKind.RunningCommand,
            "waitingforapproval" or "permissionrequest" => ShelfBadgeKind.WaitingForApproval,
            "needsinput" or "inputrequired" => ShelfBadgeKind.NeedsInput,
            "playing" => ShelfBadgeKind.Playing,
            "paused" => ShelfBadgeKind.Paused,
            "uploadcomplete" => ShelfBadgeKind.UploadComplete,
            "failed" or "failure" => ShelfBadgeKind.Failed,
            "error" => ShelfBadgeKind.Error,
            _ => ShelfBadgeKind.None
        };
    }

    private static bool ShouldReplaceBadge(ShelfBadgeKind current, ShelfBadgeKind next)
    {
        if (current == ShelfBadgeKind.Closed)
        {
            return false;
        }

        if (next == ShelfBadgeKind.Closed)
        {
            return true;
        }

        if (IsRunningBadge(next) && IsFinalBadge(current))
        {
            return true;
        }

        return GetBadgePriority(next) >= GetBadgePriority(current);
    }

    private static bool ShouldRevealShelfForAgentCompletion(AgentCardUpdate update)
    {
        return update.Badge.Notify &&
               update.Badge.Kind is ShelfBadgeKind.Done or ShelfBadgeKind.DoneNeedsReview or ShelfBadgeKind.Failed &&
               IsRevealableAgentSource(update.Session.Source);
    }

    private static bool IsRevealableAgentSource(string source)
    {
        return source.Contains("codex", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("claude", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetBadgePriority(ShelfBadgeKind badgeKind)
    {
        return badgeKind switch
        {
            ShelfBadgeKind.Closed => 100,
            ShelfBadgeKind.Failed or ShelfBadgeKind.Error => 90,
            ShelfBadgeKind.WaitingForApproval or ShelfBadgeKind.NeedsInput or ShelfBadgeKind.NeedsAttention => 80,
            ShelfBadgeKind.DoneNeedsReview or ShelfBadgeKind.NeedsReview => 70,
            ShelfBadgeKind.Done or ShelfBadgeKind.ResponseFinished or ShelfBadgeKind.UploadComplete => 65,
            ShelfBadgeKind.Running or ShelfBadgeKind.EditingFiles or ShelfBadgeKind.RunningCommand => 55,
            ShelfBadgeKind.Loading or ShelfBadgeKind.Playing or ShelfBadgeKind.Paused => 45,
            ShelfBadgeKind.Changed or ShelfBadgeKind.Updated => 30,
            _ => 0
        };
    }

    private static bool IsRunningBadge(ShelfBadgeKind badgeKind)
    {
        return badgeKind is ShelfBadgeKind.Running or
            ShelfBadgeKind.EditingFiles or
            ShelfBadgeKind.RunningCommand or
            ShelfBadgeKind.Loading;
    }

    private static bool IsFinalBadge(ShelfBadgeKind badgeKind)
    {
        return badgeKind is ShelfBadgeKind.Done or
            ShelfBadgeKind.DoneNeedsReview or
            ShelfBadgeKind.NeedsReview or
            ShelfBadgeKind.ResponseFinished or
            ShelfBadgeKind.UploadComplete or
            ShelfBadgeKind.Failed or
            ShelfBadgeKind.Error;
    }

    private static string BuildBridgeDetail(ShelfBridgeEvent bridgeEvent)
    {
        if (!string.IsNullOrWhiteSpace(bridgeEvent.Details))
        {
            return bridgeEvent.Details;
        }

        if (bridgeEvent.FilesChanged is { } filesChanged)
        {
            return filesChanged == 1 ? "1 file changed" : $"{filesChanged} files changed";
        }

        return bridgeEvent.Message;
    }

    private static bool IsAgentBridgeEvent(ShelfBridgeEvent bridgeEvent)
    {
        var token = NormalizeToken(
            $"{bridgeEvent.Source} {bridgeEvent.EventName} {bridgeEvent.Tool} {bridgeEvent.Message}");

        return token.Contains("codex", StringComparison.Ordinal) ||
               token.Contains("claude", StringComparison.Ordinal) ||
               token.Contains("cursor", StringComparison.Ordinal) ||
               token.Contains("agent", StringComparison.Ordinal) ||
               token.Contains("pretooluse", StringComparison.Ordinal) ||
               token.Contains("posttooluse", StringComparison.Ordinal) ||
               token.Contains("permissionrequest", StringComparison.Ordinal) ||
               token.Contains("userpromptsubmit", StringComparison.Ordinal) ||
               token.Contains("stopfailure", StringComparison.Ordinal);
    }

    private static bool IsAgentFinalEvent(string eventName)
    {
        var normalized = NormalizeToken(eventName);
        return normalized is "stop" or "stopfailure" or "done" or "final";
    }

    private static bool IsFileEditingTool(string normalizedTool, string text)
    {
        return normalizedTool.Contains("applypatch", StringComparison.Ordinal) ||
               normalizedTool.Contains("edit", StringComparison.Ordinal) ||
               normalizedTool.Contains("write", StringComparison.Ordinal) ||
               LooksAgentEditing(text);
    }

    private static bool IsCommandTool(string normalizedTool, string text)
    {
        return normalizedTool.Contains("shell", StringComparison.Ordinal) ||
               normalizedTool.Contains("command", StringComparison.Ordinal) ||
               normalizedTool.Contains("exec", StringComparison.Ordinal) ||
               LooksAgentRunningCommand(text);
    }

    private static string NormalizeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }

    private static bool LooksDone(string title)
    {
        var recent = Tail(title, 2400);
        return recent.Contains("done", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("completed", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("finished", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("success", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("succeeded", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("build succeeded", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("tests passed", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("all tests pass", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("changes made", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("no changes", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("nothing to do", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("task complete", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("100%", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("0:00", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksResponseFinished(string text)
    {
        return text.Contains("response finished", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("finished responding", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("generation complete", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksExplicitAgentStopFailure(string text)
    {
        return text.Contains("stopfailure", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("stop failure", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksError(string text)
    {
        return text.Contains("fatal error", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unhandled exception", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("access violation", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("cannot continue", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("something went wrong", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeNeedsInput(string text)
    {
        return text.Contains("needs input", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("input required", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("sign in", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("choose an option", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("click next", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("waiting for input", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeApproval(string text)
    {
        return text.Contains("approval", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("wants permission", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("allow this", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("confirm", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("proceed?", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksUploadComplete(string text)
    {
        return text.Contains("upload complete", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("uploaded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("sync complete", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksPlaying(string text)
    {
        return text.Contains("playing", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("watching", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksPaused(string text)
    {
        return text.Contains("paused", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLoading(string text)
    {
        return text.Contains("loading", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("please wait", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("uploading", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("installing", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("downloading", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("processing", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksAgentEditing(string text)
    {
        if (LooksPromptReady(text))
        {
            return false;
        }

        return text.Contains("editing files", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("applying patch", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("updated file", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("writing file", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksAgentRunningCommand(string text)
    {
        if (LooksPromptReady(text))
        {
            return false;
        }

        return text.Contains("running command", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("shell command", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("npm ", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("dotnet ", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("cargo ", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("pytest", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("powershell", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksBusy(string text)
    {
        var tail = Tail(text, 1800);
        var recentLines = GetRecentNonEmptyLines(tail, 8);
        var recent = string.Join('\n', recentLines);
        var lastLine = recentLines.LastOrDefault() ?? string.Empty;

        if (LooksPromptReadyLine(lastLine))
        {
            return false;
        }

        return recent.Contains("esc to interrupt", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("ctrl+c to interrupt", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("ctrl-c to interrupt", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("press esc", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("stop generating", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("interrupt", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("applying patch", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("calling tool", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("running command", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("executing", StringComparison.OrdinalIgnoreCase) ||
               recent.Contains("generating", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("thinking", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("working", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("running", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("editing", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("writing", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("reading", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("searching", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("waiting", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksPromptReady(string text)
    {
        foreach (var line in GetRecentNonEmptyLines(text, 5).Reverse())
        {
            if (LooksPromptReadyLine(line))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksPromptReadyLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length is < 1 or > 180)
        {
            return false;
        }

        return trimmed.StartsWith("PS ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("C:\\", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith(">", StringComparison.Ordinal) ||
               trimmed.EndsWith("$", StringComparison.Ordinal) ||
               trimmed.EndsWith(">", StringComparison.Ordinal) ||
               ContainsCodePoint(trimmed, 0x203A) ||
               ContainsCodePoint(trimmed, 0x276F) ||
               ContainsCodePoint(trimmed, 0x279C) ||
               ContainsCodePoint(trimmed, 0x03BB) ||
               ContainsCodePoint(trimmed, 0x258C);
    }

    private static bool LooksLikeAgentSession(string processName, string title, string text = "")
    {
        return ContainsAgentName(processName) ||
               ContainsAgentName(title) ||
               ContainsAgentName(Tail(text, 4000));
    }

    private static string InferSuspectedAgent(string processName, string title, string exePath, string text)
    {
        var token = $"{processName} {title} {exePath} {Tail(text, 4000)}";
        if (token.Contains("codex", StringComparison.OrdinalIgnoreCase))
        {
            return "codex";
        }

        return token.Contains("claude", StringComparison.OrdinalIgnoreCase) ? "claude" : string.Empty;
    }

    private static string InferPossibleCwd(string title, string text)
    {
        foreach (var line in GetRecentNonEmptyLines(text, 16).Reverse())
        {
            var cwd = TryExtractWindowsPath(line);
            if (!string.IsNullOrWhiteSpace(cwd))
            {
                return cwd;
            }
        }

        return TryExtractWindowsPath(title);
    }

    private static string TryExtractWindowsPath(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var match = Regex.Match(
            text,
            @"(?<path>[A-Za-z]:\\[^<>:""|?*\r\n]+)",
            RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return string.Empty;
        }

        var path = match.Groups["path"].Value.Trim();
        path = path.TrimEnd('>', '$', '#', ' ', '\t');
        return Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
    }

    private static string FormatAgentDisplayTitle(string source)
    {
        return source.Contains("claude", StringComparison.OrdinalIgnoreCase)
            ? "Claude Code"
            : source.Contains("codex", StringComparison.OrdinalIgnoreCase)
                ? "Codex"
                : "Coding Agent";
    }

    private static bool ContainsAgentName(string text)
    {
        return text.Contains("codex", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("claude code", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("opencode", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("aider", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("gemini cli", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("qwen code", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTerminalProcess(string processName)
    {
        return processName.Contains("windowsterminal", StringComparison.OrdinalIgnoreCase) ||
               processName.Equals("wt", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("conhost", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("cmd", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("powershell", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("pwsh", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("wezterm", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("alacritty", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("tabby", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("hyper", StringComparison.OrdinalIgnoreCase) ||
               processName.Contains("ghostty", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBlockedShelvingProcess(string processName)
    {
        return false;
    }

    private static bool ShouldProbeWindowContent(
        string processName,
        string title,
        bool isKnownAgentLikeSession = false)
    {
        return isKnownAgentLikeSession ||
               IsTerminalProcess(processName) ||
               LooksLikeAgentSession(processName, title);
    }

    private static bool IsBrowserProcess(string processName)
    {
        return SourceWindowPolicyRules.IsBrowserProcess(processName);
    }

    private static string Tail(string text, int length)
    {
        return text.Length <= length ? text : text[^length..];
    }

    private static string GetLastNonEmptyLine(string text)
    {
        return GetRecentNonEmptyLines(text, 1).LastOrDefault() ?? string.Empty;
    }

    private static IReadOnlyList<string> GetRecentNonEmptyLines(string text, int maxLines)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var result = new List<string>(maxLines);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(lines[i]))
            {
                result.Add(lines[i].Trim());
                if (result.Count >= maxLines)
                {
                    break;
                }
            }
        }

        result.Reverse();
        return result;
    }

    private static bool ContainsCodePoint(string text, int codePoint)
    {
        return text.Contains(char.ConvertFromUtf32(codePoint), StringComparison.Ordinal);
    }

    private static bool IsMeaningfullyVisible(NativeMethods.RECT rect, NativeMethods.RECT virtualScreen)
    {
        var left = Math.Max(rect.Left, virtualScreen.Left);
        var top = Math.Max(rect.Top, virtualScreen.Top);
        var right = Math.Min(rect.Right, virtualScreen.Right);
        var bottom = Math.Min(rect.Bottom, virtualScreen.Bottom);
        return right - left >= 96 && bottom - top >= 96;
    }

    private static void UnregisterThumbnail(ShelvedWindow item)
    {
        if (item.ThumbnailHandle == IntPtr.Zero)
        {
            item.IsThumbnailPreviewOwned = false;
            return;
        }

        NativeMethods.DwmUnregisterThumbnail(item.ThumbnailHandle);
        item.ThumbnailHandle = IntPtr.Zero;
        item.IsThumbnailPreviewOwned = false;
    }

    private void RefreshThumbnailRegistration(ShelvedWindow item, bool unregisterFirst = false)
    {
        if (!item.IsSourceAlive || !NativeMethods.IsWindow(item.SourceHwnd))
        {
            return;
        }

        var oldHandle = item.ThumbnailHandle;
        if (unregisterFirst && oldHandle != IntPtr.Zero)
        {
            NativeMethods.DwmUnregisterThumbnail(oldHandle);
            item.ThumbnailHandle = IntPtr.Zero;
            oldHandle = IntPtr.Zero;
        }

        var registerResult = NativeMethods.DwmRegisterThumbnail(
            item.ThumbnailShelfHwnd,
            item.SourceHwnd,
            out var replacementHandle);
        if (registerResult < 0 || replacementHandle == IntPtr.Zero)
        {
            item.IsSourceAlive = NativeMethods.IsWindow(item.SourceHwnd);
            return;
        }

        item.ThumbnailHandle = replacementHandle;
        item.LastThumbnailDestination = default;
        item.LastDwmUpdateResult = unchecked((int)0x80004005);
        if (oldHandle != IntPtr.Zero)
        {
            NativeMethods.DwmUnregisterThumbnail(oldHandle);
        }
    }
}
