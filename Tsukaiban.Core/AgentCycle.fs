namespace Tsukaiban.Core

open System
open System.IO
open System.Threading.Tasks

/// Repo-relative locations tsukaiban operates on. The daemon runs against the
/// parent multi-agent-shogun checkout.
type RepoPaths =
    { Root: string
      InboxDir: string
      SpoolDir: string
      StateFile: string
      LogFile: string }

module RepoPaths =
    let ofRoot (root: string) =
        { Root = root
          InboxDir = Path.Combine(root, "queue", "inbox")
          SpoolDir = Path.Combine(root, "queue", "spool")
          StateFile = Path.Combine(root, "queue", "state", "tsukaiban.json")
          LogFile = Path.Combine(root, "logs", "tsukaiban.jsonl") }

    let inboxPath (paths: RepoPaths) (agent: AgentId) =
        Path.Combine(paths.InboxDir, $"%s{AgentId.value agent}.yaml")

    let spoolDir (paths: RepoPaths) (agent: AgentId) =
        Path.Combine(paths.SpoolDir, AgentId.value agent)

/// Whether this agent's side effects are real or logged-only (v1-spec §8:
/// shadow first, then per-agent cutover).
type AgentMode =
    | Shadow
    | Live

/// Persisted-state access serialized behind one gate; the daemon is single-
/// process so this is the only writer of the state file.
type StateManager(path: string, logger: Logger) =
    let gate = obj ()

    let mutable states =
        let loaded, warning = StateStore.load path

        warning |> Option.iter (fun w -> logger.Warn("daemon", "state-load", w))

        loaded

    member _.Get(agent: AgentId) : PersistedAgentState =
        lock gate (fun () ->
            states
            |> Map.tryFind (AgentId.value agent)
            |> Option.defaultValue PersistedAgentState.initial)

    member _.Set(agent: AgentId, state: PersistedAgentState) =
        lock gate (fun () ->
            states <- Map.add (AgentId.value agent) state states

            match StateStore.save path states with
            | Ok() -> ()
            | Error e -> logger.Warn("daemon", "state-save", e))

/// One agent's static wiring.
type AgentContext =
    { Agent: AgentId
      Pane: string
      Cli: CliType
      Mode: AgentMode }

/// One observe→decide→act pass for one agent. Called on inbox/spool change
/// events and on the safety-net tick.
type AgentCycle(cfg: TsukaibanConfig, paths: RepoPaths, tmux: ITmux, logger: Logger, delivery: Delivery) =

    let escalationCfg = TsukaibanConfig.toEscalationConfig cfg

    let name (ctx: AgentContext) = AgentId.value ctx.Agent

    /// claude contract: idle flag present = idle. Plus forced-busy for 30s
    /// after a context reset (the pane is mid-/clear). Non-claude CLIs used
    /// pane analysis in bash; v1 treats them via the flag as well — recorded
    /// as a deviation until pane analysis is ported.
    member _.IsBusy(ctx: AgentContext, state: PersistedAgentState, now: DateTimeOffset) =
        let recentReset =
            match state.Escalation.LastResetSentAt with
            | Some t -> now - t < TimeSpan.FromSeconds 30.0
            | None -> false

        recentReset || not (IdleFlags.isIdle cfg.IdleFlagDir ctx.Agent)

    member private _.ExecuteSpecial(ctx: AgentContext, m: Message, cmd: SpecialCommand) : Task<unit> =
        task {
            let target =
                CommandTarget.ofNudgeTarget { Agent = ctx.Agent; Pane = ctx.Pane }

            match ctx.Mode, target with
            | Shadow, _ ->
                logger.Shadow(name ctx, "special", $"would execute %A{cmd} for %s{m.Id}")
            | Live, None ->
                // Unrepresentable by type for sends; specials addressed to the
                // shogun pane are consumed without execution, as legacy did.
                logger.Warn(name ctx, "special-skip", $"%A{cmd} addressed to shogun pane — not executed")
            | Live, Some target ->
                match cmd with
                | SpecialCommand.ClearCommand ->
                    let! r = delivery.SendContextReset(target, ctx.Cli)

                    match r with
                    | Ok() -> ()
                    | Error e -> logger.Warn(name ctx, "clear-failed", e)
                | SpecialCommand.ModelSwitch ->
                    let! r = delivery.SendModelSwitch(target, ctx.Cli, m.Content)

                    match r with
                    | Ok() -> ()
                    | Error e -> logger.Warn(name ctx, "model-switch-failed", e)
                | SpecialCommand.CliRestart ->
                    // switch_cli.sh delegation is out of the v1 daemon's hands;
                    // surfaced in the log for the operator.
                    logger.Warn(name ctx, "cli-restart", $"%s{m.Id}: cli_restart not yet automated — operator action needed")
        }

    member this.Run(ctx: AgentContext, now: DateTimeOffset, states: StateManager) : Task<unit> =
        task {
            let inboxPath = RepoPaths.inboxPath paths ctx.Agent
            let spoolDir = RepoPaths.spoolDir paths ctx.Agent

            // 1. Collect the spool. The daemon is the sole writer of the inbox.
            match SpoolIo.mergeSpool spoolDir inboxPath with
            | Error e ->
                logger.Error(name ctx, "spool-merge", e)
                // Inbox unreadable — never guess; wait for the next cycle.
                return ()
            | Ok outcome ->

            if not (List.isEmpty outcome.AcceptedIds) then
                logger.Info(name ctx, "spool-merged", String.Join(",", outcome.AcceptedIds))

            outcome.MalformedFiles
            |> List.iter (fun f -> logger.Warn(name ctx, "spool-malformed", f))

            // 2. Read and classify.
            let! inboxText = File.ReadAllTextAsync inboxPath

            match InboxYaml.parse inboxText with
            | Error e ->
                logger.Error(name ctx, "inbox-parse", e)
                return ()
            | Ok messages ->

            let role = AgentId.role ctx.Agent
            let info = Classification.classify role messages
            let state = states.Get ctx.Agent
            let busy = this.IsBusy(ctx, state, now)

            // 3. Specials: execute, then mark read (the legacy read-time consume).
            if not (List.isEmpty info.Specials) then
                for m, cmd in info.Specials do
                    do! this.ExecuteSpecial(ctx, m, cmd)

                match ctx.Mode with
                | Shadow -> () // the legacy watcher still owns consumption
                | Live ->
                    let consumedIds = info.Specials |> List.map (fun (m, _) -> m.Id) |> Set.ofList

                    let updated =
                        messages
                        |> List.map (fun m -> if Set.contains m.Id consumedIds then { m with Read = true } else m)

                    match AtomicFile.writeAllText inboxPath (InboxYaml.serialize updated) with
                    | Ok() -> ()
                    | Error e -> logger.Error(name ctx, "special-consume-write", e)

            // 4. RC-1: release metsuke's context latch when the triggering QC finished.
            let unreadIds = info.Normals |> List.map (fun m -> m.Id) |> Set.ofList

            let state =
                if role = Metsuke && Metsuke.shouldResetNewContext state.Escalation unreadIds then
                    logger.Info(name ctx, "rc1-release", "trigger report read — context latch reset")

                    { state with
                        Escalation =
                            { state.Escalation with
                                NewContextSent = false
                                MetsukeTriggerId = None } }
                else
                    state

            // 5. No pending normals: clear the escalation timer and finish.
            if info.NormalCount = 0 then
                if state.Escalation.FirstUnreadSeen.IsSome then
                    states.Set(
                        ctx.Agent,
                        { state with
                            Escalation = { state.Escalation with FirstUnreadSeen = None } }
                    )
                else
                    states.Set(ctx.Agent, state)

                return ()
            else

            // 6. Work trigger: one automatic context reset per trigger episode
            // (ashigaru + metsuke only; command-layer roles are protected).
            let resetEligibleRole = (role = Ashigaru || role = Metsuke)

            if
                info.HasWorkTrigger
                && resetEligibleRole
                && not state.Escalation.NewContextSent
                && not busy
                && (CliRules.forCli ctx.Cli).Phase3ResetAllowed
            then
                let target = CommandTarget.ofNudgeTarget { Agent = ctx.Agent; Pane = ctx.Pane }

                match ctx.Mode, target with
                | Shadow, _ ->
                    logger.Shadow(name ctx, "auto-reset", "would send context reset for work trigger")
                | Live, Some target ->
                    let! r = delivery.SendContextReset(target, ctx.Cli)

                    match r with
                    | Ok() -> ()
                    | Error e -> logger.Warn(name ctx, "auto-reset-failed", e)
                | Live, None -> ()

                let triggerId =
                    if role = Metsuke then List.tryHead info.ReportIds else None

                states.Set(
                    ctx.Agent,
                    { state with
                        Escalation =
                            { state.Escalation with
                                NewContextSent = true
                                MetsukeTriggerId = triggerId
                                LastResetSentAt = Some now } }
                )

                return ()
            else

            // 7. Escalation ladder + nudge gates.
            if cfg.DisableEscalation then
                states.Set(ctx.Agent, state)
                return ()
            else

            let action, escalation =
                Escalation.decide
                    escalationCfg
                    { Role = role
                      Cli = ctx.Cli
                      Busy = busy
                      Now = now
                      State = state.Escalation }

            let state = { state with Escalation = escalation }

            let gateCtx =
                { UnreadCount = info.NormalCount
                  FinalEscalationOnly = cfg.FinalEscalationOnly
                  ShogunPresent = tmux.IsPaneUserFacing ctx.Pane
                  SelfWatchActive = false // self-watch detection: recorded deviation
                  AgentBusy = busy
                  Throttle = state.Throttle
                  Cli = ctx.Cli
                  Now = now }

            match action with
            | EscalationAction.Halt reason ->
                logger.Info(name ctx, "escalation-halt", reason)
                states.Set(ctx.Agent, state)

            | EscalationAction.ContextReset ->
                let target = CommandTarget.ofNudgeTarget { Agent = ctx.Agent; Pane = ctx.Pane }

                match ctx.Mode, target with
                | Shadow, _ -> logger.Shadow(name ctx, "escalate-reset", "would send phase3 context reset")
                | Live, Some target ->
                    let! r = delivery.SendContextReset(target, ctx.Cli)

                    match r with
                    | Ok() -> ()
                    | Error e -> logger.Warn(name ctx, "escalate-reset-failed", e)
                | Live, None -> ()

                states.Set(ctx.Agent, state)

            | EscalationAction.NormalNudge
            | EscalationAction.RecoveryNudge ->
                match NudgeGates.decide gateCtx with
                | Suppress reason ->
                    logger.Info(name ctx, "nudge-suppressed", $"%A{reason}")
                    states.Set(ctx.Agent, state)
                | SendNudge text ->
                    let nudgeTarget = { Agent = ctx.Agent; Pane = ctx.Pane }

                    match ctx.Mode with
                    | Shadow ->
                        logger.Shadow(name ctx, "nudge", $"would send '%s{text}' (%A{action})")
                        states.Set(ctx.Agent, state)
                    | Live ->
                        let! result =
                            match action, CommandTarget.ofNudgeTarget nudgeTarget with
                            | EscalationAction.RecoveryNudge, Some target ->
                                delivery.SendRecoveryNudge(target, text, ctx.Cli)
                            | _ -> delivery.SendNudge(nudgeTarget, text, ctx.Cli)

                        match result with
                        | Ok() ->
                            states.Set(
                                ctx.Agent,
                                { state with
                                    Throttle = Some { LastCount = info.NormalCount; SentAt = now } }
                            )
                        | Error _ -> states.Set(ctx.Agent, state)
        }
