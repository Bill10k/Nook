namespace LiveShelf;

internal enum PeekPhase
{
    Shelved,
    PeekVisible,
    PeekDismissPending
}

internal enum PeekEvent
{
    PointerEnter,
    PointerLeave,
    DismissElapsed,
    ForceEnd
}

/// <summary>
/// Pure transition table for temporary window Peek. The caller performs the Win32 reveal/park and only
/// commits the returned phase once that operation succeeded. Permanent restore bypasses this table
/// (it simply resets the phase to Shelved) so it can never be blocked by a pending Peek operation.
/// </summary>
internal static class WindowPeekRules
{
    internal static PeekPhase Next(PeekPhase phase, PeekEvent peekEvent, out bool reveal, out bool park)
    {
        reveal = false;
        park = false;

        switch (peekEvent)
        {
            case PeekEvent.PointerEnter:
                // Never reveal twice: only a shelved window is revealed; a pending dismissal is just cancelled.
                reveal = phase == PeekPhase.Shelved;
                return PeekPhase.PeekVisible;

            case PeekEvent.PointerLeave:
                return phase == PeekPhase.PeekVisible ? PeekPhase.PeekDismissPending : phase;

            case PeekEvent.DismissElapsed:
                // A stale timer tick (pointer came back) must not park a window that is still being peeked.
                park = phase == PeekPhase.PeekDismissPending;
                return park ? PeekPhase.Shelved : phase;

            case PeekEvent.ForceEnd:
                park = phase != PeekPhase.Shelved;
                return PeekPhase.Shelved;

            default:
                return phase;
        }
    }
}
