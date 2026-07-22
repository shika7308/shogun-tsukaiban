namespace Tsukaiban.Core

open System

type ThrottleState =
    { LastCount: int
      SentAt: DateTimeOffset }

/// Snapshot of everything the nudge decision depends on. Pane observation and
/// flag files are resolved by the caller; this layer is pure.
type NudgeContext =
    { UnreadCount: int
      FinalEscalationOnly: bool
      /// Lord present at the shogun pane (pane active + client attached) — defer all
      /// nudges to protect the lord's typing (legacy FIX-4).
      ShogunPresent: bool
      /// The agent's own inotifywait window is open (claude self-watch) — no nudge needed.
      SelfWatchActive: bool
      AgentBusy: bool
      Throttle: ThrottleState option
      Cli: CliType
      Now: DateTimeOffset }

[<RequireQualifiedAccess>]
type SuppressReason =
    | NoUnread
    | FinalEscalationOnly
    | ShogunPresent
    | SelfWatchActive
    | AgentBusy
    | Throttled

type NudgeDecision =
    | SendNudge of text: string
    | Suppress of SuppressReason

module NudgeGates =
    let nudgeText (unreadCount: int) = $"inbox%d{unreadCount}"

    /// Gate evaluation order is part of the ported behavior — do not reorder.
    let decide (ctx: NudgeContext) : NudgeDecision =
        if ctx.UnreadCount <= 0 then
            Suppress SuppressReason.NoUnread
        elif ctx.FinalEscalationOnly then
            Suppress SuppressReason.FinalEscalationOnly
        elif ctx.ShogunPresent then
            Suppress SuppressReason.ShogunPresent
        elif ctx.SelfWatchActive then
            Suppress SuppressReason.SelfWatchActive
        elif ctx.AgentBusy then
            Suppress SuppressReason.AgentBusy
        else
            let throttled =
                match ctx.Throttle with
                | Some t when t.LastCount = ctx.UnreadCount ->
                    let window = (CliRules.forCli ctx.Cli).NudgeThrottleSeconds
                    ctx.Now - t.SentAt < TimeSpan.FromSeconds(float window)
                | _ -> false

            if throttled then
                Suppress SuppressReason.Throttled
            else
                SendNudge(nudgeText ctx.UnreadCount)
