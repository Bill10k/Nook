using System.Reflection;
using System.Security.AccessControl;
using Microsoft.Win32;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiveShelf;

var failures = new List<string>();
var estimator = new MediaTimelineEstimator();
var duration = TimeSpan.FromMinutes(5);
var timelineAnchor = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10);

var firstPlaying = estimator.Resolve(
    "video",
    TimeSpan.FromSeconds(20),
    duration,
    isPlaying: true,
    timelineAnchor,
    canControlPlayback: true);
AssertBetween("playing anchor should interpolate from LastUpdatedTime", firstPlaying, 29, 31);

Thread.Sleep(1100);
var stillPlaying = estimator.Resolve(
    "video",
    TimeSpan.FromSeconds(20),
    duration,
    isPlaying: true,
    timelineAnchor,
    canControlPlayback: true);
AssertTrue("playing timeline should keep advancing past the old 4 second cap", stillPlaying > firstPlaying + TimeSpan.FromMilliseconds(800));

var paused = estimator.Resolve(
    "video",
    TimeSpan.FromSeconds(25),
    duration,
    isPlaying: false,
    DateTimeOffset.UtcNow,
    canControlPlayback: true);
AssertBetween("pause should use reported position", paused, 24.9, 25.1);

Thread.Sleep(1100);
var stillPaused = estimator.Resolve(
    "video",
    TimeSpan.FromSeconds(25),
    duration,
    isPlaying: false,
    DateTimeOffset.UtcNow,
    canControlPlayback: true);
AssertBetween("paused timeline must not drift", stillPaused, 24.9, 25.1);

var resumedImmediately = estimator.Resolve(
    "video",
    TimeSpan.FromSeconds(25),
    duration,
    isPlaying: true,
    DateTimeOffset.UtcNow,
    canControlPlayback: true);
AssertBetween("resume should not jump before confirmation", resumedImmediately, 24.9, 25.2);

Thread.Sleep(1000);
var resumedAfterConfirmation = estimator.Resolve(
    "video",
    TimeSpan.FromSeconds(25),
    duration,
    isPlaying: true,
    DateTimeOffset.UtcNow,
    canControlPlayback: true);
AssertBetween("confirmation tick should re-anchor without jumping", resumedAfterConfirmation, 24.9, 25.2);

Thread.Sleep(1100);
var resumedAdvancing = estimator.Resolve(
    "video",
    TimeSpan.FromSeconds(25),
    duration,
    isPlaying: true,
    DateTimeOffset.UtcNow,
    canControlPlayback: true);
AssertTrue("confirmed resumed timeline should advance", resumedAdvancing > TimeSpan.FromSeconds(25.8));

var seekedBackward = estimator.Resolve(
    "video",
    TimeSpan.FromSeconds(3),
    duration,
    isPlaying: true,
    DateTimeOffset.UtcNow,
    canControlPlayback: true);
AssertBetween("backward seek should reset old interpolation anchor", seekedBackward, 2.9, 3.2);

AssertEqual(
    "chrome should use browser source policy",
    SourceWindowPolicy.Browser,
    SourceWindowPolicyRules.Classify("chrome", isMediaCard: false));
AssertEqual(
    "media status should override browser policy",
    SourceWindowPolicy.Media,
    SourceWindowPolicyRules.Classify("chrome", isMediaCard: true));
AssertEqual(
    "terminal should use normal source policy",
    SourceWindowPolicy.Normal,
    SourceWindowPolicyRules.Classify("WindowsTerminal", isMediaCard: false));
AssertEqual(
    "known media player should use media source policy before session matching",
    SourceWindowPolicy.Media,
    SourceWindowPolicyRules.Classify("vlc", isMediaCard: false));
AssertTrue(
    "media cards must park their source windows offscreen",
    !SourceWindowPolicyRules.RequiresSourceSizePreservation(SourceWindowPolicy.Media));

var liveParkFlags = SourceWindowPolicyRules.GetLivePreviewParkFlags();
AssertTrue(
    "live preview parking must preserve source width and height",
    (liveParkFlags & NativeMethods.SWP_NOSIZE) != 0);
AssertTrue(
    "live preview parking must move browser source windows offscreen",
    (liveParkFlags & NativeMethods.SWP_NOMOVE) == 0);

var liveMoveToOriginalFlags = SourceWindowPolicyRules.GetLivePreviewMoveToOriginalFlags();
AssertTrue(
    "live preview policy transition must preserve source width and height",
    (liveMoveToOriginalFlags & NativeMethods.SWP_NOSIZE) != 0);
AssertTrue(
    "live preview policy transition may move back to the requested rect",
    (liveMoveToOriginalFlags & NativeMethods.SWP_NOMOVE) == 0);

var host = new NativeMethods.RECT(0, 0, 200, 200);
var wideSource = new NativeMethods.SIZE { Width = 1920, Height = 1080 };
var contained = DwmThumbnailLayout.ComputeContainDestination(host, wideSource);
AssertEqual("contain-fit should use full host width", 200, contained.Width);
AssertIntBetween("contain-fit should preserve wide aspect ratio", contained.Height, 112, 114);
AssertIntBetween("contain-fit should center vertically", contained.Top, 43, 44);

var shortHost = new NativeMethods.RECT(0, 0, 240, 120);
var tallSource = new NativeMethods.SIZE { Width = 900, Height = 1600 };
var tallContained = DwmThumbnailLayout.ComputeContainDestination(shortHost, tallSource);
AssertEqual("contain-fit should use full host height for tall sources", 120, tallContained.Height);
AssertIntBetween("contain-fit should shrink tall source width", tallContained.Width, 67, 68);
AssertIntBetween("contain-fit should center tall source horizontally", tallContained.Left, 86, 87);

var originalBrowserRect = new NativeMethods.RECT(10, 20, 1610, 920);
var tinySource = new NativeMethods.SIZE { Width = 320, Height = 180 };
AssertTrue(
    "tiny top-left source size should be treated as a broken live preview",
    DwmThumbnailLayout.IsSeverelyWrongSourceSize(tinySource, originalBrowserRect));

var leftMonitor = new DisplayMonitor(
    new IntPtr(1),
    @"\\.\DISPLAY1",
    new NativeMethods.RECT(0, 0, 1920, 1080),
    new NativeMethods.RECT(0, 0, 1920, 1040),
    true,
    96,
    96,
    "display-1");
var rightMonitor = new DisplayMonitor(
    new IntPtr(2),
    @"\\.\DISPLAY2",
    new NativeMethods.RECT(1920, 0, 3840, 1080),
    new NativeMethods.RECT(1920, 0, 3840, 1040),
    false,
    144,
    144,
    "display-2");
var monitors = new[] { leftMonitor, rightMonitor };
AssertEqual(
    "window mostly on left monitor should use left shelf",
    leftMonitor.Handle,
    MonitorGeometry.FindBestMonitor(new NativeMethods.RECT(100, 100, 1500, 900), monitors)!.Value.Handle);
AssertEqual(
    "window mostly on right monitor should use right shelf",
    rightMonitor.Handle,
    MonitorGeometry.FindBestMonitor(new NativeMethods.RECT(2100, 100, 3600, 900), monitors)!.Value.Handle);
AssertEqual(
    "spanning window should use monitor with largest visible area",
    rightMonitor.Handle,
    MonitorGeometry.FindBestMonitor(new NativeMethods.RECT(1600, 100, 3400, 900), monitors)!.Value.Handle);
AssertEqual(
    "offscreen window should fall back to primary monitor",
    leftMonitor.Handle,
    MonitorGeometry.FindBestMonitor(new NativeMethods.RECT(5000, 100, 5600, 900), monitors)!.Value.Handle);
AssertEqual(
    "hidden shelves should park beyond the virtual desktop, not the source monitor",
    3858,
    MonitorGeometry.GetHiddenShelfLeft(new NativeMethods.RECT(0, 0, 3840, 1080), 18));

var clippedPlacement = DwmThumbnailLayout.ComputeVisiblePlacement(
    new NativeMethods.RECT(0, 0, 200, 200),
    new NativeMethods.RECT(0, 80, 200, 200),
    wideSource);
AssertTrue(
    "visible placement should remain available when a preview is clipped by scrolling",
    clippedPlacement is not null);
AssertEqual(
    "visible placement should crop the destination instead of stretching into the clipped frame",
    76,
    clippedPlacement!.Value.Destination.Height);
AssertIntBetween(
    "visible placement should crop the source from the top by the same visible ratio",
    clippedPlacement.Value.Source.Top,
    346,
    348);
AssertEqual(
    "visible placement should keep the full source width for a full-width scroll clip",
    wideSource.Width,
    clippedPlacement.Value.Source.Width);

var sourceOnlyCard = CreateShelvedCard(
    "stack - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 1101,
    possibleCwd: @"C:\LiveShelfTest\stack");
var sourceOnlyRegistry = new AgentSessionRegistry(() => [sourceOnlyCard]);
var sourceOnlyUpdates = new List<AgentCardUpdate>();
var sourceOnlyPrompts = new List<AgentLinkAmbiguousEventArgs>();
sourceOnlyRegistry.CardUpdateRequested += (_, update) => sourceOnlyUpdates.Add(update);
sourceOnlyRegistry.AmbiguousLinkDetected += (_, prompt) => sourceOnlyPrompts.Add(prompt);
sourceOnlyRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-source-only",
    EventName = "UserPromptSubmit"
});
AssertEqual(
    "source-only Codex evidence should not auto-update a card",
    0,
    sourceOnlyUpdates.Count);
AssertEqual(
    "source-only Codex evidence should ask for a one-time link",
    1,
    sourceOnlyPrompts.Count);
sourceOnlyRegistry.LinkSessionToCard(sourceOnlyPrompts[0].Session, sourceOnlyCard);
sourceOnlyRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-source-only",
    EventName = "PreToolUse",
    ToolName = "shell_command"
});
AssertEqual(
    "user-selected Codex session link should keep receiving updates without process ancestry",
    2,
    sourceOnlyUpdates.Count);

sourceOnlyRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "different-session",
    EventName = "PreToolUse",
    ToolName = "shell_command"
});
AssertEqual(
    "different Codex session must not update an already-linked card",
    2,
    sourceOnlyUpdates.Count);

var lateCards = new List<ShelvedWindow>();
var lateSourceOnlyRegistry = new AgentSessionRegistry(() => lateCards);
var lateSourceOnlyUpdates = new List<AgentCardUpdate>();
lateSourceOnlyRegistry.CardUpdateRequested += (_, update) => lateSourceOnlyUpdates.Add(update);
lateSourceOnlyRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-before-card",
    EventName = "UserPromptSubmit"
});
var lateSourceOnlyCard = CreateShelvedCard(
    "late - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 1201,
    possibleCwd: @"C:\LiveShelfTest\late");
lateCards.Add(lateSourceOnlyCard);
lateSourceOnlyRegistry.TryAutoLinkCard(lateSourceOnlyCard);
AssertEqual(
    "source-only prior Codex session should not auto-link a later shelved card",
    0,
    lateSourceOnlyUpdates.Count);
AssertTrue(
    "source-only prior Codex session should leave the later card unlinked",
    !lateSourceOnlyCard.HasLinkedAgentSession);

var cwdMatchCard = CreateShelvedCard(
    "stack - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 2201,
    possibleCwd: @"C:\LiveShelfTest\stack");
var otherCodexCard = CreateShelvedCard(
    "other - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 2202,
    possibleCwd: @"C:\LiveShelfTest\other");
var cwdRegistry = new AgentSessionRegistry(() => [cwdMatchCard, otherCodexCard]);
var cwdUpdates = new List<AgentCardUpdate>();
cwdRegistry.CardUpdateRequested += (_, update) => cwdUpdates.Add(update);
cwdRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-cwd",
    EventName = "UserPromptSubmit",
    Cwd = @"C:\LiveShelfTest\stack"
});
AssertEqual(
    "cwd-only Codex evidence should not auto-link because cwd is only an attach hint",
    0,
    cwdUpdates.Count);
AssertTrue(
    "cwd-only Codex evidence should leave both same-source cards unlinked",
    !cwdMatchCard.HasLinkedAgentSession && !otherCodexCard.HasLinkedAgentSession);

var titleCwdMatchCard = CreateShelvedCard(
    "CCC",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 2251,
    possibleCwd: string.Empty);
var titleCwdRegistry = new AgentSessionRegistry(() => [titleCwdMatchCard]);
var titleCwdUpdates = new List<AgentCardUpdate>();
titleCwdRegistry.CardUpdateRequested += (_, update) => titleCwdUpdates.Add(update);
titleCwdRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-title-cwd",
    EventName = "UserPromptSubmit",
    Cwd = @"C:\LiveShelfTest\CCC"
});
AssertEqual(
    "title cwd evidence should not auto-link because terminal titles are only attach hints",
    0,
    titleCwdUpdates.Count);

var processMatchCard = CreateShelvedCard(
    "process - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 3301,
    possibleCwd: string.Empty);
var processRegistry = new AgentSessionRegistry(() => [processMatchCard]);
var processUpdates = new List<AgentCardUpdate>();
processRegistry.CardUpdateRequested += (_, update) => processUpdates.Add(update);
processRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-process",
    EventName = "UserPromptSubmit",
    ParentProcessIds = [3301]
});
AssertEqual(
    "process ancestry alone should not auto-link below the conservative attach threshold",
    0,
    processUpdates.Count);

var foregroundMatchCard = CreateShelvedCard(
    "foreground - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 4401,
    possibleCwd: string.Empty);
var foregroundRegistry = new AgentSessionRegistry(() => [foregroundMatchCard]);
var foregroundUpdates = new List<AgentCardUpdate>();
foregroundRegistry.CardUpdateRequested += (_, update) => foregroundUpdates.Add(update);
foregroundRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-foreground",
    EventName = "UserPromptSubmit",
    ForegroundProcessId = 4401
});
AssertEqual(
    "foreground process evidence should auto-link the matching shelved card",
    foregroundMatchCard.Id,
    foregroundUpdates.Single().Card.Id);

var linkedDoneCard = CreateShelvedCard(
    "linked done - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 4451,
    possibleCwd: string.Empty);
linkedDoneCard.LinkedAgentKey = "codex:linked-done";
linkedDoneCard.SetHookedAgentStatus(ShelfBadgeKind.Done, "Done");
linkedDoneCard.MarkAttentionSeen();
AssertEqual(
    "zooming or peeking a linked agent completion should clear the done badge",
    ShelfBadgeKind.None,
    linkedDoneCard.BadgeKind);

var tokenCardA = CreateShelvedCard(
    "token A - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5101,
    possibleCwd: @"C:\repo");
tokenCardA.LiveShelfAgentToken = "token-A";
var tokenCardB = CreateShelvedCard(
    "token B - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5102,
    possibleCwd: @"C:\repo");
tokenCardB.LiveShelfAgentToken = "token-B";
var tokenRegistry = new AgentSessionRegistry(() => [tokenCardA, tokenCardB]);
var tokenUpdates = new List<AgentCardUpdate>();
tokenRegistry.CardUpdateRequested += (_, update) => tokenUpdates.Add(update);
tokenRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-token-A",
    LiveShelfAgentToken = "token-A",
    EventName = "UserPromptSubmit",
    Cwd = @"C:\repo"
});
tokenRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "session-token-B",
    LiveShelfAgentToken = "token-B",
    EventName = "UserPromptSubmit",
    Cwd = @"C:\repo"
});
AssertEqual(
    "guaranteed token routing should update exactly one card per token event",
    2,
    tokenUpdates.Count);
AssertEqual("token A event should update only card A", tokenCardA.Id, tokenUpdates[0].Card.Id);
AssertEqual("token B event should update only card B", tokenCardB.Id, tokenUpdates[1].Card.Id);
AssertEqual("token A card should link to the token session key", "codex:session-token-A", tokenCardA.LinkedAgentKey);
AssertEqual("token B card should link to the token session key", "codex:session-token-B", tokenCardB.LinkedAgentKey);

var sameCwdTokenCardA = CreateShelvedCard(
    "same cwd token A",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5201,
    possibleCwd: @"C:\same");
sameCwdTokenCardA.LiveShelfAgentToken = "same-token-A";
var sameCwdTokenCardB = CreateShelvedCard(
    "same cwd token B",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5202,
    possibleCwd: @"C:\same");
sameCwdTokenCardB.LiveShelfAgentToken = "same-token-B";
var sameCwdTokenRegistry = new AgentSessionRegistry(() => [sameCwdTokenCardA, sameCwdTokenCardB]);
var sameCwdTokenUpdates = new List<AgentCardUpdate>();
sameCwdTokenRegistry.CardUpdateRequested += (_, update) => sameCwdTokenUpdates.Add(update);
sameCwdTokenRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "same-session-A",
    LiveShelfAgentToken = "same-token-A",
    EventName = "UserPromptSubmit",
    Cwd = @"C:\same"
});
sameCwdTokenRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "same-session-B",
    LiveShelfAgentToken = "same-token-B",
    EventName = "UserPromptSubmit",
    Cwd = @"C:\same"
});
AssertEqual("same cwd token event A should update card A", sameCwdTokenCardA.Id, sameCwdTokenUpdates[0].Card.Id);
AssertEqual("same cwd token event B should update card B", sameCwdTokenCardB.Id, sameCwdTokenUpdates[1].Card.Id);

var sameCwdNoTokenCardA = CreateShelvedCard(
    "same cwd no token A",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5301,
    possibleCwd: @"C:\ambiguous");
var sameCwdNoTokenCardB = CreateShelvedCard(
    "same cwd no token B",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5302,
    possibleCwd: @"C:\ambiguous");
var sameCwdNoTokenRegistry = new AgentSessionRegistry(() => [sameCwdNoTokenCardA, sameCwdNoTokenCardB]);
var sameCwdNoTokenUpdates = new List<AgentCardUpdate>();
sameCwdNoTokenRegistry.CardUpdateRequested += (_, update) => sameCwdNoTokenUpdates.Add(update);
sameCwdNoTokenRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "same-cwd-no-token",
    EventName = "UserPromptSubmit",
    Cwd = @"C:\ambiguous"
});
AssertEqual(
    "same cwd without tokens should not update any card because attach mode is ambiguous",
    0,
    sameCwdNoTokenUpdates.Count);

var linkedCardA = CreateShelvedCard(
    "linked A",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5401,
    possibleCwd: string.Empty);
linkedCardA.LinkedAgentKey = "codex:A";
var linkedCardB = CreateShelvedCard(
    "linked B",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5402,
    possibleCwd: string.Empty);
linkedCardB.LinkedAgentKey = "codex:B";
var linkedRegistry = new AgentSessionRegistry(() => [linkedCardA, linkedCardB]);
var linkedUpdates = new List<AgentCardUpdate>();
linkedRegistry.CardUpdateRequested += (_, update) => linkedUpdates.Add(update);
linkedRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "A",
    EventName = "PreToolUse",
    ToolName = "shell_command"
});
AssertEqual("existing linked key should route to card A only", 1, linkedUpdates.Count);
AssertEqual("existing linked key should not broadcast to card B", linkedCardA.Id, linkedUpdates.Single().Card.Id);

var oldActiveCard = CreateShelvedCard(
    "old active - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5451,
    possibleCwd: string.Empty);
oldActiveCard.LinkedAgentKey = "codex:old-active";
var oldActiveRegistry = new AgentSessionRegistry(() => [oldActiveCard]);
var oldActiveUpdates = new List<AgentCardUpdate>();
oldActiveRegistry.CardUpdateRequested += (_, update) => oldActiveUpdates.Add(update);
oldActiveRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "old-active",
    EventName = "PreToolUse",
    ToolName = "shell_command",
    Timestamp = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds()
});
AssertEqual(
    "old active linked sessions should not be converted to stalled failures",
    ShelfBadgeKind.RunningCommand,
    oldActiveUpdates.Single().Badge.Kind);

var stalledCard = CreateShelvedCard(
    "stalled - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5461,
    possibleCwd: string.Empty);
stalledCard.LinkedAgentKey = "codex:stalled";
var stalledRegistry = new AgentSessionRegistry(() => [stalledCard]);
var stalledUpdates = new List<AgentCardUpdate>();
stalledRegistry.CardUpdateRequested += (_, update) => stalledUpdates.Add(update);
stalledRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "stalled",
    EventName = "PreToolUse",
    ToolName = "shell_command"
});
var stalledSessionField = typeof(AgentSessionRegistry)
    .GetField("_sessionsByKey", BindingFlags.NonPublic | BindingFlags.Instance);
var stalledSessions = (System.Collections.IDictionary)stalledSessionField!.GetValue(stalledRegistry)!;
foreach (AgentSession session in stalledSessions.Values)
{
    session.LastEventReceivedAtUtc = DateTime.UtcNow.AddMinutes(-3);
}
stalledRegistry.SweepStaleSessions();
AssertEqual(
    "linked sessions that go silent for >2 min must flip to Stalled",
    ShelfBadgeKind.Failed,
    stalledUpdates[^1].Badge.Kind);
AssertEqual(
    "stalled badge label should read 'Stalled' so users distinguish kill from explicit failure",
    "Stalled",
    stalledUpdates[^1].Badge.Label);

var pendingTokenCards = new List<ShelvedWindow>();
var pendingTokenRegistry = new AgentSessionRegistry(() => pendingTokenCards);
var pendingTokenUpdates = new List<AgentCardUpdate>();
pendingTokenRegistry.CardUpdateRequested += (_, update) => pendingTokenUpdates.Add(update);
pendingTokenRegistry.ApplyEvent(new AgentEvent
{
    Source = "codex",
    SessionId = "liveshelf-pending-pending-token",
    LiveShelfAgentToken = "pending-token",
    EventName = "LiveShelfTrackedAgentStart",
    LaunchCwd = @"C:\pending",
    LiveShelfParentProcessId = 5501
});
AssertEqual("pending token event without a card should not update unrelated cards", 0, pendingTokenUpdates.Count);
var pendingTokenCard = CreateShelvedCard(
    "pending - Codex",
    "WindowsTerminal",
    "codex",
    sourceProcessId: 5501,
    possibleCwd: @"C:\pending");
pendingTokenCards.Add(pendingTokenCard);
pendingTokenRegistry.TryAutoLinkCard(pendingTokenCard);
AssertEqual("later shelved matching terminal should link to the pending token session", "pending-token", pendingTokenCard.LiveShelfAgentToken);
AssertEqual("pending token claim should update exactly the matching card", 1, pendingTokenUpdates.Count);
AssertEqual("pending token claim should not broadcast", pendingTokenCard.Id, pendingTokenUpdates.Single().Card.Id);

var installerType = typeof(AgentHookInstaller);
var ensureCodexHooksFeature = installerType.GetMethod(
    "EnsureCodexHooksFeature",
    BindingFlags.NonPublic | BindingFlags.Static);
var configPath = Path.Combine(AppContext.BaseDirectory, $"codex-config-{Guid.NewGuid():N}.toml");
File.WriteAllText(
    configPath,
    string.Join(
        Environment.NewLine,
        [
            "[features]",
            "codex_hooks = true",
            "prevent_idle_sleep = true",
            "",
            "[hooks.state]",
            "example = true",
            ""
        ]));
ensureCodexHooksFeature?.Invoke(null, [configPath]);
var migratedCodexConfig = File.ReadAllText(configPath);
AssertTrue(
    "codex hook installer must migrate to the current hooks feature flag",
    migratedCodexConfig.Contains("hooks = true", StringComparison.Ordinal));
AssertTrue(
    "codex hook installer must remove the deprecated codex_hooks feature flag",
    !migratedCodexConfig.Contains("codex_hooks", StringComparison.OrdinalIgnoreCase));
AssertTrue(
    "codex hook installer must preserve unrelated feature flags",
    migratedCodexConfig.Contains("prevent_idle_sleep = true", StringComparison.Ordinal));
AssertTrue(
    "codex hook installer must preserve following toml sections",
    migratedCodexConfig.Contains("[hooks.state]", StringComparison.Ordinal));

var ensureCodexConfig = installerType.GetMethod(
    "EnsureCodexConfig",
    BindingFlags.NonPublic | BindingFlags.Static);
var notifyConfigPath = Path.Combine(AppContext.BaseDirectory, $"codex-notify-config-{Guid.NewGuid():N}.toml");
File.WriteAllText(notifyConfigPath, "[features]" + Environment.NewLine + "prevent_idle_sleep = true" + Environment.NewLine);
ensureCodexConfig?.Invoke(null, [notifyConfigPath, @"C:\Users\Example\AppData\Local\LiveShelf\liveshelf-bridge.exe"]);
var notifyCodexConfig = File.ReadAllText(notifyConfigPath);
AssertTrue(
    "codex installer should register notify fallback through the bridge",
    notifyCodexConfig.Contains("notify = [\"C:\\\\Users\\\\Example\\\\AppData\\\\Local\\\\LiveShelf\\\\liveshelf-bridge.exe\", \"--source\", \"codex\"]", StringComparison.Ordinal));
AssertTrue(
    "codex installer should enable TUI notifications for notify fallback",
    notifyCodexConfig.Contains("notification_condition = \"always\"", StringComparison.Ordinal));

var isCodexTrackingInstalled = installerType.GetMethod(
    "IsCodexTrackingInstalled",
    BindingFlags.NonPublic | BindingFlags.Static);
var installedHooksPath = Path.Combine(AppContext.BaseDirectory, $"codex-hooks-{Guid.NewGuid():N}.json");
File.WriteAllText(
    installedHooksPath,
    """
    {"hooks":{"Stop":[{"hooks":[{"command":"liveshelf-bridge.exe --source codex"}]}]}}
    """);
AssertTrue(
    "codex tracking status should detect an installed notify fallback",
    isCodexTrackingInstalled?.Invoke(null, [notifyConfigPath, installedHooksPath]) is true);

var buildCodexShimCommand = installerType.GetMethod(
    "BuildCodexShimCommand",
    BindingFlags.NonPublic | BindingFlags.Static);
var shimCommand = buildCodexShimCommand?.Invoke(null, [@"C:\Users\Example\AppData\Local\LiveShelf\liveshelf-codex-hook.cmd"]) as string;
AssertTrue(
    "codex shim command must use cmd call quoting for paths with spaces",
    shimCommand == "cmd.exe /d /c call \"C:\\Users\\Example\\AppData\\Local\\LiveShelf\\liveshelf-codex-hook.cmd\"");

var buildCodexHooks = installerType.GetMethod(
    "BuildCodexHooks",
    BindingFlags.NonPublic | BindingFlags.Static);
var codexHooks = buildCodexHooks?.Invoke(null, ["cmd.exe /d /c call \"shim.cmd\""]) as JsonObject;
var hooksRoot = codexHooks?["hooks"] as JsonObject;
AssertTrue(
    "codex hooks should include SessionStart",
    hooksRoot?["SessionStart"] is JsonArray);
AssertTrue(
    "codex hooks should include PostToolUse",
    hooksRoot?["PostToolUse"] is JsonArray);
AssertTrue(
    "codex hooks should include StopFailure",
    hooksRoot?["StopFailure"] is JsonArray);
AssertTrue(
    "codex PostToolUse matcher should cover all Codex tool names",
    hooksRoot?["PostToolUse"]?[0]?["matcher"]?.GetValue<string>() == ".*");
AssertTrue(
    "codex hooks should call the non-failing command shim",
    hooksRoot?["PostToolUse"]?[0]?["hooks"]?[0]?["command"]?.GetValue<string>().Contains("shim.cmd", StringComparison.OrdinalIgnoreCase) == true);

var boundedRegistry = new AgentSessionRegistry(() => []);
for (var i = 0; i < 160; i++)
{
    boundedRegistry.ApplyEvent(new AgentEvent
    {
        Source = "codex",
        SessionId = "bounded",
        EventName = "PreToolUse",
        ToolName = "apply_patch",
        ToolUseId = $"tool-{i}",
        FilePath = $@"C:\LiveShelfTest\file-{i}.cs",
        ProcessId = 7000 + i,
        ParentProcessIds = [8000 + i]
    });
}

var boundedSession = boundedRegistry.Sessions.Single();
AssertTrue(
    "agent changed-file labels should stay bounded",
    boundedSession.ChangedFilesSinceTurnStart.Count <= 128);
AssertEqual(
    "agent changed-file estimate should preserve total count beyond label cap",
    160,
    boundedSession.ChangedFileCountEstimate);
AssertTrue(
    "agent active tool ids should stay bounded",
    boundedSession.ActiveToolUseIds.Count <= 64);
AssertTrue(
    "agent related process ids should stay bounded",
    boundedSession.RelatedProcessIds.Count <= 128);

using (var oversizedService = new AgentEventService())
{
    var receivedOversizedPayload = false;
    oversizedService.EventReceived += (_, _) => receivedOversizedPayload = true;
    var publishPayload = typeof(AgentEventService).GetMethod(
        "PublishPayload",
        BindingFlags.NonPublic | BindingFlags.Instance);
    var oversizedPayload = JsonSerializer.Serialize(new
    {
        source = "codex",
        sessionId = "oversized",
        eventName = "SessionStart",
        lastAssistantMessage = new string('x', AgentEventService.MaxPayloadChars)
    });
    publishPayload?.Invoke(oversizedService, [oversizedPayload]);
    AssertTrue(
        "oversized queued agent payloads should be skipped before deserialization",
        !receivedOversizedPayload);
}

// Run badge state tests
Console.WriteLine("\n=== Badge State Tests ===");
TestBadgeStates();

// Run hover preview state machine & layout tests
Console.WriteLine("\n=== Hover Preview State Machine & Layout Tests ===");
TestHoverPreviewStateMachineAndLayout();

// Run multi-monitor parking geometry tests
Console.WriteLine("\n=== Multi-Monitor Parking Geometry Tests ===");
TestMultiMonitorParkingGeometry();

// Run application icon identity & cache tests
Console.WriteLine("\n=== Application Icon Identity & Cache Tests ===");
TestIconExtractionAndCaching();

// Run shelving safety & UIPI integrity tests
Console.WriteLine("\n=== Shelving Safety, Integrity & Rollback Tests ===");
TestShelvingSafetyAndIntegrity();

// Run temporary window Peek state tests
Console.WriteLine("\n=== Window Peek State Tests ===");
TestWindowPeekRules();
TestSameDpiParkingRect();
TestSettingsPersistence();
TestThemeApplication();
TestRaiseWithoutActivating();
TestDockAnchors();
TestOfficialApplicationIconAssets();
TestStartupRegistration();

if (failures.Count > 0)
{
    foreach (var failure in failures)
    {
        Console.Error.WriteLine(failure);
    }

    return 1;
}

Console.WriteLine("LiveShelf smoke tests passed.");
return 0;

void TestBadgeStates()
{
    // Test Working state -> Running badge
    var workingRegistry = new AgentSessionRegistry(() => []);
    var workingUpdates = new List<AgentCardUpdate>();
    workingRegistry.CardUpdateRequested += (_, update) => workingUpdates.Add(update);
    var workingCard = CreateTestBadgeCard("Working");
    var workingSession = new AgentSession("test", "working-1") { Status = AgentSessionStatus.Working };
    workingRegistry.LinkSessionToCard(workingSession, workingCard);
    workingRegistry.ApplyEvent(new AgentEvent
    {
        Source = "test",
        SessionId = "working-1",
        EventName = "UserPromptSubmit"
    });
    var workingBadge = LastBadge("Working should emit a badge update", workingUpdates);
    AssertEqual("Working -> Running badge", ShelfBadgeKind.Running, workingBadge.Kind);
    AssertEqual("Working badge label", "Working", workingBadge.Label);

    // Test Changed state
    var changedCard = CreateTestBadgeCard("Changed");
    changedCard.SetBadge(ShelfBadgeKind.Changed);
    AssertEqual("Changed badge kind", ShelfBadgeKind.Changed, changedCard.BadgeKind);
    AssertEqual("Changed badge text", "Changed", changedCard.BadgeText);

    // Test Done state with no changes
    var doneRegistry = new AgentSessionRegistry(() => []);
    var doneUpdates = new List<AgentCardUpdate>();
    doneRegistry.CardUpdateRequested += (_, update) => doneUpdates.Add(update);
    var doneCard = CreateTestBadgeCard("Done");
    var doneSession = new AgentSession("test", "done-1") { Status = AgentSessionStatus.Done };
    doneRegistry.LinkSessionToCard(doneSession, doneCard);
    var doneBadge = LastBadge("Done should emit a badge update", doneUpdates);
    AssertEqual("Done -> Done badge", ShelfBadgeKind.Done, doneBadge.Kind);
    AssertEqual("Done badge label", "Done", doneBadge.Label);
    AssertTrue("Done should notify", doneBadge.Notify);

    // Test Done with changes -> DoneNeedsReview
    var doneChangedRegistry = new AgentSessionRegistry(() => []);
    var doneChangedUpdates = new List<AgentCardUpdate>();
    doneChangedRegistry.CardUpdateRequested += (_, update) => doneChangedUpdates.Add(update);
    var doneChangedCard = CreateTestBadgeCard("Done with changes");
    var doneChangedSession = new AgentSession("test", "done-changes-1") { Status = AgentSessionStatus.Done };
    doneChangedSession.ChangedFilesSinceTurnStart.Add("modified.cs");
    doneChangedRegistry.LinkSessionToCard(doneChangedSession, doneChangedCard);
    var doneChangedBadge = LastBadge("Done with changes should emit a badge update", doneChangedUpdates);
    AssertEqual("Done with changes -> DoneNeedsReview", ShelfBadgeKind.DoneNeedsReview, doneChangedBadge.Kind);
    AssertTrue("DoneNeedsReview shows changes count", doneChangedBadge.Label.Contains("changed"));

    // Test Waiting (Needs Input) state
    var waitingRegistry = new AgentSessionRegistry(() => []);
    var waitingUpdates = new List<AgentCardUpdate>();
    waitingRegistry.CardUpdateRequested += (_, update) => waitingUpdates.Add(update);
    var waitingCard = CreateTestBadgeCard("Waiting");
    var waitingSession = new AgentSession("test", "waiting-1") { Status = AgentSessionStatus.Waiting };
    waitingRegistry.LinkSessionToCard(waitingSession, waitingCard);
    var waitingBadge = LastBadge("Waiting should emit a badge update", waitingUpdates);
    AssertEqual("Waiting -> WaitingForApproval badge", ShelfBadgeKind.WaitingForApproval, waitingBadge.Kind);
    AssertTrue("Waiting should notify", waitingBadge.Notify);

    // Test Failed (Error) state
    var failedRegistry = new AgentSessionRegistry(() => []);
    var failedUpdates = new List<AgentCardUpdate>();
    failedRegistry.CardUpdateRequested += (_, update) => failedUpdates.Add(update);
    var failedCard = CreateTestBadgeCard("Failed");
    var failedSession = new AgentSession("test", "failed-1")
    {
        Status = AgentSessionStatus.Failed,
        CurrentTurnId = "turn-1"
    };
    failedRegistry.LinkSessionToCard(failedSession, failedCard);
    var failedBadge = LastBadge("Failed should emit a badge update", failedUpdates);
    AssertEqual("Failed -> Failed badge", ShelfBadgeKind.Failed, failedBadge.Kind);
    AssertEqual("Failed badge label", "Failed", failedBadge.Label);
    AssertTrue("Failed should notify", failedBadge.Notify);

    // Test Editing state
    var editingRegistry = new AgentSessionRegistry(() => []);
    var editingUpdates = new List<AgentCardUpdate>();
    editingRegistry.CardUpdateRequested += (_, update) => editingUpdates.Add(update);
    var editingCard = CreateTestBadgeCard("Editing");
    var editingSession = new AgentSession("test", "editing-1") { Status = AgentSessionStatus.Editing };
    editingRegistry.LinkSessionToCard(editingSession, editingCard);
    var editingBadge = LastBadge("Editing should emit a badge update", editingUpdates);
    AssertEqual("Editing -> EditingFiles badge", ShelfBadgeKind.EditingFiles, editingBadge.Kind);
    AssertEqual("Editing label", "Editing files", editingBadge.Label);

    // Test RunningCommand state
    var cmdRegistry = new AgentSessionRegistry(() => []);
    var cmdUpdates = new List<AgentCardUpdate>();
    cmdRegistry.CardUpdateRequested += (_, update) => cmdUpdates.Add(update);
    var cmdCard = CreateTestBadgeCard("Running command");
    var cmdSession = new AgentSession("test", "cmd-1") { Status = AgentSessionStatus.RunningCommand };
    cmdRegistry.LinkSessionToCard(cmdSession, cmdCard);
    var cmdBadge = LastBadge("RunningCommand should emit a badge update", cmdUpdates);
    AssertEqual("RunningCommand -> RunningCommand badge", ShelfBadgeKind.RunningCommand, cmdBadge.Kind);
    AssertEqual("RunningCommand label", "Running command", cmdBadge.Label);

    Console.WriteLine("All badge state tests passed.");
}

AgentBadge LastBadge(string name, List<AgentCardUpdate> updates)
{
    AssertTrue(name, updates.Count > 0);
    return updates.Count == 0
        ? new AgentBadge(ShelfBadgeKind.None, string.Empty, string.Empty, Notify: false)
        : updates[^1].Badge;
}

ShelvedWindow CreateTestBadgeCard(string title)
{
    var placement = NativeMethods.WINDOWPLACEMENT.Create();
    var rect = new NativeMethods.RECT(0, 0, 900, 600);
    var card = new ShelvedWindow(
        IntPtr.Zero,
        IntPtr.Zero,
        placement,
        title,
        "test-process",
        0,
        rect,
        SourceWindowPolicy.Normal);
    card.IsAgentLikeSession = true;
    return card;
}

void TestWindowPeekRules()
{
    PeekPhase Step(PeekPhase phase, PeekEvent e, out bool reveal, out bool park) =>
        WindowPeekRules.Next(phase, e, out reveal, out park);

    // Enter reveals once; re-entering must never reveal a second time.
    var p = Step(PeekPhase.Shelved, PeekEvent.PointerEnter, out var reveal, out var park);
    AssertTrue("peek: enter on shelved reveals", p == PeekPhase.PeekVisible && reveal && !park);
    p = Step(p, PeekEvent.PointerEnter, out reveal, out park);
    AssertTrue("peek: second enter does not reveal twice", p == PeekPhase.PeekVisible && !reveal && !park);

    // Leave schedules dismissal; timer elapse parks.
    p = Step(p, PeekEvent.PointerLeave, out reveal, out park);
    AssertTrue("peek: leave schedules dismissal without parking", p == PeekPhase.PeekDismissPending && !park);
    p = Step(p, PeekEvent.PointerLeave, out reveal, out park);
    AssertTrue("peek: repeated leave stays pending", p == PeekPhase.PeekDismissPending && !park);
    p = Step(p, PeekEvent.DismissElapsed, out reveal, out park);
    AssertTrue("peek: elapsed dismissal parks", p == PeekPhase.Shelved && park);

    // Returning before the delay cancels the hide without a second reveal.
    p = Step(PeekPhase.Shelved, PeekEvent.PointerEnter, out _, out _);
    p = Step(p, PeekEvent.PointerLeave, out _, out _);
    p = Step(p, PeekEvent.PointerEnter, out reveal, out park);
    AssertTrue("peek: re-enter cancels pending hide", p == PeekPhase.PeekVisible && !reveal && !park);

    // A stale timer tick while visible must not park the window.
    p = Step(PeekPhase.PeekVisible, PeekEvent.DismissElapsed, out reveal, out park);
    AssertTrue("peek: stale elapsed does not park a visible peek", p == PeekPhase.PeekVisible && !park);

    // Force end (preview closed / other card) parks only when something is revealed.
    p = Step(PeekPhase.PeekVisible, PeekEvent.ForceEnd, out reveal, out park);
    AssertTrue("peek: force end parks revealed window", p == PeekPhase.Shelved && park);
    p = Step(PeekPhase.Shelved, PeekEvent.ForceEnd, out reveal, out park);
    AssertTrue("peek: force end on shelved is a no-op", p == PeekPhase.Shelved && !park && !reveal);
    p = Step(PeekPhase.Shelved, PeekEvent.PointerLeave, out reveal, out park);
    AssertTrue("peek: leave on shelved is a no-op", p == PeekPhase.Shelved && !park && !reveal);
}

void TestSameDpiParkingRect()
{
    // Mirrors the real rig: primary 1920x1080 (125% DPI) and a second 96 DPI monitor to its right.
    var primary = new DisplayMonitor(new IntPtr(1), @"\\.\DISPLAY1", new NativeMethods.RECT(0, 0, 1920, 1080), new NativeMethods.RECT(0, 0, 1920, 1080), true, 120, 120, "p");
    var second = new DisplayMonitor(new IntPtr(2), @"\\.\DISPLAY2", new NativeMethods.RECT(2400, 0, 4100, 960), new NativeMethods.RECT(2400, 0, 4100, 960), false, 96, 96, "s");
    var monitors = new[] { primary, second };
    var vscreen = new NativeMethods.RECT(0, 0, 4100, 1080);
    var window = new NativeMethods.RECT(-9, -9, 1929, 1089);

    var onPrimary = MonitorGeometry.GetSameDpiParkingRect(window, primary.Bounds, vscreen, monitors);
    AssertTrue("same-dpi park: primary window gets a rect", onPrimary.HasValue);
    if (onPrimary is { } p1)
    {
        AssertTrue("same-dpi park: primary window parks left of the desktop (not beside the 96 DPI monitor)", p1.Right <= 0);
        AssertTrue("same-dpi park: no monitor overlap", !MonitorGeometry.HasVisibleMonitorOverlap(p1, monitors));
        AssertEqual("same-dpi park: size preserved", window.Width, p1.Width);
    }

    var onSecond = MonitorGeometry.GetSameDpiParkingRect(new NativeMethods.RECT(2400, 0, 4100, 960), second.Bounds, vscreen, monitors);
    AssertTrue("same-dpi park: second-monitor window gets a rect", onSecond.HasValue);
    if (onSecond is { } p2)
    {
        AssertTrue("same-dpi park: second-monitor window parks above or right of the desktop, never beside the 125% monitor", p2.Bottom <= 0 || p2.Left >= 4100);
        AssertTrue("same-dpi park: second-monitor rect has no overlap", !MonitorGeometry.HasVisibleMonitorOverlap(p2, monitors));
    }

    var single = MonitorGeometry.GetSameDpiParkingRect(window, primary.Bounds, new NativeMethods.RECT(0, 0, 1920, 1080), new[] { primary });
    AssertTrue("same-dpi park: single monitor always has a rect", single.HasValue && !MonitorGeometry.HasVisibleMonitorOverlap(single.Value, new[] { primary }));

    var unknownHome = MonitorGeometry.GetSameDpiParkingRect(window, new NativeMethods.RECT(9000, 9000, 9100, 9100), vscreen, monitors);
    AssertTrue("same-dpi park: unknown home monitor falls back (null)", !unknownHome.HasValue);
}

void AssertTrue(string name, bool condition)
{
    if (!condition)
    {
        failures.Add(name);
    }
}

void AssertEqual<T>(string name, T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        failures.Add($"{name}: expected {expected}, got {actual}");
    }
}

void AssertIntBetween(string name, int actual, int min, int max)
{
    if (actual < min || actual > max)
    {
        failures.Add($"{name}: expected {min}-{max}, got {actual}");
    }
}

void AssertBetween(string name, TimeSpan actual, double minSeconds, double maxSeconds)
{
    var seconds = actual.TotalSeconds;
    if (seconds < minSeconds || seconds > maxSeconds)
    {
        failures.Add($"{name}: expected {minSeconds:0.0}-{maxSeconds:0.0}s, got {seconds:0.000}s");
    }
}

ShelvedWindow CreateShelvedCard(
    string title,
    string processName,
    string suspectedAgent,
    int sourceProcessId,
    string possibleCwd)
{
    var placement = NativeMethods.WINDOWPLACEMENT.Create();
    var rect = new NativeMethods.RECT(0, 0, 900, 600);
    var card = new ShelvedWindow(
        IntPtr.Zero,
        IntPtr.Zero,
        placement,
        title,
        processName,
        sourceProcessId,
        rect,
        SourceWindowPolicy.Normal);
    card.SuspectedAgent = suspectedAgent;
    card.PossibleCwd = possibleCwd;
    card.IsAgentLikeSession = true;
    return card;
}

void TestHoverPreviewStateMachineAndLayout()
{
    var showRunning = false;
    var hideRunning = false;
    var showStarts = 0;
    var hideStarts = 0;
    var sm = new HoverPreviewStateMachine(
        startShowTimer: () => { showRunning = true; showStarts++; },
        stopShowTimer: () => showRunning = false,
        startHideTimer: () => { hideRunning = true; hideStarts++; },
        stopHideTimer: () => hideRunning = false);

    var appA = CreateShelvedCard("Doc A - Code", "Code.exe", string.Empty, 101, string.Empty);
    var appB = CreateShelvedCard("Browser B", "msedge", string.Empty, 102, string.Empty);
    var appC = CreateShelvedCard("notepad", "notepad", string.Empty, 103, string.Empty);

    // Metadata deduplication & title display
    AssertEqual("PreviewAppName trims .exe", "Code", appA.PreviewAppName);
    AssertEqual("PreviewWindowTitle shows distinct title", "Doc A - Code", appA.PreviewWindowTitle);
    AssertEqual("Same title/app hides duplicate title line", System.Windows.Visibility.Collapsed, appC.PreviewWindowTitleVisibility);

    // 1. Enter starts delay (State B: HoverPending)
    AssertEqual("Initial state is Idle", HoverPreviewState.Idle, sm.State);
    sm.OnIconEnter(appA);
    AssertEqual("Icon enter moves to HoverPending", HoverPreviewState.HoverPending, sm.State);
    AssertTrue("Show timer starts on enter", showRunning && showStarts == 1);
    AssertTrue("Active preview stays null before 1s", sm.ActiveItem is null);

    // 2. Leave before 1s cancels immediately (State B -> Idle)
    sm.OnIconLeave(appA, pointerInActivePreview: false);
    AssertEqual("Early leave returns to Idle", HoverPreviewState.Idle, sm.State);
    AssertTrue("Show timer stops on early leave", !showRunning && sm.PendingItem is null);
    AssertTrue("Show tick after early leave does not open preview", sm.OnShowTimerTick(_ => true) is null);

    // 3. Rapid hover A -> B -> C before 1s activates only C
    sm.OnIconEnter(appA);
    sm.OnIconEnter(appB);
    sm.OnIconEnter(appC);
    var activated = sm.OnShowTimerTick(_ => true);
    AssertTrue("Rapid switch activates latest item C", ReferenceEquals(activated, appC));
    AssertEqual("State becomes PreviewVisible", HoverPreviewState.PreviewVisible, sm.State);

    // 4. Moving from icon into preview keeps it visible
    sm.OnIconLeave(appC, pointerInActivePreview: false);
    AssertEqual("Leaving icon enters DismissalPending", HoverPreviewState.DismissalPending, sm.State);
    AssertTrue("Hide timer starts on icon leave", hideRunning && hideStarts == 1);
    sm.OnPreviewEnter();
    AssertEqual("Entering preview cancels dismissal", HoverPreviewState.PreviewVisible, sm.State);
    AssertTrue("Hide timer stops on preview enter", !hideRunning);

    // 5. Leaving preview starts dismissal delay; expiring dismisses to Idle
    sm.OnPreviewLeave(pointerStillInsideIconOrPreview: false);
    AssertEqual("Leaving preview enters DismissalPending", HoverPreviewState.DismissalPending, sm.State);
    AssertTrue("Hide timer fires and requests dismiss", sm.OnHideTimerTick(_ => false));
    var dismissed = sm.CompleteDismiss();
    AssertTrue("Dismissed item matches C", ReferenceEquals(dismissed, appC));
    AssertEqual("State returns to Idle after dismiss", HoverPreviewState.Idle, sm.State);

    // 6. Moving from active A to B: dismissing A must NOT cancel pending B
    sm.OnIconEnter(appA);
    sm.OnShowTimerTick(_ => true);
    sm.OnIconLeave(appA, pointerInActivePreview: false);
    sm.OnIconEnter(appB);
    AssertTrue("Show timer stays running for B while A dismisses", showRunning && ReferenceEquals(sm.PendingItem, appB));
    AssertTrue("Hide timer expires for A", sm.OnHideTimerTick(_ => false));
    sm.CompleteDismiss();
    AssertEqual("Completing A dismiss preserves HoverPending for B", HoverPreviewState.HoverPending, sm.State);
    AssertTrue("Pending item remains B after A dismissed", showRunning && ReferenceEquals(sm.PendingItem, appB));
    var activatedB = sm.OnShowTimerTick(_ => true);
    AssertTrue("B activates after delay completes", ReferenceEquals(activatedB, appB));

    // 6a. The shown preview stays up while another tile is pending, and still closes if that tile is abandoned
    sm.ResetAll();
    hideRunning = false;
    sm.OnIconEnter(appA);
    sm.OnShowTimerTick(_ => true);
    foreach (var next in new[] { appC, appB })
    {
        sm.OnIconLeave(next == appC ? appA : appC, pointerInActivePreview: false);
        sm.OnIconEnter(next);
        AssertTrue("No dismissal countdown while the next tile is pending", !hideRunning && ReferenceEquals(sm.ActiveItem, appA));
    }

    sm.OnIconLeave(appB, pointerInActivePreview: false);
    AssertTrue("Leaving the pending tile dismisses the old preview", hideRunning && sm.State == HoverPreviewState.DismissalPending);
    sm.OnIconEnter(appB);
    sm.OnShowTimerTick(_ => false);
    AssertTrue("A pending tile that cannot be shown dismisses the old preview", hideRunning);
    sm.OnIconEnter(appC);
    sm.OnItemRemoved(appC);
    AssertTrue("Removing the pending tile dismisses the old preview", hideRunning);
    sm.OnIconEnter(appB);
    sm.OnShowTimerTick(_ => true);

    // 6b. Removing an active item returns active item and falls back to pending or Idle
    sm.OnIconEnter(appC);
    var removedActive = sm.OnItemRemoved(appB);
    AssertTrue("Removing active item returns B", ReferenceEquals(removedActive, appB));
    AssertEqual("After active removal with pending C, state becomes HoverPending", HoverPreviewState.HoverPending, sm.State);
    var removedPending = sm.OnItemRemoved(appC);
    AssertTrue("Removing pending item returns null active", removedPending is null);
    AssertEqual("After removing pending item, state becomes Idle", HoverPreviewState.Idle, sm.State);
    sm.ResetAll();

    // 7. Multi-monitor, DPI scaling, horizontal/vertical positioning & clamping
    var hiDpiMon = new DisplayMonitor(
        new IntPtr(3),
        @"\\.\DISPLAY_HIDPI",
        new NativeMethods.RECT(-1920, 0, 0, 1200),
        new NativeMethods.RECT(-1920, 0, 0, 1140),
        false,
        144,
        144,
        "hi-dpi"); // 150% DPI (-1280..0 x 0..760 DIP)
    var workLeftDip = -1920 * 96.0 / 144.0;
    var workRightDip = 0.0;
    var workTopDip = 0.0;
    var workBottomDip = 1140 * 96.0 / 144.0;

    // Top-edge horizontal dock -> preview flips below dock and stays within work area
    var topDock = new System.Windows.Rect(-700, 4, 180, 64);
    var rBottomFlip = HoverPreviewLayout.ComputePreviewRectDip(
        topDock,
        new System.Windows.Point(-610, 36),
        270,
        190,
        DockOrientation.Horizontal,
        hiDpiMon);
    AssertTrue(
        "Top-edge horizontal dock flips preview below dock without overlap",
        rBottomFlip.Top >= topDock.Bottom &&
        rBottomFlip.Left >= workLeftDip &&
        rBottomFlip.Right <= workRightDip &&
        rBottomFlip.Bottom <= workBottomDip);

    // Bottom-edge horizontal dock -> preview places above dock
    var botDock = new System.Windows.Rect(-100, workBottomDip - 80, 180, 64);
    var rAbove = HoverPreviewLayout.ComputePreviewRectDip(
        botDock,
        new System.Windows.Point(-20, botDock.Top + 32),
        270,
        190,
        DockOrientation.Horizontal,
        hiDpiMon);
    AssertTrue(
        "Bottom-edge dock places preview above dock and clamps inside right edge",
        rAbove.Bottom <= botDock.Top &&
        rAbove.Left >= workLeftDip &&
        rAbove.Right <= workRightDip &&
        rAbove.Top >= workTopDip);

    // Right-edge vertical dock -> preview places left of dock inside monitor work area
    var rightVertDock = new System.Windows.Rect(workRightDip - 72, 200, 64, 240);
    var rVertLeft = HoverPreviewLayout.ComputePreviewRectDip(
        rightVertDock,
        new System.Windows.Point(rightVertDock.Left + 32, 280),
        270,
        190,
        DockOrientation.Vertical,
        hiDpiMon);
    AssertTrue(
        "Right-edge vertical dock places preview left of dock inside work area",
        rVertLeft.Right <= rightVertDock.Left &&
        rVertLeft.Left >= workLeftDip &&
        rVertLeft.Top >= workTopDip &&
        rVertLeft.Bottom <= workBottomDip);

    // Adaptive aspect ratio preserves portrait vs landscape proportions
    var landscapeItem = new ShelvedWindow(
        IntPtr.Zero, IntPtr.Zero, NativeMethods.WINDOWPLACEMENT.Create(), "Wide", "wide", 201,
        new NativeMethods.RECT(0, 0, 1600, 900), SourceWindowPolicy.Normal);
    var portraitItem = new ShelvedWindow(
        IntPtr.Zero, IntPtr.Zero, NativeMethods.WINDOWPLACEMENT.Create(), "Tall", "tall", 202,
        new NativeMethods.RECT(0, 0, 600, 900), SourceWindowPolicy.Normal);
    var (lW, lH) = HoverPreviewLayout.ComputeAdaptiveCardSizeDip(landscapeItem, hiDpiMon);
    var (pW, pH) = HoverPreviewLayout.ComputeAdaptiveCardSizeDip(portraitItem, hiDpiMon);
    AssertTrue("Landscape preview is wider than portrait preview", lW > pW && pH > lH);

    Console.WriteLine("Hover preview state machine and layout tests passed.");
}

void TestMultiMonitorParkingGeometry()
{
    var m1 = new DisplayMonitor(
        new IntPtr(1), @"\\.\DISPLAY1",
        new NativeMethods.RECT(0, 0, 1920, 1080),
        new NativeMethods.RECT(0, 0, 1920, 1040),
        true, 120, 120, "d1");

    // 1. Single monitor
    var singleParked = MonitorGeometry.GetOffscreenParkingRect(
        new NativeMethods.RECT(100, 100, 1100, 800),
        m1.WorkArea,
        m1.Bounds,
        [m1]);
    AssertEqual("Single monitor park overlaps 0", 0L, MonitorGeometry.GetIntersectionArea(singleParked, m1.Bounds));
    AssertTrue("Single monitor park is outside right boundary", singleParked.Left >= 1920 + 96);

    // 2. External monitor directly to the right (different resolution & DPI)
    var extRight = new DisplayMonitor(
        new IntPtr(2), @"\\.\DISPLAY2",
        new NativeMethods.RECT(1920, 0, 4480, 1440),
        new NativeMethods.RECT(1920, 0, 4480, 1390),
        false, 144, 144, "d2-right");
    var rightVScreen = new NativeMethods.RECT(0, 0, 4480, 1440);
    var rightParked = MonitorGeometry.GetOffscreenParkingRect(
        new NativeMethods.RECT(120, 120, 1120, 820),
        m1.WorkArea,
        rightVScreen,
        [m1, extRight]);
    AssertEqual("Two monitors right: zero overlap with DISPLAY1", 0L, MonitorGeometry.GetIntersectionArea(rightParked, m1.Bounds));
    AssertEqual("Two monitors right: zero overlap with external DISPLAY2", 0L, MonitorGeometry.GetIntersectionArea(rightParked, extRight.Bounds));
    AssertEqual("Two monitors right: zero overlap with virtual desktop", 0L, MonitorGeometry.GetIntersectionArea(rightParked, rightVScreen));
    AssertTrue("Two monitors right: parked right of complete virtual desktop", rightParked.Left >= 4480 + 96);

    // 3. Staggered monitors with gap (reproducing 0..1920 + 2400..4100 layout)
    var extGap = new DisplayMonitor(
        new IntPtr(3), @"\\.\DISPLAY2",
        new NativeMethods.RECT(2400, 0, 4100, 960),
        new NativeMethods.RECT(2400, 0, 4100, 910),
        false, 120, 120, "d2-gap");
    var gapVScreen = new NativeMethods.RECT(0, 0, 4100, 1080);
    var gapParked = MonitorGeometry.GetOffscreenParkingRect(
        new NativeMethods.RECT(150, 150, 1150, 850),
        m1.WorkArea,
        gapVScreen,
        [m1, extGap]);
    AssertEqual("Gap layout: zero overlap with DISPLAY1", 0L, MonitorGeometry.GetIntersectionArea(gapParked, m1.Bounds));
    AssertEqual("Gap layout: zero overlap with DISPLAY2", 0L, MonitorGeometry.GetIntersectionArea(gapParked, extGap.Bounds));

    // 4. External monitor to the left + top (negative coordinates & mixed DPI)
    var extLeftTop = new DisplayMonitor(
        new IntPtr(4), @"\\.\DISPLAY3",
        new NativeMethods.RECT(-2560, -1440, 0, 0),
        new NativeMethods.RECT(-2560, -1400, 0, 0),
        false, 144, 144, "d3-lefttop");
    var negVScreen = new NativeMethods.RECT(-2560, -1440, 1920, 1080);
    var leftSourceParked = MonitorGeometry.GetOffscreenParkingRect(
        new NativeMethods.RECT(-2400, -1300, -1400, -500),
        extLeftTop.WorkArea,
        negVScreen,
        [extLeftTop, m1]);
    AssertEqual("Negative layout: zero overlap with external monitor", 0L, MonitorGeometry.GetIntersectionArea(leftSourceParked, extLeftTop.Bounds));
    AssertEqual("Negative layout: zero overlap with primary DISPLAY1", 0L, MonitorGeometry.GetIntersectionArea(leftSourceParked, m1.Bounds));
    AssertEqual("Negative layout: zero overlap with negative virtual desktop", 0L, MonitorGeometry.GetIntersectionArea(leftSourceParked, negVScreen));

    // 5. Fallback when GetVirtualScreenRect reports empty dimensions
    var fallbackParked = MonitorGeometry.GetOffscreenParkingRect(
        new NativeMethods.RECT(50, 50, 850, 650),
        m1.WorkArea,
        new NativeMethods.RECT(0, 0, 0, 0),
        [m1, extRight]);
    AssertEqual("Empty virtualScreen fallback: zero overlap with DISPLAY2", 0L, MonitorGeometry.GetIntersectionArea(fallbackParked, extRight.Bounds));

    Console.WriteLine("Multi-monitor parking geometry tests passed.");
}

void TestIconExtractionAndCaching()
{
    AppIconExtractor.ClearCache();

    // Missing / invalid paths return null cleanly without caching errors
    AssertTrue("Blank exe path returns null", AppIconExtractor.Extract(string.Empty) is null);
    AssertTrue("Missing exe path returns null", AppIconExtractor.Extract(@"C:\NonExistent\NoSuchApp12345.exe") is null);

    // Real system executable extracts frozen high-res icon and caches by file metadata + pixel size
    var notepadExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
    var icon1 = AppIconExtractor.Extract(notepadExe, 64) as System.Windows.Media.Imaging.BitmapSource;
    AssertTrue("Notepad exe icon extracted", icon1 is not null);
    AssertTrue("Extracted icon is frozen for cross-thread WPF binding", icon1?.IsFrozen == true);
    AssertTrue("Extracted icon resolution is >= 48px for 48x48 dock tiles", icon1 is not null && icon1.PixelWidth >= 48 && icon1.PixelHeight >= 48);

    var countAfterFirst = AppIconExtractor.CacheCount;
    var cachedHit = AppIconExtractor.TryGetCached(notepadExe, string.Empty, 64);
    AssertTrue("Subsequent lookup hits icon cache cleanly", ReferenceEquals(icon1, cachedHit));
    AssertEqual("Cache count stays constant on repeat lookup", countAfterFirst, AppIconExtractor.CacheCount);

    // ShelvedWindow property notifications & cached resolution
    var sw = new ShelvedWindow(
        IntPtr.Zero, IntPtr.Zero, NativeMethods.WINDOWPLACEMENT.Create(), "Untitled - Notepad", "notepad", 4242,
        new NativeMethods.RECT(0, 0, 800, 600), SourceWindowPolicy.Normal);
    sw.ExePath = notepadExe;
    sw.IconPixelSize = 64;
    AssertTrue("ShelvedWindow resolves cached exe icon without blocking", ReferenceEquals(icon1, sw.AppIcon));

    var changedProps = new List<string>();
    sw.PropertyChanged += (_, args) =>
    {
        if (!string.IsNullOrEmpty(args.PropertyName))
        {
            changedProps.Add(args.PropertyName);
        }
    };
    sw.SetExtractedIcon(null);
    AssertTrue("SetExtractedIcon raises PropertyChanged(AppIcon)", changedProps.Contains(nameof(ShelvedWindow.AppIcon)));

    AppIconExtractor.ClearCache();
    AssertEqual("ClearCache resets icon cache", 0, AppIconExtractor.CacheCount);
    Console.WriteLine("Application icon identity and cache tests passed.");
}

void TestShelvingSafetyAndIntegrity()
{
    var selfRid = NativeMethods.GetSelfIntegrityRid();
    AssertTrue("Current process integrity RID is resolved (> 0)", selfRid > 0);
    AssertTrue(
        "Current process can manipulate same-integrity window",
        NativeMethods.CanManipulateProcessWindow(Environment.ProcessId, out var resolvedSelf, out var targetRid, out _, out _));
    AssertEqual("Self RID matches target RID for current process", resolvedSelf, targetRid);

    AssertTrue(
        "Invalid PID fails manipulation check cleanly",
        !NativeMethods.CanManipulateProcessWindow(0, out _, out _, out _, out var invalidReason) &&
        !string.IsNullOrWhiteSpace(invalidReason));

    var ex = new Win32InteropException("SetWindowPos failed", NativeMethods.ERROR_ACCESS_DENIED);
    AssertEqual("Win32InteropException captures native error code", NativeMethods.ERROR_ACCESS_DENIED, ex.NativeErrorCode);

    var m1 = new DisplayMonitor(
        new IntPtr(1), @"\\.\DISPLAY1",
        new NativeMethods.RECT(0, 0, 1920, 1080),
        new NativeMethods.RECT(0, 0, 1920, 1040),
        true, 120, 120, "d1");
    AssertTrue(
        "Onscreen window reports visible monitor overlap",
        MonitorGeometry.HasVisibleMonitorOverlap(new NativeMethods.RECT(100, 100, 800, 700), [m1]));
    AssertTrue(
        "Window displaced back onto edge of monitor reports visible monitor overlap",
        MonitorGeometry.HasVisibleMonitorOverlap(new NativeMethods.RECT(1800, 100, 2600, 700), [m1]));
    AssertTrue(
        "Properly parked offscreen window reports zero monitor overlap",
        !MonitorGeometry.HasVisibleMonitorOverlap(new NativeMethods.RECT(2016, 100, 2816, 700), [m1]));

    Console.WriteLine("Shelving safety, integrity, and overlap verification tests passed.");
}

static void Check(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void TestSettingsPersistence()
{
    Console.WriteLine("=== Settings Persistence Tests ===");
    var directory = Path.Combine(Path.GetTempPath(), "nook-settings-test-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(directory, "settings.json");
    try
    {
        Check(NookSettingsStore.Load(path) == new NookSettings(), "Missing file must load defaults.");

        var custom = new NookSettings
        {
            Theme = DockThemeKind.TransparentGlass,
            DockOpacity = 0.7,
            IconSize = 32,
            ShowBorder = false,
            PeekEnabled = false,
            HoverDelayMs = 600
        };
        Check(NookSettingsStore.Save(custom, path), "Save must succeed.");
        Check(NookSettingsStore.Load(path) == custom, "Settings must survive a save/load round trip.");

        File.WriteAllText(path, "{ \"IconSize\": 9000, \"HoverDelayMs\": -5, \"DockOpacity\": 0 }");
        var clamped = NookSettingsStore.Load(path);
        Check(clamped.IconSize == 56 && clamped.HoverDelayMs == 200 && clamped.DockOpacity == 0.4, "Out-of-range values must be clamped.");
        Check(clamped.PeekEnabled && clamped.DismissDelayMs == 250, "Absent values must keep defaults.");

        File.WriteAllText(path, "not json");
        Check(NookSettingsStore.Load(path) == new NookSettings(), "Corrupt file must load defaults.");
        Check((new NookSettings { DockOpacity = double.NaN }).Sanitized().DockOpacity == 1.0, "NaN must fall back to the default.");
    }
    finally
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    Console.WriteLine("Settings persistence tests passed.");
}

static void TestThemeApplication()
{
    Console.WriteLine("=== Theme Application Tests ===");
    var resources = new System.Windows.ResourceDictionary();
    DockTheme.Apply(resources, new NookSettings());
    var obsidian = ((System.Windows.Media.LinearGradientBrush)resources["DockBackgroundBrush"]).GradientStops[0].Color.A;
    Check((double)resources["TileSize"] == 56 && (double)resources["IconImageSize"] == 40, "Default tile metrics.");

    DockTheme.Apply(resources, new NookSettings { Theme = DockThemeKind.TransparentGlass, ShowBorder = false, AccentIntensity = 0, IconSize = 32 });
    var glass = ((System.Windows.Media.LinearGradientBrush)resources["DockBackgroundBrush"]).GradientStops[0].Color.A;
    Check(glass < obsidian, "Glass must be more transparent than obsidian.");
    Check(((System.Windows.Thickness)resources["DockBorderThickness"]).Left == 0, "Hidden border.");
    Check(((System.Windows.Media.SolidColorBrush)resources["IndicatorActiveBrush"]).Color.A == 0, "Zero accent intensity.");
    Check((double)resources["TileSize"] == 48, "Tile follows icon size.");

    DockLayoutGeometry.SetTileMetrics(32, 4);
    var (width, height) = DockLayoutGeometry.ComputeDockSizeDip(2, DockOrientation.Horizontal, 1000, 1000);
    Check(height == 66 && width == 16 + 2 + 4 + 4 + (2 * 48) + 4, "Dock size follows tile metrics.");
    DockLayoutGeometry.SetTileMetrics(40, 8);

    Console.WriteLine("Theme application tests passed.");
}

static void TestDockAnchors()
{
    // Work area 0..1920, a dock flush with the far edge: grows inward, then returns exactly.
    var far = AxisAnchor.Capture(1820, 100, 0, 1920);
    Check(far.Edge == DockEdge.Far && far.Resolve(300, 0, 1920) == 1620, "a far-edge dock grows inward");
    Check(far.Resolve(100, 0, 1920) == 1820, "a far-edge dock returns after shrinking");

    var near = AxisAnchor.Capture(14, 100, 0, 1920);
    Check(near.Edge == DockEdge.Near && near.Resolve(400, 0, 1920) == 14, "a near-edge gap is kept");

    var middle = AxisAnchor.Capture(915, 100, 0, 1920);
    Check(middle.Edge == DockEdge.Center && middle.Resolve(100, 0, 1920) == 915, "capture never moves the dock");
    Check(middle.Resolve(200, 0, 1920) == 865, "a centred dock grows evenly");

    // The same anchor on a monitor whose work area starts at x=2400.
    Check(far.Resolve(100, 2400, 4100) == 4000, "anchors are relative to the monitor");

    var state = new DockSavedState("m", 1, 2, DockOrientation.Vertical, true, far, near);
    var json = System.Text.Json.JsonSerializer.Serialize(state);
    Check(System.Text.Json.JsonSerializer.Deserialize<DockSavedState>(json) == state, "anchors survive a restart");
    var old = System.Text.Json.JsonSerializer.Deserialize<DockSavedState>(
        "{\"MonitorKey\":\"m\",\"LeftPx\":1,\"TopPx\":2,\"Orientation\":0,\"HasCustomPosition\":true}");
    Check(old is { AnchorX: null, AnchorY: null }, "state saved before anchors still loads");
    var scaled = new DisplayMonitor(new IntPtr(2), @"\\.\DISPLAY2", new NativeMethods.RECT(1920, 0, 3280, 768),
        new NativeMethods.RECT(1920, 0, 3280, 768), false, 120, 120, @"\\.\DISPLAY2:1920,0,3280,768:0:120x120");
    var before = @"\\.\DISPLAY2:2400,0,4100,960:0:96x96";
    Check(MonitorGeometry.FindByKey(before, [scaled]) == scaled, "a rescaled monitor is still found");
    Check(MonitorGeometry.FindByKey(@"\\.\DISPLAY9:0,0,1,1:0:96x96", [scaled]) is null, "a missing monitor is not");
    Check(MonitorGeometry.TryGetKeyBounds(before, out var then) &&
          MonitorGeometry.MapBetweenMonitorSpaces(new NativeMethods.RECT(2550, 50, 3550, 750), then, scaled.Bounds)
              is { Left: 2040, Top: 40, Right: 2840, Bottom: 600 }, "a window keeps its place on a rescaled monitor");
    Console.WriteLine("Dock anchor tests passed.");
}
static void TestRaiseWithoutActivating()
{
    Console.WriteLine("=== Peek Z-Order Tests ===");
    Exception? failure = null;
    var thread = new Thread(() =>
    {
        try
        {
            System.Windows.Window Make()
            {
                var window = new System.Windows.Window { Left = -20000, Top = -20000, Width = 200, Height = 100, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                return window;
            }

            static bool IsAbove(IntPtr upper, IntPtr lower)
            {
                for (var h = NativeMethods.GetWindow(upper, 2 /* GW_HWNDNEXT */); h != IntPtr.Zero; h = NativeMethods.GetWindow(h, 2))
                {
                    if (h == lower)
                    {
                        return true;
                    }
                }

                return false;
            }

            static bool IsTopmost(IntPtr h) => (NativeMethods.GetWindowLong(h, -20) & 0x8) != 0;

            var first = Make();
            var second = Make();
            var a = new System.Windows.Interop.WindowInteropHelper(first).Handle;
            var b = new System.Windows.Interop.WindowInteropHelper(second).Handle;

            Check(NativeMethods.RaiseWithoutActivating(a) && IsAbove(a, b), "Raised window must be above the other.");
            Check(NativeMethods.RaiseWithoutActivating(b) && IsAbove(b, a), "Raising the other must swap the order.");
            Check(!IsTopmost(a) && !IsTopmost(b), "Raising must not leave a window topmost.");

            first.Topmost = true;
            Check(NativeMethods.RaiseWithoutActivating(a) && IsTopmost(a), "An already-topmost window must stay topmost.");

            // Nook's own topmost windows must stay above a window being raised.
            var dock = Make();
            dock.Topmost = true;
            var d = new System.Windows.Interop.WindowInteropHelper(dock).Handle;
            Check(NativeMethods.RaiseWithoutActivating(b) && IsAbove(d, b) && !IsTopmost(b), "A raised window must stay under Nook's topmost windows.");
            dock.Close();

            first.Close();
            second.Close();
        }
        catch (Exception ex)
        {
            failure = ex;
        }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    if (failure is not null)
    {
        throw failure;
    }

    Console.WriteLine("Peek z-order tests passed.");
}

// Uses throwaway registry keys, never the real Run key.
void TestStartupRegistration()
{
    const string root = @"Software\NookSmokeTest";
    const string runPath = root + @"\Run";
    const string approvedPath = root + @"\StartupApproved";
    var folder = Path.Combine(AppContext.BaseDirectory, "startup test");
    var exe = Path.Combine(folder, "copy a", "Nook.exe");
    var otherExe = Path.Combine(folder, "copy b", "Nook.exe");
    foreach (var path in new[] { exe, otherExe })
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "stand-in");
    }

    Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
    try
    {
        using var run = Registry.CurrentUser.CreateSubKey(runPath);
        run.SetValue("Unrelated", "\"C:\\other.exe\" /quiet");
        var startup = new StartupRegistration(exe, runPath, approvedPath);

        AssertTrue("startup is off until asked for", !startup.Read().Enabled);
        AssertTrue("enabling startup succeeds", startup.Set(true) is null);
        AssertTrue("startup command is the quoted running exe", (string?)run.GetValue("Nook") == $"\"{exe}\"");
        AssertTrue("startup reads back as on, this copy", startup.Read() == new StartupState(true, null));

        var second = new StartupRegistration(otherExe, runPath, approvedPath);
        AssertTrue("another copy's entry is reported", second.Read() == new StartupState(true, exe));

        using (var approved = Registry.CurrentUser.CreateSubKey(approvedPath))
        {
            approved.SetValue("Nook", new byte[] { 3, 0, 0, 0 }, RegistryValueKind.Binary);
        }

        AssertTrue("an entry switched off in Task Manager reads as off", !startup.Read().Enabled);
        AssertTrue("turning it on again clears that mark", startup.Set(true) is null && startup.Read().Enabled);

        AssertTrue("disabling startup succeeds", startup.Set(false) is null);
        AssertTrue("only Nook's own entry is removed",
            run.GetValue("Nook") is null && (string?)run.GetValue("Unrelated") == "\"C:\\other.exe\" /quiet");

        run.SetValue("Nook", $"\"{Path.Combine(folder, "moved away", "Nook.exe")}\"");
        AssertTrue("an entry for a missing exe reads as off", !startup.Read().Enabled);
        run.DeleteValue("Nook");

        var temporary = new StartupRegistration(Path.Combine(Path.GetTempPath(), "x", "Nook.exe"), runPath, approvedPath);
        AssertTrue("a temporary folder is refused", temporary.Set(true) is not null && run.GetValue("Nook") is null);
        var host = new StartupRegistration(@"C:\Program Files\dotnet\dotnet.exe", runPath, approvedPath);
        AssertTrue("a host process is refused", host.Set(true) is not null && run.GetValue("Nook") is null);

        var deny = new RegistryAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!, RegistryRights.SetValue, AccessControlType.Deny);
        var security = run.GetAccessControl();
        security.AddAccessRule(deny);
        run.SetAccessControl(security);
        try
        {
            AssertTrue("a refused registry write is reported, not claimed as success",
                startup.Set(true) is not null && !startup.Read().Enabled);
        }
        finally
        {
            security.RemoveAccessRule(deny);
            run.SetAccessControl(security);
        }
    }
    finally
    {
        Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
        Directory.Delete(folder, recursive: true);
    }

    Console.WriteLine("Startup registration tests passed.");
}

static void TestOfficialApplicationIconAssets()
{
    Console.WriteLine("=== Official Application Icon Asset Tests ===");

    var baseDir = AppContext.BaseDirectory;
    var rootDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", ".."));
    var iconDir = Path.Combine(rootDir, "assets", "icon");
    Check(Directory.Exists(iconDir), $"Missing dedicated icon asset directory: {iconDir}");

    var requiredFiles = new[]
    {
        "nook-reference.jpg",
        "nook-source-1024.png",
        "nook-transparent-1024.png",
        "nook-256.png",
        "nook.ico"
    };
    foreach (var name in requiredFiles)
    {
        Check(File.Exists(Path.Combine(iconDir, name)), $"Missing required icon asset: {name}");
    }

    var icoPath = Path.Combine(iconDir, "nook.ico");
    using (var icoStream = File.OpenRead(icoPath))
    {
        var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(
            icoStream,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);

        var expectedSizes = new[] { 16, 24, 32, 48, 64, 128, 256 };
        var foundSizes = decoder.Frames.Select(f => f.PixelWidth).OrderBy(x => x).ToArray();
        Check(
            expectedSizes.All(s => decoder.Frames.Any(f => f.PixelWidth == s && f.PixelHeight == s)),
            $"ICO must contain all standard Windows resolutions (16..256); found [{string.Join(", ", foundSizes)}]");

        foreach (var frame in decoder.Frames)
        {
            var corner = new byte[4];
            frame.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), corner, 4, 0);
            Check(corner[3] == 0, $"ICO frame {frame.PixelWidth}x{frame.PixelHeight} corner must be transparent (alpha={corner[3]})");

            var center = new byte[4];
            frame.CopyPixels(new System.Windows.Int32Rect(frame.PixelWidth / 2, frame.PixelHeight / 2, 1, 1), center, 4, 0);
            Check(center[3] > 200, $"ICO frame {frame.PixelWidth}x{frame.PixelHeight} center must be opaque (alpha={center[3]})");
        }
    }

    foreach (var (fileName, expectedPx) in new[] { ("nook-256.png", 256), ("nook-transparent-1024.png", 1024) })
    {
        using var pngStream = File.OpenRead(Path.Combine(iconDir, fileName));
        var pngDecoder = new System.Windows.Media.Imaging.PngBitmapDecoder(
            pngStream,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var frame = pngDecoder.Frames[0];
        Check(frame.PixelWidth == expectedPx && frame.PixelHeight == expectedPx,
            $"{fileName} dimensions expected {expectedPx}x{expectedPx}, got {frame.PixelWidth}x{frame.PixelHeight}");
        var corner = new byte[4];
        frame.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), corner, 4, 0);
        Check(corner[3] == 0, $"{fileName} corner must be transparent (alpha={corner[3]})");
    }

    // Verify built Nook.exe (matching Debug/Release configuration when present) embeds the Win32 icon, Nook metadata, and WPF resource stream
    var configDir = new DirectoryInfo(baseDir).Parent?.Name ?? "Debug";
    var tfmDir = new DirectoryInfo(baseDir).Name;
    var appOutDir = Path.Combine(rootDir, "src", "LiveShelf", "bin", configDir, tfmDir);
    var exePath = Path.Combine(appOutDir, "Nook.exe");
    var dllPath = Path.Combine(appOutDir, "Nook.dll");
    if (File.Exists(exePath) && File.Exists(dllPath))
    {
        var versionInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
        Check(versionInfo.ProductName == "Nook", $"Expected ProductName='Nook', got '{versionInfo.ProductName}'");
        Check(versionInfo.FileDescription == "Nook", $"Expected FileDescription='Nook', got '{versionInfo.FileDescription}'");

        var extracted = ExeIconNative.ExtractIconEx(exePath, 0, out var largeIcon, out var smallIcon, 1);
        try
        {
            Check(extracted > 0 && largeIcon != IntPtr.Zero && smallIcon != IntPtr.Zero,
                $"Nook.exe must embed a valid Win32 icon ({exePath})");
        }
        finally
        {
            if (largeIcon != IntPtr.Zero) ExeIconNative.DestroyIcon(largeIcon);
            if (smallIcon != IntPtr.Zero) ExeIconNative.DestroyIcon(smallIcon);
        }

        var asm = Assembly.LoadFrom(dllPath);
        Check(asm.GetName().Name == "Nook", $"Expected assembly name 'Nook', got '{asm.GetName().Name}'");
        using var resStream = asm.GetManifestResourceStream("Nook.g.resources");
        Check(resStream is not null, "Nook.g.resources manifest must exist");
        using var reader = new System.Resources.ResourceReader(resStream!);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in reader)
        {
            keys.Add(entry.Key?.ToString() ?? string.Empty);
        }
        Check(keys.Contains("assets/nook.ico"), "Compiled WPF resources must contain assets/nook.ico");
        Check(keys.Contains("assets/nook-256.png"), "Compiled WPF resources must contain assets/nook-256.png");
    }

    Console.WriteLine("Official application icon asset tests passed.");
}

internal static class ExeIconNative
{
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    internal static extern uint ExtractIconEx(
        string lpszFile,
        int nIconIndex,
        out IntPtr phiconLarge,
        out IntPtr phiconSmall,
        uint nIcons);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool DestroyIcon(IntPtr hIcon);
}
