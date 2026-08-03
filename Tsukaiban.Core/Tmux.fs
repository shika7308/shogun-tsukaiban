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
type RealTmux(?timeoutMs: int) =
    let timeoutMs = defaultArg timeoutMs 5000

    member private _.Run(args: string seq) : Result<string, string> =
        result {
            let processStart () =
                let psi = ProcessStartInfo(
                    FileName = "tmux",
                    Arguments = (args |> String.concat " "),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false)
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

        member this.PaneExists(pane) =
            match this.Run [ "display-message"; "-t"; Pane.value pane; "-p"; "#{pane_id}" ] with
            | Ok _ -> true
            | Error _ -> false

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
            | Error _ -> []
            | Ok out ->
                out.Split('\n')
                |> Seq.choose (fun line ->
                    match line.TrimEnd().Split('\t') with
                    | [| pane; agentId; cli |] when agentId <> "" ->
                        result {
                            let! pane = Pane.create pane
                            let! agentId = AgentId.create agentId
                            let cli = if cli = "" then None else CliType.parse cli |> Some
                            return (pane, agentId, cli)
                        }
                        |> Result.toOption
                    | [| pane; agentId |] when agentId <> "" ->
                        result {
                            let! pane = Pane.create pane
                            let! agentId = AgentId.create agentId
                            return (pane, agentId, None)
                        }
                        |> Result.toOption
                    | _ -> None)
                |> List.ofSeq
