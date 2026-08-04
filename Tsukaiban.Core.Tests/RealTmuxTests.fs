/// The only tests that drive the real tmux binary. Everything else fakes ITmux,
/// which is exactly why the argument-passing bug in RealTmux.Run (a concatenated
/// Arguments string re-split by the argv parser, collapsing "/model opus" into
/// "/modelopus") was invisible to the suite.
///
/// Each test owns a throwaway detached session running `cat`, which echoes what
/// we type so capture-pane can read it back. Teardown sends C-d: cat exits, the
/// last pane closes, and the session disappears on its own — no kill-session.
module Tsukaiban.Core.RealTmuxTests

open System
open System.Diagnostics
open Xunit
open Tsukaiban.Core

module private Result =
    let inline get (r: Result<'a, 'b>) =
        match r with
        | Ok a -> a
        | Error b -> failwith (sprintf "%A" b)

/// Setup-side tmux calls, deliberately not routed through the type under test.
let private tmuxCli (args: string list) : string =
    let psi =
        ProcessStartInfo(FileName = "tmux", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)

    for a in args do
        psi.ArgumentList.Add a

    use proc = Process.Start psi
    let out = proc.StandardOutput.ReadToEnd()
    let err = proc.StandardError.ReadToEnd()

    if not (proc.WaitForExit 10_000) then
        failwith $"setup tmux timed out: %A{args}"

    if proc.ExitCode <> 0 then
        failwith $"setup tmux failed (%d{proc.ExitCode}): %s{err.Trim()}"

    out.TrimEnd('\n')

/// Wide enough that a long literal occupies one unwrapped line, so capture-pane
/// hands it back in one piece.
type private Scratch() =
    let session = $"tsukaiban-rt-{Guid.NewGuid():N}"

    do tmuxCli [ "new-session"; "-d"; "-s"; session; "-x"; "999"; "-y"; "40"; "cat" ] |> ignore

    let target =
        tmuxCli [ "display-message"; "-t"; session; "-p"; "#{session_name}:#{window_index}.#{pane_index}" ]

    member _.Session = session
    member _.Target = target
    member _.Pane = Pane.create target |> Result.get

    member _.SetOption(name: string, value: string) =
        tmuxCli [ "set-option"; "-p"; "-t"; target; name; value ] |> ignore

    /// cat echoes typed input; give the tty a moment to render it.
    member this.Capture(tmux: ITmux) =
        Threading.Thread.Sleep 400
        tmux.CapturePane this.Pane |> Result.get

    interface IDisposable with
        member _.Dispose() =
            try
                // C-d only signals EOF at the start of a line, and the test has
                // typically typed a literal with no Enter — so clear the pending
                // line first (C-u, then Enter) or cat keeps running and the
                // session leaks.
                for key in [ "C-u"; "Enter"; "C-d" ] do
                    tmuxCli [ "send-keys"; "-t"; target; key ] |> ignore

                // cat sees EOF, exits, and tmux tears the session down.
                let deadline = DateTime.UtcNow.AddSeconds 5.0

                let rec wait () =
                    let psi =
                        ProcessStartInfo(
                            FileName = "tmux",
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false
                        )

                    for a in [ "has-session"; "-t"; session ] do
                        psi.ArgumentList.Add a

                    use proc = Process.Start psi
                    proc.WaitForExit 5_000 |> ignore

                    if proc.ExitCode = 0 && DateTime.UtcNow < deadline then
                        Threading.Thread.Sleep 100
                        wait ()

                wait ()
            with _ ->
                ()

let private realTmux () = RealTmux() :> ITmux

let private collecting () =
    let warnings = ResizeArray<string>()
    RealTmux(onWarn = warnings.Add) :> ITmux, warnings

// ---------------------------------------------------------------------------
// Argument passing — one tmux argument per list element, never re-split
// ---------------------------------------------------------------------------

[<Fact>]
let ``a multi-word literal keeps its spaces`` () =
    use s = new Scratch()
    let tmux = realTmux ()

    // send-keys -l joins its key arguments with no separator, so a literal that
    // gets re-split by the argv parser arrives as "/modelopus".
    tmux.SendLiteral(s.Pane, "/model opus") |> Result.get

    let captured = s.Capture tmux
    Assert.Contains("/model opus", captured)
    Assert.DoesNotContain("/modelopus", captured)

[<Fact>]
let ``the claude startup prompt survives verbatim`` () =
    use s = new Scratch()
    let tmux = realTmux ()
    let prompt = Delivery.StartupPromptText(AgentId.create "ashigaru1" |> Result.get, Claude)

    tmux.SendLiteral(s.Pane, prompt) |> Result.get

    Assert.Contains(prompt, s.Capture tmux)

[<Fact>]
let ``the codex startup prompt survives verbatim`` () =
    use s = new Scratch()
    let tmux = realTmux ()
    let prompt = Delivery.StartupPromptText(AgentId.create "ashigaru1" |> Result.get, Codex)

    tmux.SendLiteral(s.Pane, prompt) |> Result.get

    Assert.Contains(prompt, s.Capture tmux)

[<Fact>]
let ``japanese text with spaces survives verbatim`` () =
    use s = new Scratch()
    let tmux = realTmux ()
    let text = "[auto-recovery] /clear 後の再着手通知。assigned タスクを 即時 再開せよ。"

    tmux.SendLiteral(s.Pane, text) |> Result.get

    Assert.Contains(text, s.Capture tmux)

[<Fact>]
let ``quotes and backslashes are not reinterpreted`` () =
    use s = new Scratch()
    let tmux = realTmux ()
    let text = """say "hi there" \n not a newline"""

    tmux.SendLiteral(s.Pane, text) |> Result.get

    Assert.Contains(text, s.Capture tmux)

// ---------------------------------------------------------------------------
// Pane options and the registry sweep
// ---------------------------------------------------------------------------

[<Fact>]
let ``GetPaneOption reads back a pane-scoped option`` () =
    use s = new Scratch()
    let tmux = realTmux ()
    s.SetOption("@agent_id", "ashigaru1")

    Assert.Equal(Some "ashigaru1", tmux.GetPaneOption(s.Pane, "@agent_id"))
    Assert.Equal(None, tmux.GetPaneOption(s.Pane, "@agent_cli"))

[<Fact>]
let ``ListAgentPanes finds a tagged pane with its cli`` () =
    use s = new Scratch()
    let tmux, warnings = collecting ()
    s.SetOption("@agent_id", "ashigaru1")
    s.SetOption("@agent_cli", "codex")

    let found =
        tmux.ListAgentPanes()
        |> List.filter (fun (p, _, _) -> Pane.value p = s.Target)

    Assert.Equal(1, List.length found)
    let _, agent, cli = List.head found
    Assert.Equal("ashigaru1", AgentId.value agent)
    Assert.Equal(Some Codex, cli)
    // Our own pane must not have produced a warning.
    Assert.DoesNotContain(s.Target, String.Join("\n", warnings))

[<Fact>]
let ``ListAgentPanes reports a dropped pane instead of swallowing it`` () =
    use s = new Scratch()
    let tmux, warnings = collecting ()
    s.SetOption("@agent_id", "bad id!")

    let found =
        tmux.ListAgentPanes()
        |> List.filter (fun (p, _, _) -> Pane.value p = s.Target)

    Assert.Empty(found)
    // Silently dropping it would leave an agent unsupervised with no diagnostic.
    Assert.Contains(s.Target, String.Join("\n", warnings))

[<Fact>]
let ``an untagged pane is neither listed nor warned about`` () =
    use s = new Scratch()
    let tmux, warnings = collecting ()

    let found =
        tmux.ListAgentPanes()
        |> List.filter (fun (p, _, _) -> Pane.value p = s.Target)

    Assert.Empty(found)
    Assert.DoesNotContain(s.Target, String.Join("\n", warnings))

// ---------------------------------------------------------------------------
// Existence / error propagation
// ---------------------------------------------------------------------------

[<Fact>]
let ``PaneExists distinguishes a live pane from a bogus one`` () =
    use s = new Scratch()
    let tmux = realTmux ()

    Assert.True(tmux.PaneExists s.Pane)

    // `display-message -t <unresolvable>` prints the *current* pane and exits 0,
    // so both of these used to answer "yes".
    let bogusPane = Pane.create $"%s{s.Session}:99.99" |> Result.get
    Assert.False(tmux.PaneExists bogusPane)

    let bogusSession = Pane.create "tsukaiban-no-such-session:0.0" |> Result.get
    Assert.False(tmux.PaneExists bogusSession)

[<Fact>]
let ``a failing tmux call becomes an Error, not an exception`` () =
    use s = new Scratch()
    let tmux = realTmux ()
    let bogus = Pane.create "tsukaiban-no-such-session:0.0" |> Result.get

    match tmux.CapturePane bogus with
    | Ok out -> failwith $"expected an error, got: %s{out}"
    | Error e -> Assert.Contains("tmux exited", e)

[<Fact>]
let ``a detached session has no attached client`` () =
    use s = new Scratch()
    let tmux = realTmux ()

    Assert.False(tmux.ClientAttached s.Session)
    // Nobody is looking at a detached pane, so it is never user-facing.
    Assert.False(tmux.IsPaneUserFacing s.Pane)
