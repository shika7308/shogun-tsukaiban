namespace Tsukaiban.Core

open System
open System.Diagnostics

/// The tmux surface the daemon needs, abstracted for fake-based scenario tests
/// (v1-spec §9 layer 2). Command sequencing (text/Enter separation, capture
/// verification, retries) lives above this interface.
type ITmux =
    /// send-keys -l: literal text, no key-name interpretation.
    abstract SendLiteral: pane: string * text: string -> Result<unit, string>
    /// send-keys with a key name (Enter, Escape, C-u, C-c, ...).
    abstract SendKey: pane: string * key: string -> Result<unit, string>
    abstract CapturePane: pane: string -> Result<string, string>
    abstract PaneExists: pane: string -> bool
    /// Pane-scoped tmux option, e.g. @agent_cli / @agent_id.
    abstract GetPaneOption: pane: string * name: string -> string option
    /// Any client attached to the given session (shogun-presence input).
    abstract ClientAttached: session: string -> bool

/// Real tmux via the CLI. Every invocation is bounded by a hard timeout —
/// the legacy `timeout 5 tmux ...` hang protection.
type RealTmux(?timeoutMs: int) =
    let timeoutMs = defaultArg timeoutMs 5000

    member private _.Run(args: string list) : Result<string, string> =
        try
            let psi = ProcessStartInfo(FileName = "tmux")
            args |> List.iter psi.ArgumentList.Add
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false

            use proc = Process.Start psi
            let stdout = proc.StandardOutput.ReadToEndAsync()
            let stderr = proc.StandardError.ReadToEndAsync()

            if not (proc.WaitForExit timeoutMs) then
                try
                    proc.Kill(entireProcessTree = true)
                with _ ->
                    ()

                Error $"tmux timed out after %d{timeoutMs}ms: %s{String.Join(' ', args)}"
            elif proc.ExitCode <> 0 then
                Error $"tmux exited %d{proc.ExitCode}: %s{stderr.Result.Trim()}"
            else
                Ok stdout.Result
        with ex ->
            Error $"tmux invocation failed: %s{ex.Message}"

    interface ITmux with
        member this.SendLiteral(pane, text) =
            this.Run [ "send-keys"; "-t"; pane; "-l"; text ] |> Result.map ignore

        member this.SendKey(pane, key) =
            this.Run [ "send-keys"; "-t"; pane; key ] |> Result.map ignore

        member this.CapturePane(pane) = this.Run [ "capture-pane"; "-t"; pane; "-p" ]

        member this.PaneExists(pane) =
            match this.Run [ "display-message"; "-t"; pane; "-p"; "#{pane_id}" ] with
            | Ok _ -> true
            | Error _ -> false

        member this.GetPaneOption(pane, name) =
            match this.Run [ "show-options"; "-p"; "-t"; pane; "-v"; name ] with
            | Ok v when not (String.IsNullOrWhiteSpace v) -> Some(v.Trim())
            | _ -> None

        member this.ClientAttached(session) =
            match this.Run [ "list-clients"; "-t"; session ] with
            | Ok out -> not (String.IsNullOrWhiteSpace out)
            | Error _ -> false
