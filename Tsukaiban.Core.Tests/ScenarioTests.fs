module Tsukaiban.Core.ScenarioTests

open System
open System.IO
open System.Threading.Tasks
open Xunit
open Tsukaiban.Core

/// Records every send instead of touching tmux. Panes always exist; no human
/// is attached unless configured.
type FakeTmux() =
    member val Sends = ResizeArray<string * string>() with get
    member val UserFacingPanes: Set<string> = Set.empty with get, set
    member val CaptureContent = "" with get, set

    interface ITmux with
        member this.SendLiteral(pane, text) =
            this.Sends.Add(Pane.value pane, $"literal:{text}")
            Ok()

        member this.SendKey(pane, key) =
            this.Sends.Add(Pane.value pane, $"key:{key}")
            Ok()

        member this.CapturePane(_) = Ok this.CaptureContent
        member _.PaneExists(_) = true
        member _.GetPaneOption(_, _) = None
        member _.ClientAttached(_) = false
        member this.IsPaneUserFacing(pane) = Set.contains (Pane.value pane) this.UserFacingPanes
        member _.ListAgentPanes() = []

type private TempRepo() =
    let root = Path.Combine(Path.GetTempPath(), $"tsukaiban-scenario-{Guid.NewGuid():N}")
    do Directory.CreateDirectory root |> ignore
    member _.Root = root
    member _.Paths = RepoPaths.ofRoot root

    interface IDisposable with
        member _.Dispose() =
            try
                Directory.Delete(root, recursive = true)
            with _ ->
                ()

module private Result =
    let inline get (r: Result<'a, 'b>) =
        match r with
        | Ok a -> a
        | Error b -> failwith (sprintf "%A" b)

let private messageId = MessageId.create >> Result.get
let private agentId = AgentId.create >> Result.get
let private sender = Sender.create >> Result.get

let private msg id msgType read =
    { Id = messageId id
      From = sender "karo"
      Content = MessageContent.create "content"
      Type = MessageType.create msgType
      Read = MessageRead.create read
      Timestamp = Timestamp.create "2026-07-22T10:00:00" }

let private nullStdout: string -> unit = fun _ -> ()

let private instantDelay: int -> Task = fun _ -> Task.CompletedTask

type private World(repo: TempRepo) =
    let tmux = FakeTmux()
    let logger = Logger(Path.Combine(repo.Root, "logs", "t.jsonl"), stdout = nullStdout)
    let cfg = { TsukaibanConfig.defaults with IdleFlagDir = Path.Combine(repo.Root, "flags") }
    let delivery = Delivery(tmux, logger, instantDelay)
    let cycle = AgentCycle(cfg, repo.Paths, tmux, logger, delivery, instantDelay)
    let states = StateManager(repo.Paths.StateFile, logger)

    member _.Tmux = tmux
    member _.Cfg = cfg
    member _.Cycle = cycle
    member _.States = states

    member _.WriteInbox(a: AgentId, messages) =
        let path = RepoPaths.inboxPath repo.Paths a
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, InboxYaml.serialize messages)

    /// The real write path: senders drop a spool file, the cycle merges it.
    /// WriteInbox skips that step, so only this exercises the merge branch.
    member _.WriteSpool(a: AgentId, message: Message) =
        let dir = RepoPaths.spoolDir repo.Paths a
        Directory.CreateDirectory dir |> ignore
        let file = Path.Combine(dir, $"%s{MessageId.value message.Id}.yaml")
        // Hand-written in the shape inbox_write.sh emits, not via our own
        // serializer — the fixture is the external contract, not a round-trip.
        File.WriteAllText(
            file,
            $"id: %s{MessageId.value message.Id}\n"
            + $"from: %s{Sender.value message.From}\n"
            + $"content: %s{MessageContent.value message.Content}\n"
            + $"type: %s{MessageType.value message.Type}\n"
            + $"read: %b{MessageRead.value message.Read}\n"
            + $"timestamp: '%s{Timestamp.value message.Timestamp}'\n"
        )

    member _.ReadInbox(a: AgentId) =
        match InboxYaml.parse (File.ReadAllText(RepoPaths.inboxPath repo.Paths a)) with
        | Ok m -> m
        | Error e -> failwith e

    member _.MakeIdle(a: AgentId) =
        IdleFlags.touchIdle cfg.IdleFlagDir a |> ignore

let private t0 = DateTimeOffset(2026, 7, 22, 10, 0, 0, TimeSpan.FromHours 9.0)

let private ctx name pane cli mode =
    { Agent = agentId name
      Pane = Pane.create pane |> Result.get
      Cli = cli
      Mode = mode }

[<Fact>]
let ``shadow mode never touches tmux`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru1"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_m1" "other_info" false ])

        do! w.Cycle.Run(ctx "ashigaru1" "multiagent:0.1" Claude Shadow, t0, w.States)

        Assert.Empty(w.Tmux.Sends)
    }

[<Fact>]
let ``live idle agent with unread gets the inboxN nudge`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru1"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_m1" "other_info" false; msg "msg_m2" "other_info" false ])

        do! w.Cycle.Run(ctx "ashigaru1" "multiagent:0.1" Claude Live, t0, w.States)

        let literals = w.Tmux.Sends |> Seq.filter (fun (_, s) -> s.StartsWith "literal:") |> List.ofSeq
        Assert.Equal<(string * string) list>([ "multiagent:0.1", "literal:inbox2" ], literals)
    }

[<Fact>]
let ``a spool-delivered message is nudged in the same cycle`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru1"
        w.MakeIdle a
        w.WriteSpool(a, msg "msg_m1" "other_info" false)

        do! w.Cycle.Run(ctx "ashigaru1" "multiagent:0.1" Claude Live, t0, w.States)

        // The merge accepting an id must not short-circuit the rest of the
        // cycle — delivery happens now, not on some later tick.
        let literals = w.Tmux.Sends |> Seq.filter (fun (_, s) -> s.StartsWith "literal:") |> List.ofSeq
        Assert.Equal<(string * string) list>([ "multiagent:0.1", "literal:inbox1" ], literals)
    }

[<Fact>]
let ``a spool-delivered clear_command is executed in the same cycle`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru1"
        w.MakeIdle a
        w.WriteSpool(a, msg "msg_s1" "clear_command" false)

        do! w.Cycle.Run(ctx "ashigaru1" "multiagent:0.1" Claude Live, t0, w.States)

        Assert.Contains(("multiagent:0.1", "literal:/clear"), w.Tmux.Sends)
    }

[<Fact>]
let ``busy agent gets nothing and the timer survives`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru1"
        // no idle flag = busy (claude contract)
        w.WriteInbox(a, [ msg "msg_m1" "other_info" false ])

        do! w.Cycle.Run(ctx "ashigaru1" "multiagent:0.1" Claude Live, t0, w.States)

        Assert.Empty(w.Tmux.Sends)
    }

[<Fact>]
let ``work trigger sends one context reset and only one`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru1"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_m1" "task_assigned" false ])
        let c = ctx "ashigaru1" "multiagent:0.1" Claude Live

        do! w.Cycle.Run(c, t0, w.States)

        let resets =
            w.Tmux.Sends |> Seq.filter (fun (_, s) -> s = "literal:/clear") |> Seq.length

        Assert.Equal(1, resets)

        // Second cycle: NewContextSent is latched, and the pane is force-busy
        // for 30s after the reset — no second /clear, no nudge into the reset.
        w.Tmux.Sends.Clear()
        do! w.Cycle.Run(c, t0.AddSeconds 5.0, w.States)
        Assert.Empty(w.Tmux.Sends)
    }

[<Fact>]
let ``karo never receives an automatic context reset`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "karo"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_m1" "task_assigned" false ])

        do! w.Cycle.Run(ctx "karo" "multiagent:0.0" Claude Live, t0, w.States)

        let sent = w.Tmux.Sends |> Seq.map snd |> List.ofSeq
        Assert.DoesNotContain("literal:/clear", sent)
        Assert.Contains("literal:inbox1", sent)
    }

[<Fact>]
let ``special clear command executes and is consumed`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru2"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_s1" "clear_command" false ])

        do! w.Cycle.Run(ctx "ashigaru2" "multiagent:0.2" Claude Live, t0, w.States)

        Assert.Contains(("multiagent:0.2", "literal:/clear"), w.Tmux.Sends)
        let after = w.ReadInbox a
        Assert.True((after |> List.find (fun m -> m.Id = messageId "msg_s1")).Read.IsRead)
    }

[<Fact>]
let ``shadow mode leaves specials unconsumed for the legacy watcher`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru2"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_s1" "clear_command" false ])

        do! w.Cycle.Run(ctx "ashigaru2" "multiagent:0.2" Claude Shadow, t0, w.States)

        Assert.Empty(w.Tmux.Sends)
        let after = w.ReadInbox a
        Assert.False((after |> List.find (fun m -> m.Id = messageId "msg_s1")).Read.IsRead)
    }

[<Fact>]
let ``nudge defers while a human is looking at the pane`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru1"
        w.MakeIdle a
        w.Tmux.UserFacingPanes <- Set.ofList [ "multiagent:0.1" ]
        w.WriteInbox(a, [ msg "msg_m1" "other_info" false ])

        do! w.Cycle.Run(ctx "ashigaru1" "multiagent:0.1" Claude Live, t0, w.States)

        Assert.Empty(w.Tmux.Sends)
    }

[<Fact>]
let ``metsuke report trigger latches rc1 and releases on read`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "metsuke"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_r1" "report_received" false ])
        let c = ctx "metsuke" "multiagent:0.7" Claude Live

        // Trigger: context reset goes out, r1 recorded as the RC-1 trigger id.
        do! w.Cycle.Run(c, t0, w.States)
        Assert.Contains(("multiagent:0.7", "literal:/clear"), w.Tmux.Sends)
        Assert.Equal(Some <| messageId "msg_r1", (w.States.Get a).Escalation.MetsukeTriggerId)
        Assert.True((w.States.Get a).Escalation.NewContextSent)

        // metsuke reads r1 (QC done) → latch releases → a new report triggers again.
        w.WriteInbox(a, [ msg "msg_r1" "report_received" true; msg "msg_r2" "report_received" false ])
        w.MakeIdle a
        w.Tmux.Sends.Clear()
        do! w.Cycle.Run(c, t0.AddSeconds 60.0, w.States)

        Assert.Contains(("multiagent:0.7", "literal:/clear"), w.Tmux.Sends)
        Assert.Equal(Some <| messageId "msg_r2", (w.States.Get a).Escalation.MetsukeTriggerId)
    }

[<Fact>]
let ``unread cleared resets the escalation timer`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "gunshi"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_m1" "other_info" false ])
        let c = ctx "gunshi" "multiagent:0.8" Claude Live

        do! w.Cycle.Run(c, t0, w.States)
        Assert.True((w.States.Get a).Escalation.FirstUnreadSeen.IsSome)

        w.WriteInbox(a, [ msg "msg_m1" "other_info" true ])
        do! w.Cycle.Run(c, t0.AddSeconds 30.0, w.States)
        Assert.True((w.States.Get a).Escalation.FirstUnreadSeen.IsNone)
    }

[<Fact>]
let ``live context reset is followed by startup prompt and auto-recovery hint`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru1"
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_m1" "task_assigned" false ])

        do! w.Cycle.Run(ctx "ashigaru1" "multiagent:0.1" Claude Live, t0, w.States)

        let sends = w.Tmux.Sends |> Seq.map snd |> List.ofSeq
        Assert.Contains("literal:/clear", sends)
        Assert.Contains(sends, fun s -> s.StartsWith "literal:Session Start")

        let hints =
            w.ReadInbox a
            |> List.filter (fun m -> m.From = sender "inbox_watcher" && (m.Content |> MessageContent.value).Contains "[auto-recovery]")

        Assert.Single(hints) |> ignore
        Assert.True(hints.Head.Read.IsUnread)
    }

[<Fact>]
let ``auto-recovery hint is not duplicated while one is pending`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "metsuke"
        let c = ctx "metsuke" "multiagent:0.7" Claude Live
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_r1" "report_received" false ])

        do! w.Cycle.Run(c, t0, w.States)
        // RC-1 latch released, second trigger while the first hint is unread.
        let withHint = w.ReadInbox a
        w.WriteInbox(a, (withHint |> List.map (fun m -> if m.Id |> MessageId.value = "msg_r1" then { m with Read = MessageRead.create true } else m)) @ [ msg "msg_r2" "report_received" false ])
        w.MakeIdle a
        do! w.Cycle.Run(c, t0.AddSeconds 60.0, w.States)

        let hints =
            w.ReadInbox a
            |> List.filter (fun m -> m.From = sender "inbox_watcher" && (m.Content |> MessageContent.value).Contains "[auto-recovery]" && m.Read.IsUnread)

        Assert.Single(hints) |> ignore
    }

[<Fact>]
let ``auto-recovery is skipped when karo cancelled the task`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru3"
        Directory.CreateDirectory(Path.Combine(repo.Root, "queue", "tasks")) |> ignore
        File.WriteAllText(Path.Combine(repo.Root, "queue", "tasks", "ashigaru3.yaml"), "status: cancelled\n")
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_s1" "clear_command" false ])

        do! w.Cycle.Run(ctx "ashigaru3" "multiagent:0.3" Claude Live, t0, w.States)

        let hints =
            w.ReadInbox a |> List.filter (fun m -> (m.Content |> MessageContent.value).Contains "[auto-recovery]")

        Assert.Empty(hints)
    }

[<Fact>]
let ``stale busy without heartbeat forces the idle flag and the nudge goes out`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru4"
        let c = ctx "ashigaru4" "multiagent:0.4" Claude Live
        // busy (no idle flag), unread pending; first cycle stamps the timer.
        w.WriteInbox(a, [ msg "msg_m1" "other_info" false ])
        do! w.Cycle.Run(c, t0, w.States)
        Assert.Empty(w.Tmux.Sends)

        // 700s later: over the 600s ceiling, no heartbeat → forced idle. The
        // preserved timer puts the ladder at Phase3, so a context reset fires.
        do! w.Cycle.Run(c, t0.AddSeconds 700.0, w.States)

        Assert.True(IdleFlags.isIdle w.Cfg.IdleFlagDir a)
        Assert.Contains(("multiagent:0.4", "literal:/clear"), w.Tmux.Sends)
    }

[<Fact>]
let ``fresh heartbeat protects a long-running agent from forced idle`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru5"
        let c = ctx "ashigaru5" "multiagent:0.5" Claude Live
        w.WriteInbox(a, [ msg "msg_m1" "other_info" false ])
        do! w.Cycle.Run(c, t0, w.States)

        // Heartbeat fresh relative to wall clock (file mtime is real).
        Directory.CreateDirectory w.Cfg.IdleFlagDir |> ignore
        File.WriteAllText(IdleFlags.heartbeatPath w.Cfg.IdleFlagDir a, "")
        do! w.Cycle.Run(c, DateTimeOffset.Now, w.States)

        Assert.False(IdleFlags.isIdle w.Cfg.IdleFlagDir a)
        Assert.Empty(w.Tmux.Sends)
    }

[<Fact>]
let ``shadow nudge decisions latch the throttle like live sends`` () : Task =
    task {
        use repo = new TempRepo()
        let w = World repo
        let a = agentId "ashigaru6"
        let c = ctx "ashigaru6" "multiagent:0.6" Claude Shadow
        w.MakeIdle a
        w.WriteInbox(a, [ msg "msg_m1" "other_info" false ])

        do! w.Cycle.Run(c, t0, w.States)
        Assert.True((w.States.Get a).Throttle.IsSome)
        Assert.Equal(1, (w.States.Get a).Throttle.Value.LastCount)
    }

[<Fact>]
let ``delivery refuses cli command injection into the shogun pane`` () : Task =
    task {
        // CommandTarget's type-level invariant moved here: Delivery is the
        // single chokepoint that refuses CLI commands aimed at shogun.
        use repo = new TempRepo()
        let tmux = FakeTmux()
        let logger = Logger(Path.Combine(repo.Root, "logs", "t.jsonl"), stdout = nullStdout)
        let delivery = Delivery(tmux, logger, instantDelay)
        let shogun = { Sendee.Id = agentId "shogun"; Pane = Pane.create "shogun:0.0" |> Result.get }

        let! reset = delivery.SendContextReset(shogun, Claude)
        let! model = delivery.SendModelSwitch(shogun, Claude, "opus")

        Assert.True(reset.IsError)
        Assert.True(model.IsError)
        Assert.Empty(tmux.Sends)
    }
