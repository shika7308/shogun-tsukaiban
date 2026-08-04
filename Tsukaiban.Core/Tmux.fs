namespace Tsukaiban.Core

open System
open System.Diagnostics
open FsToolkit.ErrorHandling
open Tsukaiban.Core.Utils

/// The tmux surface the daemon needs, abstracted for fake-based scenario tests
/// (v1-spec §9 layer 2). Command sequencing (text/Enter separation, capture
/// verification, retries) lives above this interface.
type ITmux =
    /// send-keys -l: literal text, no key-name interpretation.
    abstract SendLiteral: pane: Pane * text: string -> Result<unit, string>
    /// send-keys with a key name (Enter, Escape, C-u, C-c, ...).
    abstract SendKey: pane: Pane * key: string -> Result<unit, string>
    abstract CapturePane: pane: Pane -> Result<string, string>
    abstract PaneExists: pane: Pane -> bool
    /// Pane-scoped tmux option, e.g. @agent_cli / @agent_id.
    abstract GetPaneOption: pane: Pane * name: string -> string option
    /// Any client attached to the given session (shogun-presence input).
    abstract ClientAttached: session: string -> bool
    /// The pane is what an attached human is currently looking at (active pane
    /// of the active window of an attached session) — typing into it would
    /// collide with human input (generalized FIX-4).
    abstract IsPaneUserFacing: pane: Pane -> bool
    /// All panes carrying an @agent_id option: (pane target, agent id, @agent_cli).
    abstract ListAgentPanes: unit -> (Pane * AgentId * CliType option) list

/// Real tmux via the CLI. Every invocation is bounded by a hard timeout —
/// the legacy `timeout 5 tmux ...` hang protection.
/// onWarn surfaces rows the registry sweep had to drop — without it a pane
/// with an unparseable @agent_id or target silently never gets supervised.
type RealTmux(?timeoutMs: int, ?onWarn: string -> unit) =
    let timeoutMs = defaultArg timeoutMs 5000
    let warn = defaultArg onWarn ignore

    member private _.Run(args: string seq) : Result<string, string> =
        result {
            let processStart () =
                // ArgumentList, never a concatenated Arguments string: send-keys -l
                // joins its key arguments with no separator, so a re-split
                // multi-word literal loses its spaces ("/model opus" -> "/modelopus").
                let psi = ProcessStartInfo(
                    FileName = "tmux",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false)

                for arg in args do
                    psi.ArgumentList.Add arg

                Process.Start psi

            use! proc =
                Result.tryProtect processStart ()
                |> Result.mapError (_.Message >> sprintf "tmux invocation failed: %s")

            let stdout = proc.StandardOutput.ReadToEndAsync()
            let stderr = proc.StandardError.ReadToEndAsync()

            let isTimeout = proc.WaitForExit(timeoutMs) |> not
            if isTimeout then
                let inline kill () = proc.Kill(entireProcessTree = true)
                do
                    Result.tryProtect kill ()
                    |> Result.defaultWith ignore

                return! Error $"tmux timed out after %d{timeoutMs}ms: %s{String.Join(' ', args)}"

            match proc.ExitCode with
            | 0 -> return stdout.Result
            | _ -> return! Error $"tmux exited %d{proc.ExitCode}: %s{stderr.Result.Trim()}"
        }

    interface ITmux with
        member this.SendLiteral(pane, text) =
            this.Run [ "send-keys"; "-t"; Pane.value pane; "-l"; text ] |> Result.map ignore

        member this.SendKey(pane, key) =
            this.Run [ "send-keys"; "-t"; Pane.value pane; key ] |> Result.map ignore

        member this.CapturePane(pane) = this.Run [ "capture-pane"; "-t"; Pane.value pane; "-p" ]

        /// Membership in the full pane list, not `display-message -t <pane>`:
        /// display-message silently falls back to the current pane for a target
        /// it cannot resolve and still exits 0, so that form answers "is tmux
        /// running" rather than "does this pane exist".
        member this.PaneExists(pane) =
            match this.Run [ "list-panes"; "-a"; "-F"; "#{session_name}:#{window_index}.#{pane_index}" ] with
            | Error _ -> false
            | Ok out ->
                let target = Pane.value pane
                out.Split('\n') |> Seq.exists (fun line -> line.TrimEnd() = target)

        member this.GetPaneOption(pane, name) =
            match this.Run [ "show-options"; "-p"; "-t"; Pane.value pane; "-v"; name ] with
            | Ok v when not (String.IsNullOrWhiteSpace v) -> Some(v.Trim())
            | _ -> None

        member this.ClientAttached(session) =
            match this.Run [ "list-clients"; "-t"; session ] with
            | Ok out -> not (String.IsNullOrWhiteSpace out)
            | Error _ -> false

        member this.IsPaneUserFacing(pane) =
            match
                this.Run [ "display-message"; "-t"; Pane.value pane; "-p"; "#{pane_active},#{window_active},#{session_name}" ]
            with
            | Ok out ->
                match out.Trim().Split(',') with
                | [| "1"; "1"; session |] -> (this :> ITmux).ClientAttached session
                | _ -> false
            | Error _ -> false

        member this.ListAgentPanes() =
            match
                this.Run
                    [ "list-panes"
                      "-a"
                      "-F"
                      "#{session_name}:#{window_index}.#{pane_index}\t#{@agent_id}\t#{@agent_cli}" ]
            with
            | Error e ->
                warn $"registry sweep failed: %s{e}"
                []
            | Ok out ->
                let row (pane: string) (agentId: string) (cli: string option) =
                    result {
                        let! p = Pane.create pane
                        let! a = AgentId.create agentId
                        let cli = cli |> Option.filter (fun c -> c <> "") |> Option.map CliType.parse
                        return (p, a, cli)
                    }
                    |> function
                        | Ok r -> Some r
                        | Error e ->
                            warn $"dropping pane %s{pane} (@agent_id=%s{agentId}): %s{e}"
                            None

                out.Split('\n')
                |> Seq.choose (fun line ->
                    match line.TrimEnd().Split('\t') with
                    | [| pane; agentId; cli |] when agentId <> "" -> row pane agentId (Some cli)
                    | [| pane; agentId |] when agentId <> "" -> row pane agentId None
                    | _ -> None)
                |> List.ofSeq
