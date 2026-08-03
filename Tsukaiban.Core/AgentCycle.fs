namespace Tsukaiban.Core

open System
open System.IO
open System.Threading.Tasks
open FsToolkit.ErrorHandling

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

    let taskPath (paths: RepoPaths) (agent: AgentId) =
        Path.Combine(paths.Root, "queue", "tasks", $"%s{AgentId.value agent}.yaml")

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
        match StateStore.load path with
        | Ok s -> s
        | Error e ->
            logger.Warn("daemon", "state-load", e)
            Map.empty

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
      Pane: Pane
      Cli: CliType
      Mode: AgentMode }

module AgentContext =
    let toSendee (ctx: AgentContext) =
        { Sendee.Id = ctx.Agent
          Pane = ctx.Pane }

/// One observe→decide→act pass for one agent. Called on inbox/spool change
/// events and on the safety-net tick.
type AgentCycle(cfg: TsukaibanConfig, paths: RepoPaths, tmux: ITmux, logger: Logger, delivery: Delivery, ?delay: int -> Task) =

    let delay = defaultArg delay (fun ms -> Task.Delay ms)
    let escalationCfg = TsukaibanConfig.toEscalationConfig cfg

    let name (ctx: AgentContext) = AgentId.value ctx.Agent

    /// Legacy watcher identity planted on auto-recovery hints (wire compat).
    let inboxWatcher =
        Sender.create "inbox_watcher"
        |> Result.defaultWith (fun e -> failwith $"inbox_watcher sender rejected: %s{e}")

    let idleFlagPresent (ctx: AgentContext) =
        IdleFlags.isIdle cfg.IdleFlagDir ctx.Agent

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

    /// Stale-busy net: busy with pending unread beyond the ceiling and no
    /// fresh heartbeat → force the idle flag (the agent is presumed wedged).
    /// Returns the effective busy value for this cycle.
    member private _.ApplyStaleBusyNet(ctx: AgentContext, state: PersistedAgentState, now: DateTimeOffset, busy: bool) =
        if not busy then
            false
        else
            let meta = TaskMeta.read (RepoPaths.taskPath paths ctx.Agent)

            let input: StaleBusy.Input =
                { BusySince = state.Escalation.FirstUnreadSeen
                  Now = now
                  StaleBusyLimitSeconds = cfg.StaleBusyLimit
                  StaleBusyBufferSeconds = cfg.StaleBusyBuffer
                  ExpectedDurationSeconds = meta.ExpectedDurationSeconds
                  HeartbeatFresh = IdleFlags.heartbeatFresh cfg.IdleFlagDir ctx.Agent now cfg.HeartbeatStale }

            if not (StaleBusy.shouldForceIdle input) then
                busy
            else
                match ctx.Mode with
                | Shadow ->
                    logger.Shadow(name ctx, "stale-busy", $"would force idle (ceiling=%d{StaleBusy.ceiling input}s)")
                    busy
                | Live ->
                    logger.Warn(name ctx, "stale-busy", $"forcing idle flag (ceiling=%d{StaleBusy.ceiling input}s exceeded)")

                    match IdleFlags.touchIdle cfg.IdleFlagDir ctx.Agent with
                    | Ok() -> false
                    | Error e ->
                        logger.Error(name ctx, "stale-busy-touch", e)
                        busy

    /// The legacy auto-recovery hint: after a real context reset, plant a
    /// task_assigned so the reborn session resumes its task. Guards: only one
    /// pending hint at a time; skip when karo cancelled the task on purpose.
    member private _.EnqueueAutoRecovery(ctx: AgentContext, now: DateTimeOffset) : Task<unit> =
        taskResult {
            // Settle before judging task status (legacy waited ~8s so a
            // clear_command-driven cancellation could land first).
            do! delay 8000

            let meta = TaskMeta.read (RepoPaths.taskPath paths ctx.Agent)

            do!
                match meta.Status with
                | Some("cancelled" | "idle") ->
                    Error <| LogEvent.Info(name ctx, "auto-recovery-skip", $"task status=%A{meta.Status}")
                | _ -> Ok ()

            let inboxPath = RepoPaths.inboxPath paths ctx.Agent

            let! messages =
                InboxYaml.parse (File.ReadAllText inboxPath)
                |> Result.mapError (fun e -> LogEvent.Error(name ctx, "auto-recovery-read", e))

            let pendingHint =
                messages
                |> List.exists (fun m ->
                    m.From = inboxWatcher
                    && m.Type = MessageType.TaskAssigned
                    && m.Read.IsUnread
                    && m.Content |> MessageContent.value |> _.Contains("[auto-recovery]"))

            if pendingHint then
                return! Error <| LogEvent.Info(name ctx, "auto-recovery-skip", "hint already pending")

            let agentName = name ctx

            let hintId =
                $"""msg_auto_recovery_%s{now.ToString "yyyyMMdd_HHmmss"}_%s{Guid.NewGuid().ToString("N").Substring(0, 8)}"""
                |> MessageId.create
                |> Result.defaultWith (fun e -> failwith $"auto-recovery hint id rejected: %s{e}")

            let hint =
                { Id = hintId
                  From = inboxWatcher
                  Content =
                    $"[auto-recovery] /clear 後の再着手通知。queue/tasks/%s{agentName}.yaml を再読し、assigned タスクを即時再開せよ。"
                    |> MessageContent.create
                  Type = MessageType.TaskAssigned
                  Read = MessageRead.create false
                  Timestamp = Timestamp.ofDateTimeOffset now }

            match AtomicFile.writeAllText inboxPath (InboxYaml.serialize (messages @ [ hint ])) with
            | Ok() -> logger.Info(name ctx, "auto-recovery", hint.Id |> MessageId.value)
            | Error e -> return! Error <| LogEvent.Error(name ctx, "auto-recovery-write", e)
        } |> Task.map (Result.defaultWith (Logger.log logger))

    /// Startup prompt + auto-recovery hint after every real context reset.
    member private this.PostResetFollowUp(ctx: AgentContext, target: Sendee, now: DateTimeOffset) : Task<unit> =
        task {
            let! r = delivery.SendStartupPrompt(target, ctx.Cli, fun () -> not (idleFlagPresent ctx))

            match r with
            | Ok() -> ()
            | Error e -> logger.Warn(name ctx, "startup-prompt-failed", e)

            do! this.EnqueueAutoRecovery(ctx, now)
        }

    member private this.ExecuteSpecial(ctx: AgentContext, m: Message, cmd: SpecialCommand, now: DateTimeOffset) : Task<unit> =
        taskResult {
            let target = AgentContext.toSendee ctx

            match ctx.Mode, target with
            | Shadow, _ ->
                return! Error <| LogEvent.Shadow(name ctx, "special", $"would execute %A{cmd} for %s{m.Id |> MessageId.value}")
            | Live, { Id = AgentId AgentId.Shogun; Pane = _ } ->
                // Unrepresentable by type for sends; specials addressed to the
                // shogun pane are consumed without execution, as legacy did.
                return! Error <| LogEvent.Warn(name ctx, "special-skip", $"%A{cmd} addressed to shogun pane — not executed")
            | Live, _ ->
                match cmd with
                | SpecialCommand.ClearCommand ->
                    do!
                        delivery.SendContextReset(target, ctx.Cli)
                        |> TaskResult.mapError (fun e -> LogEvent.Warn(name ctx, "clear-failed", e))

                    do! this.PostResetFollowUp(ctx, target, now)
                | SpecialCommand.ModelSwitch ->
                    do!
                        delivery.SendModelSwitch(target, ctx.Cli, m.Content |> MessageContent.value)
                        |> TaskResult.mapError (fun e -> LogEvent.Warn(name ctx, "model-switch-failed", e))
                | SpecialCommand.CliRestart ->
                    // switch_cli.sh delegation is out of the v1 daemon's hands;
                    // surfaced in the log for the operator.
                    return! Error <| LogEvent.Warn(name ctx, "cli-restart", $"%s{m.Id |> MessageId.value}: cli_restart not yet automated — operator action needed")
        } |> Task.map (Result.defaultWith (Logger.log logger))

    member this.Run(ctx: AgentContext, now: DateTimeOffset, states: StateManager) : Task<unit> =
        taskResult {
            let inboxPath = RepoPaths.inboxPath paths ctx.Agent
            let spoolDir = RepoPaths.spoolDir paths ctx.Agent
            let sendee = ctx |> AgentContext.toSendee

            // 1. Collect the spool. The daemon is the sole writer of the inbox.
            let! outcome =
                SpoolIo.mergeSpool spoolDir inboxPath
                |> Result.mapError (fun e ->
                    // Inbox unreadable — never guess; wait for the next cycle.
                    LogEvent.Error(name ctx, "spool-merge", e))

            if not (List.isEmpty outcome.AcceptedIds) then
                logger.Info(name ctx, "spool-merged", String.Join(",", outcome.AcceptedIds))

            outcome.MalformedFiles
            |> List.iter (fun f -> logger.Warn(name ctx, "spool-malformed", f))

            // 2. Read and classify.
            let! inboxText = File.ReadAllTextAsync inboxPath

            let! messages =
                InboxYaml.parse inboxText
                |> Result.mapError (fun e -> LogEvent.Error(name ctx, "inbox-parse", e))

            let role = AgentId.toRole ctx.Agent
            let info = Classification.classify role messages

            // First observation of pending unread stamps the timer even while
            // busy (legacy FIRST_UNREAD_SEEN semantics) — the stale-busy net
            // measures from here.
            let state =
                let s = states.Get ctx.Agent

                if info.NormalCount > 0 && s.Escalation.FirstUnreadSeen.IsNone then
                    { s with
                        Escalation = { s.Escalation with FirstUnreadSeen = Some now } }
                else
                    s

            let busy =
                let raw = this.IsBusy(ctx, state, now)

                if info.NormalCount > 0 then
                    this.ApplyStaleBusyNet(ctx, state, now, raw)
                else
                    raw

            // 3. Specials: mark read first (the legacy read-time consume — and
            // execution's follow-ups append to the inbox, so consuming later
            // would clobber them), then execute.
            if not (List.isEmpty info.Specials) then
                match ctx.Mode with
                | Shadow -> () // the legacy watcher still owns consumption
                | Live ->
                    let consumedIds = info.Specials |> List.map (fun (m, _) -> m.Id) |> Set.ofList

                    let updated =
                        messages
                        |> List.map (fun m -> if Set.contains m.Id consumedIds then { m with Read = MessageRead.create true } else m)

                    match AtomicFile.writeAllText inboxPath (InboxYaml.serialize updated) with
                    | Ok() -> ()
                    | Error e -> logger.Error(name ctx, "special-consume-write", e)

                for m, cmd in info.Specials do
                    do! this.ExecuteSpecial(ctx, m, cmd, now)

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

                return! Error <| LogEvent.None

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
                let target = sendee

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

                match ctx.Mode with
                | Shadow ->
                    return! Error <| LogEvent.Shadow(name ctx, "auto-reset", "would send context reset for work trigger")
                | Live ->
                    do!
                        delivery.SendContextReset(target, ctx.Cli)
                        |> TaskResult.mapError (fun e -> LogEvent.Warn(name ctx, "auto-reset-failed", e))

                    do! this.PostResetFollowUp(ctx, target, now)

                return! Error <| LogEvent.None


            // 7. Escalation ladder + nudge gates.
            let action, escalation =
                if cfg.DisableEscalation || cfg.AswPhase <= 1 then
                    // Ladder off: plain nudges continue, timer still tracked so
                    // re-enabling picks up where reality is.
                    let esc =
                        if busy then
                            state.Escalation
                        else
                            match state.Escalation.FirstUnreadSeen with
                            | None -> { state.Escalation with FirstUnreadSeen = Some now }
                            | Some _ -> state.Escalation

                    (if busy then EscalationAction.Halt "busy" else EscalationAction.NormalNudge), esc
                else
                    Escalation.decide
                        escalationCfg
                        { Role = role
                          Cli = ctx.Cli
                          Busy = busy
                          Now = now
                          State = state.Escalation
                          MetsukeRc2Eligible =
                            role = Metsuke
                            && Metsuke.rc2Eligible state.Escalation (not (List.isEmpty info.ReportIds)) }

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
                let target = sendee

                // RC-2 self-recovery: re-latch onto the oldest pending report.
                let state =
                    if role = Metsuke then
                        { state with
                            Escalation =
                                { state.Escalation with
                                    MetsukeTriggerId = List.tryHead info.ReportIds } }
                    else
                        state

                states.Set(ctx.Agent, state)

                match ctx.Mode with
                | Shadow -> logger.Shadow(name ctx, "escalate-reset", "would send phase3 context reset")
                | Live ->
                    do!
                        delivery.SendContextReset(target, ctx.Cli)
                        |> TaskResult.mapError (fun e -> LogEvent.Warn(name ctx, "escalate-reset-failed", e))

                    do! this.PostResetFollowUp(ctx, target, now)

            | EscalationAction.NormalNudge
            | EscalationAction.RecoveryNudge ->
                // ASW_DISABLE_NORMAL_NUDGE: plain nudges only reach an agent
                // whose idle flag is present.
                let suppressedByToggle =
                    cfg.DisableNormalNudge
                    && action = EscalationAction.NormalNudge
                    && not (idleFlagPresent ctx)

                if suppressedByToggle then
                    logger.Info(name ctx, "nudge-suppressed", "DisableNormalNudge")
                    states.Set(ctx.Agent, state)
                else
                    match NudgeGates.decide gateCtx with
                    | Suppress reason ->
                        logger.Info(name ctx, "nudge-suppressed", $"%A{reason}")
                        states.Set(ctx.Agent, state)
                    | SendNudge text ->
                        let nudgeTarget = sendee

                        match ctx.Mode with
                        | Shadow ->
                            logger.Shadow(name ctx, "nudge", $"would send '%s{text}' (%A{action})")
                            // Latch the throttle as if sent — otherwise shadow
                            // re-decides every cycle and over-reports vs bash.
                            states.Set(
                                ctx.Agent,
                                { state with
                                    Throttle = Some { LastCount = info.NormalCount; SentAt = now } }
                            )
                        | Live ->
                            do!
                                match action with
                                | EscalationAction.RecoveryNudge ->
                                    delivery.SendRecoveryNudge(nudgeTarget, text, ctx.Cli)
                                | _ -> delivery.SendNudge(nudgeTarget, text, ctx.Cli)
                                |> Task.map (fun result ->
                                    match result with
                                    | Ok() ->
                                        states.Set(
                                            ctx.Agent,
                                            { state with
                                                Throttle = Some { LastCount = info.NormalCount; SentAt = now } }
                                        )
                                    | Error _ -> states.Set(ctx.Agent, state)
                                )
        } |> Task.map (Result.defaultWith (Logger.log logger))
