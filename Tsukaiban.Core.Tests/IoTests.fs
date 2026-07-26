module Tsukaiban.Core.IoTests

open System
open System.IO
open Xunit
open Tsukaiban.Core

module private Result =
    let inline get (r: Result<'a, 'b>) =
        match r with
        | Ok a -> a
        | Error b -> failwith (sprintf "%A" b)

let private messageId = MessageId.create >> Result.get
let private agentId = AgentId.create >> Result.get
let private sender = Sender.create >> Result.get

let private msg id read =
    { Id = messageId id
      From = sender "karo"
      Content = MessageContent.create "test content"
      Type = MessageType.create "task_assigned"
      Read = MessageRead.create read
      Timestamp = Timestamp.create "2026-07-22T10:00:00" }

/// Disposable temp directory for filesystem tests.
type private TempDir() =
    let path = Path.Combine(Path.GetTempPath(), $"tsukaiban-test-{Guid.NewGuid():N}")
    do Directory.CreateDirectory path |> ignore
    member _.Path = path
    member _.Sub(name: string) = Path.Combine(path, name)

    interface IDisposable with
        member _.Dispose() =
            try
                Directory.Delete(path, recursive = true)
            with _ ->
                ()

// ---------------------------------------------------------------------------
// Config (env > file > defaults)
// ---------------------------------------------------------------------------

module ConfigTests =

    let noEnv: string -> string option = fun _ -> None

    [<Fact>]
    let ``defaults apply when nothing is set`` () =
        let cfg, warnings = TsukaibanConfig.loadFrom None noEnv
        Assert.Equal(TsukaibanConfig.defaults, cfg)
        Assert.Empty(warnings)

    [<Fact>]
    let ``file overrides defaults`` () =
        let yaml = "ESCALATE_PHASE1: 60\nIDLE_FLAG_DIR: /var/run/shogun\nASW_FINAL_ESCALATION_ONLY: true\n"
        let cfg, warnings = TsukaibanConfig.loadFrom (Some yaml) noEnv
        Assert.Equal(60, cfg.EscalatePhase1)
        Assert.Equal("/var/run/shogun", cfg.IdleFlagDir)
        Assert.True(cfg.FinalEscalationOnly)
        Assert.Equal(240, cfg.EscalatePhase2)
        Assert.Empty(warnings)

    [<Fact>]
    let ``env beats file`` () =
        let yaml = "ESCALATE_PHASE1: 60\n"
        let env name = if name = "ESCALATE_PHASE1" then Some "90" else None
        let cfg, _ = TsukaibanConfig.loadFrom (Some yaml) env
        Assert.Equal(90, cfg.EscalatePhase1)

    [<Fact>]
    let ``legacy 1 and 0 parse as booleans`` () =
        let env name =
            match name with
            | "ASW_DISABLE_ESCALATION" -> Some "1"
            | "ASW_NO_IDLE_FULL_READ" -> Some "0"
            | _ -> None

        let cfg, _ = TsukaibanConfig.loadFrom None env
        Assert.True(cfg.DisableEscalation)
        Assert.False(cfg.NoIdleFullRead)

    [<Fact>]
    let ``malformed value falls back with a warning`` () =
        let env name = if name = "ESCALATE_PHASE2" then Some "soon" else None
        let cfg, warnings = TsukaibanConfig.loadFrom None env
        Assert.Equal(240, cfg.EscalatePhase2)
        Assert.Single(warnings) |> ignore

    [<Fact>]
    let ``malformed config file degrades to defaults with a warning`` () =
        let cfg, warnings = TsukaibanConfig.loadFrom (Some "{{{not yaml") noEnv
        Assert.Equal(TsukaibanConfig.defaults, cfg)
        Assert.Single(warnings) |> ignore

// ---------------------------------------------------------------------------
// State store (JSON snapshot, YAML-is-authority degradation)
// ---------------------------------------------------------------------------

module StateStoreTests =

    let t0 = DateTimeOffset(2026, 7, 22, 10, 0, 0, TimeSpan.FromHours 9.0)

    let sample =
        Map.ofList
            [ "karo", PersistedAgentState.initial
              "metsuke",
              { Escalation =
                  { FirstUnreadSeen = Some t0
                    LastResetSentAt = Some(t0.AddSeconds 300.0)
                    NewContextSent = true
                    MetsukeTriggerId = Some <| messageId "msg_r1" }
                Throttle = Some { LastCount = 3; SentAt = t0 } } ]

    [<Fact>]
    let ``round-trips all fields`` () =
        use dir = new TempDir()
        let path = dir.Sub "tsukaiban.json"

        match StateStore.save path sample with
        | Error e -> failwith e
        | Ok() ->
            let loaded = StateStore.load path
            Assert.True(loaded.IsOk)
            Assert.Equal<Map<_, _>>(sample, loaded |> Result.get)

    [<Fact>]
    let ``missing file loads as empty without warning`` () =
        use dir = new TempDir()
        let loaded = StateStore.load (dir.Sub "absent.json")
        Assert.True(loaded.IsOk)
        Assert.True(Map.isEmpty (loaded |> Result.get))

    [<Fact>]
    let ``corrupt file degrades to empty with warning`` () =
        use dir = new TempDir()
        let path = dir.Sub "corrupt.json"
        File.WriteAllText(path, "{ not json !!")
        let res = StateStore.load path
        Assert.True(res.IsError)

// ---------------------------------------------------------------------------
// Spool collect-and-merge (filesystem end-to-end)
// ---------------------------------------------------------------------------

module SpoolIoTests =

    let private writeSpoolMapping (spoolDir: string) (id: string) (read: bool) =
        Directory.CreateDirectory spoolDir |> ignore

        let yaml =
            $"content: test content\nfrom: karo\nid: {id}\nread: {(string read).ToLowerInvariant()}\ntimestamp: '2026-07-22T10:00:00'\ntype: task_assigned\n"

        File.WriteAllText(Path.Combine(spoolDir, $"{id}.yaml"), yaml)

    [<Fact>]
    let ``missing inbox is initialized with the legacy empty shape`` () =
        use dir = new TempDir()
        let inbox = dir.Sub "inbox.yaml"

        match SpoolIo.mergeSpool (dir.Sub "spool") inbox with
        | Error e -> failwith e
        | Ok outcome ->
            Assert.Equal(0, outcome.TotalMessages)
            Assert.Equal("messages: []", (File.ReadAllText inbox).Trim())

    [<Fact>]
    let ``spool messages are merged and files deleted`` () =
        use dir = new TempDir()
        let spool = dir.Sub "spool"
        let inbox = dir.Sub "inbox.yaml"
        writeSpoolMapping spool "msg_20260722_100001_aaaaaaaa" false
        writeSpoolMapping spool "msg_20260722_100002_bbbbbbbb" false

        match SpoolIo.mergeSpool spool inbox with
        | Error e -> failwith e
        | Ok outcome ->
            Assert.Equal(2, List.length outcome.AcceptedIds)
            Assert.Empty(Directory.GetFiles(spool, "*.yaml"))

            match InboxYaml.parse (File.ReadAllText inbox) with
            | Ok messages ->
                Assert.Equal<MessageId list>(
                    [ "msg_20260722_100001_aaaaaaaa"; "msg_20260722_100002_bbbbbbbb" ] |> List.map messageId,
                    messages |> List.map _.Id
                )
            | Error e -> failwith e

    [<Fact>]
    let ``replaying the same spool file is idempotent`` () =
        use dir = new TempDir()
        let spool = dir.Sub "spool"
        let inbox = dir.Sub "inbox.yaml"

        writeSpoolMapping spool "msg_dup" false
        SpoolIo.mergeSpool spool inbox |> ignore
        writeSpoolMapping spool "msg_dup" false

        match SpoolIo.mergeSpool spool inbox with
        | Error e -> failwith e
        | Ok outcome ->
            Assert.Empty(outcome.AcceptedIds)
            Assert.Equal<MessageId list>([ messageId "msg_dup" ], outcome.DuplicateIds)
            Assert.Equal(1, outcome.TotalMessages)

    [<Fact>]
    let ``malformed spool files are quarantined not retried`` () =
        use dir = new TempDir()
        let spool = dir.Sub "spool"
        let inbox = dir.Sub "inbox.yaml"
        Directory.CreateDirectory spool |> ignore
        File.WriteAllText(Path.Combine(spool, "broken.yaml"), "content: no id here\n")
        writeSpoolMapping spool "msg_good" false

        match SpoolIo.mergeSpool spool inbox with
        | Error e -> failwith e
        | Ok outcome ->
            Assert.Equal<MessageId list>([ messageId "msg_good" ], outcome.AcceptedIds)
            Assert.Single(outcome.MalformedFiles) |> ignore
            Assert.True(File.Exists(Path.Combine(spool, "malformed", "broken.yaml")))
            Assert.Empty(Directory.GetFiles(spool, "*.yaml"))

    [<Fact>]
    let ``a corrupt inbox aborts the pass and keeps spool files`` () =
        use dir = new TempDir()
        let spool = dir.Sub "spool"
        let inbox = dir.Sub "inbox.yaml"
        File.WriteAllText(inbox, "messages: [ {{{ broken\n")
        writeSpoolMapping spool "msg_kept" false

        match SpoolIo.mergeSpool spool inbox with
        | Ok _ -> failwith "expected failure on corrupt inbox"
        | Error _ ->
            Assert.Single(Directory.GetFiles(spool, "*.yaml")) |> ignore
            Assert.Equal("messages: [ {{{ broken\n", File.ReadAllText inbox)

    [<Fact>]
    let ``existing read messages are preserved across a merge`` () =
        use dir = new TempDir()
        let spool = dir.Sub "spool"
        let inbox = dir.Sub "inbox.yaml"
        File.WriteAllText(inbox, InboxYaml.serialize [ msg "msg_old" true ])
        writeSpoolMapping spool "msg_new" false

        match SpoolIo.mergeSpool spool inbox with
        | Error e -> failwith e
        | Ok _ ->
            match InboxYaml.parse (File.ReadAllText inbox) with
            | Ok messages -> Assert.Equal<MessageId list>([ "msg_old"; "msg_new" ] |> List.map messageId, messages |> List.map (fun m -> m.Id))
            | Error e -> failwith e

// ---------------------------------------------------------------------------
// Idle / heartbeat flags
// ---------------------------------------------------------------------------

module IdleFlagTests =

    [<Fact>]
    let ``idle flag present means idle`` () =
        use dir = new TempDir()
        let a = agentId "ashigaru1"
        Assert.False(IdleFlags.isIdle dir.Path a)

        match IdleFlags.touchIdle dir.Path a with
        | Error e -> failwith e
        | Ok() -> Assert.True(IdleFlags.isIdle dir.Path a)

    [<Fact>]
    let ``flag paths follow the legacy naming contract`` () =
        let a = agentId "gunshi"
        Assert.EndsWith("shogun_idle_gunshi", IdleFlags.idleFlagPath "/tmp" a)
        Assert.EndsWith("shogun_heartbeat_gunshi", IdleFlags.heartbeatPath "/tmp" a)

    [<Fact>]
    let ``heartbeat freshness follows mtime`` () =
        use dir = new TempDir()
        let a = agentId "ashigaru2"
        let now = DateTimeOffset.UtcNow
        Assert.False(IdleFlags.heartbeatFresh dir.Path a now 180)

        File.WriteAllText(IdleFlags.heartbeatPath dir.Path a, "")
        Assert.True(IdleFlags.heartbeatFresh dir.Path a now 180)
        Assert.False(IdleFlags.heartbeatFresh dir.Path a (now.AddSeconds 181.0) 180)

// ---------------------------------------------------------------------------
// Atomic file writes
// ---------------------------------------------------------------------------

module AtomicFileTests =

    [<Fact>]
    let ``creates parent directories and leaves no tmp files`` () =
        use dir = new TempDir()
        let path = Path.Combine(dir.Sub "nested", "deep", "file.txt")

        match AtomicFile.writeAllText path "hello" with
        | Error e -> failwith e
        | Ok() ->
            Assert.Equal("hello", File.ReadAllText path)
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName path)) |> ignore

    [<Fact>]
    let ``overwrites an existing file`` () =
        use dir = new TempDir()
        let path = dir.Sub "f.txt"
        AtomicFile.writeAllText path "one" |> ignore
        AtomicFile.writeAllText path "two" |> ignore
        Assert.Equal("two", File.ReadAllText path)
