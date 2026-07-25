namespace Tsukaiban.Core

open System

type EscalationConfig =
    { Phase1Seconds: int
      Phase2Seconds: int
      CooldownSeconds: int }

module EscalationConfig =
    let defaults =
        { Phase1Seconds = 120
          Phase2Seconds = 240
          CooldownSeconds = 300 }

/// Per-agent escalation context. This is the state that was lost on watcher
/// restart in the bash implementation (design goal 2) and is now persisted.
type EscalationState =
    { FirstUnreadSeen: DateTimeOffset option
      LastResetSentAt: DateTimeOffset option
      /// Auto context reset already sent for the current work trigger.
      NewContextSent: bool
      /// RC-1: id of the report_received that triggered metsuke's /clear.
      MetsukeTriggerId: MessageId option }

module EscalationState =
    let initial =
        { FirstUnreadSeen = None
          LastResetSentAt = None
          NewContextSent = false
          MetsukeTriggerId = None }

[<RequireQualifiedAccess>]
type EscalationAction =
    | NormalNudge
    /// Escape×2 + C-c + nudge. Executing this requires a CommandTarget,
    /// so it can never reach the shogun pane.
    | RecoveryNudge
    /// /clear or /new per CLI. Also requires a CommandTarget.
    | ContextReset
    | Halt of reason: string

module Escalation =
    type Input =
        { Role: Role
          Cli: CliType
          Busy: bool
          Now: DateTimeOffset
          State: EscalationState
          /// Metsuke only: Phase3 /clear is permitted solely under RC-2
          /// (report pending + context latch stuck). Ignored for other roles.
          MetsukeRc2Eligible: bool }

    /// The Phase2 action differs by CLI: copilot/kimi get the Escape recovery
    /// sequence, everyone else downgrades to a plain nudge; shogun always plain.
    let private phase2Action (role: Role) (cli: CliType) =
        if role = Shogun then EscalationAction.NormalNudge
        elif (CliRules.forCli cli).Phase2EscapeAllowed then EscalationAction.RecoveryNudge
        else EscalationAction.NormalNudge

    /// Decide the escalation action for an agent with pending unread, and the
    /// resulting state. Nudge suppression gates (NudgeGates) apply separately
    /// on top of a NormalNudge/RecoveryNudge outcome.
    let decide (cfg: EscalationConfig) (input: Input) : EscalationAction * EscalationState =
        let state = input.State

        if input.Busy then
            // Escalation halts while busy. Legacy: claude keeps FIRST_UNREAD_SEEN
            // (feeds the stale-busy net), other CLIs reset the timer.
            let state' =
                if input.Cli = Claude then
                    state
                else
                    { state with FirstUnreadSeen = None }

            EscalationAction.Halt "busy", state'
        else
            match state.FirstUnreadSeen with
            | None ->
                // First observation of pending unread: stamp the timer, start at Phase1.
                EscalationAction.NormalNudge, { state with FirstUnreadSeen = Some input.Now }
            | Some firstSeen ->
                let elapsed = input.Now - firstSeen

                if elapsed < TimeSpan.FromSeconds(float cfg.Phase1Seconds) then
                    EscalationAction.NormalNudge, state
                elif elapsed < TimeSpan.FromSeconds(float cfg.Phase2Seconds) then
                    phase2Action input.Role input.Cli, state
                else
                    // Phase3. Context reset is gated by role, CLI, and cooldown.
                    let resetTargetRole =
                        match input.Role with
                        // shogun/karo/gunshi: permanently suppressed (context destruction
                        // protection) — downgrade to the Phase2-equivalent action forever.
                        | Shogun
                        | Karo
                        | Gunshi -> false
                        | Metsuke -> input.MetsukeRc2Eligible
                        | Ashigaru -> true

                    let cliAllows = (CliRules.forCli input.Cli).Phase3ResetAllowed

                    if not resetTargetRole then
                        phase2Action input.Role input.Cli, state
                    elif not cliAllows then
                        // codex: non-destructive — plain nudge and restart the ladder.
                        EscalationAction.NormalNudge, { state with FirstUnreadSeen = Some input.Now }
                    else
                        let cooldownActive =
                            match state.LastResetSentAt with
                            | Some t -> input.Now - t < TimeSpan.FromSeconds(float cfg.CooldownSeconds)
                            | None -> false

                        if cooldownActive then
                            EscalationAction.NormalNudge, state
                        else
                            EscalationAction.ContextReset, { state with LastResetSentAt = Some input.Now }

module Metsuke =
    /// RC-1: NEW_CONTEXT_SENT resets only when the report_received id that
    /// triggered the /clear has left the unread set (= metsuke marked it read
    /// = that QC is done). Tick-independent; new reports arriving mid-QC do
    /// not fire it.
    let shouldResetNewContext (state: EscalationState) (unreadIds: Set<MessageId>) =
        match state.MetsukeTriggerId with
        | Some id -> not (unreadIds.Contains id)
        | None -> false

    /// RC-2 fallback: if metsuke sits at Phase3 with report_received pending and
    /// NewContextSent still latched (trigger id lost, e.g. state store wiped),
    /// a /clear is permitted for self-recovery. Cooldown/presence/busy guards
    /// apply at the escalation and gate layers.
    let rc2Eligible (state: EscalationState) (hasPendingReport: bool) =
        hasPendingReport && state.NewContextSent
