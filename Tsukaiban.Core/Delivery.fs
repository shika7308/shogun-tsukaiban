namespace Tsukaiban.Core

open System
open System.Threading.Tasks

/// Pane delivery sequences over ITmux, replacing the legacy sleep-tuned
/// send-keys chains with an observable, retryable procedure (design goal 5).
/// Timings are the legacy values; the delay function is injectable so fakes
/// run instantly.
type Delivery(tmux: ITmux, logger: Logger, ?delay: int -> Task) =
    let delay = defaultArg delay (fun ms -> Task.Delay ms)

    /// Nudge: C-u line clear → literal text → 0.3s → Enter, then capture-verify
    /// that the text is no longer sitting unsubmitted; up to 2 retries.
    member _.SendNudge(target: Sendee, text: string, cli: CliType) : Task<Result<unit, string>> =
        task {
            let pane = target.Pane

            let fullText =
                match (CliRules.forCli cli).NudgePrefix with
                | Some p -> p + text
                | None -> text

            let attempt () : Task<Result<unit, string>> =
                task {
                    match tmux.SendKey(pane, "C-u") with
                    | Error e -> return Error e
                    | Ok() ->
                        match tmux.SendLiteral(pane, fullText) with
                        | Error e -> return Error e
                        | Ok() ->
                            do! delay 300
                            return tmux.SendKey(pane, "Enter")
                }

            let verifySubmitted () =
                match tmux.CapturePane pane with
                | Error _ -> true // can't observe — assume delivered, as legacy did
                | Ok content ->
                    // If the nudge text still sits on the last line, Enter was lost.
                    let lastLines =
                        content.TrimEnd().Split('\n') |> Array.rev |> Array.truncate 2

                    lastLines |> Array.exists (fun l -> l.Contains fullText) |> not

            let mutable result = Error "not attempted"
            let mutable attempts = 0

            while attempts < 3 && (result |> Result.isError || not (verifySubmitted ())) do
                if attempts > 0 then
                    do! delay 300

                let! r = attempt ()
                result <- r
                attempts <- attempts + 1

            match result with
            | Ok() -> logger.Info(AgentId.value target.Id, "nudge", $"sent '{fullText}' (attempts=%d{attempts})")
            | Error e -> logger.Warn(AgentId.value target.Id, "nudge-failed", e)

            return result
        }

    /// Context reset (/clear or /new): 1.0s before Enter, 3s settle after.
    /// Refuses the shogun pane — last line of the "never inject CLI commands
    /// into the shogun pane" invariant, whatever the caller forgot to check.
    member _.SendContextReset(target: Sendee, cli: CliType) : Task<Result<unit, string>> =
        task {
            if AgentId.toRole target.Id = Role.Shogun then
                return Error "refusing context reset for the shogun pane"
            else

            let pane = target.Pane

            let command =
                match (CliRules.forCli cli).Reset with
                | SlashClear -> "/clear"
                | SlashNew -> "/new"
                | RestartProcess -> "/clear" // copilot relaunch is handled by switch_cli in v1 scope

            match tmux.SendKey(pane, "C-u") with
            | Error e -> return Error e
            | Ok() ->
                match tmux.SendLiteral(pane, command) with
                | Error e -> return Error e
                | Ok() ->
                    do! delay 1000

                    match tmux.SendKey(pane, "Enter") with
                    | Error e -> return Error e
                    | Ok() ->
                        do! delay 3000
                        logger.Info(AgentId.value (target.Id), "context-reset", command)
                        return Ok()
        }

    /// Recovery nudge (Phase2, copilot/kimi): Escape×2 + C-c, then a plain nudge.
    /// Refuses the shogun pane for the same reason SendContextReset does:
    /// Escape/C-c typed there would interrupt the Lord's own input.
    member this.SendRecoveryNudge(target: Sendee, text: string, cli: CliType) : Task<Result<unit, string>> =
        task {
            if AgentId.toRole target.Id = Role.Shogun then
                return Error "refusing recovery nudge for the shogun pane"
            else

            let pane = target.Pane

            for key in [ "Escape"; "Escape"; "C-c" ] do
                tmux.SendKey(pane, key) |> ignore
                do! delay 300

            return! this.SendNudge(target, text, cli)
        }

    /// The recovery steps typed into a pane after a context reset. Verbatim
    /// from the legacy send_startup_prompt / cli_adapter get_startup_prompt.
    static member StartupPromptText(agent: AgentId, cli: CliType) =
        let id = AgentId.value agent

        match cli with
        | Codex ->
            "Session Start — do ALL of this in one turn, do NOT stop early: 1) tmux display-message -t \"$TMUX_PANE\" -p '#{@agent_id}' to identify yourself. 2) Read queue/tasks/"
            + id
            + ".yaml. 3) Read queue/inbox/"
            + id
            + ".yaml, mark read:true. 4) Read files listed in context_files. 5) Execute the assigned task to completion — edit files, run commands, write reports. Keep working until the task is done."
        | _ ->
            "Session Start — do ALL of this in one turn, do NOT stop early: 1) tmux display-message to identify yourself. 2) Read queue/tasks/"
            + id
            + ".yaml. 3) Read queue/inbox/"
            + id
            + ".yaml, mark read:true. 4) Read context_files. 5) Execute the assigned task to completion — edit files, run commands, write reports. Keep working until done."

    /// After a context reset: poll for idle (3×5s; proceed anyway if still
    /// busy, as legacy did), dismiss the suggestion UI, then type the recovery
    /// prompt. opencode auto-loads and skips the dismiss prefix.
    member _.SendStartupPrompt(target: Sendee, cli: CliType, isBusy: unit -> bool) : Task<Result<unit, string>> =
        task {
            let mutable attempt = 0

            while attempt < 3 && isBusy () do
                do! delay 5000
                attempt <- attempt + 1

            let prompt = Delivery.StartupPromptText(target.Id, cli)

            if cli <> OpenCode then
                tmux.SendLiteral(target.Pane, "x") |> ignore
                do! delay 300
                tmux.SendKey(target.Pane, "C-u") |> ignore
                do! delay 300

            match tmux.SendLiteral(target.Pane, prompt) with
            | Error e -> return Error e
            | Ok() ->
                do! delay 300

                match tmux.SendKey(target.Pane, "Enter") with
                | Error e -> return Error e
                | Ok() ->
                    logger.Info(target.Id |> AgentId.value, "startup-prompt", "sent")
                    return Ok()
        }

    /// Special: /model switch (claude/kimi only — callers must have checked
    /// SupportsModelSwitch; this re-checks and refuses otherwise).
    member _.SendModelSwitch(target: Sendee, cli: CliType, modelArg: string) : Task<Result<unit, string>> =
        task {
            if AgentId.toRole target.Id = Role.Shogun then
                return Error "refusing /model injection for the shogun pane"
            elif not (CliRules.forCli cli).SupportsModelSwitch then
                return Error $"cli %s{CliType.name cli} does not support /model"
            else
                match tmux.SendLiteral(target.Pane, $"/model %s{modelArg}") with
                | Error e -> return Error e
                | Ok() ->
                    do! delay 1000
                    return tmux.SendKey(target.Pane, "Enter")
        }
