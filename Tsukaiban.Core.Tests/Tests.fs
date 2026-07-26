module Tsukaiban.Core.Tests

open System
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

let private msg id msgType read =
    { Id = messageId id
      From = sender "karo"
      Content = MessageContent.create "test content"
      Type = MessageType.create msgType
      Read = MessageRead.create read
      Timestamp = Timestamp.create "2026-07-22T10:00:00" }

let private t0 = DateTimeOffset(2026, 7, 22, 10, 0, 0, TimeSpan.FromHours 9.0)
let private plus (seconds: int) = t0.AddSeconds(float seconds)

// ---------------------------------------------------------------------------
// Domain
// ---------------------------------------------------------------------------

module DomainTests =

    [<Theory>]
    [<InlineData("shogun", "Shogun")>]
    [<InlineData("karo", "Karo")>]
    [<InlineData("gunshi", "Gunshi")>]
    [<InlineData("metsuke", "Metsuke")>]
    [<InlineData("ashigaru1", "Ashigaru")>]
    [<InlineData("ashigaru7", "Ashigaru")>]
    let ``role derives from agent id`` (id: string) (expected: string) =
        Assert.Equal(expected, AgentId.toRole (agentId id) |> string)

    [<Fact>]
    let ``empty agent id is rejected`` () =
        match AgentId.create "  " with
        | Error _ -> ()
        | Ok _ -> failwith "expected rejection"

    [<Theory>]
    [<InlineData("claude", "claude")>]
    [<InlineData("CLAUDE", "claude")>]
    [<InlineData("opencode", "opencode")>]
    [<InlineData("unknown-cli", "codex")>]
    [<InlineData("", "codex")>]
    let ``cli parse falls back to codex-safe`` (raw: string) (expected: string) =
        Assert.Equal(expected, CliType.parse raw |> CliType.name)

    [<Fact>]
    let ``command target cannot be built for shogun pane`` () =
        let t = { Agent = agentId "shogun"; Pane = "shogun:main" }
        Assert.True((CommandTarget.ofNudgeTarget t).IsNone)

    [<Fact>]
    let ``command target is available for every non-shogun agent`` () =
        for name in [ "karo"; "gunshi"; "metsuke"; "ashigaru1" ] do
            let t = { Agent = agentId name; Pane = "multiagent:agents.0" }
            Assert.True((CommandTarget.ofNudgeTarget t).IsSome)

// ---------------------------------------------------------------------------
// Classification
// ---------------------------------------------------------------------------

module ClassificationTests =

    [<Fact>]
    let ``specials are separated and not counted in the nudge count`` () =
        let info =
            Classification.classify
                Ashigaru
                [ msg "msg_m1" "task_assigned" false
                  msg "msg_m2" "clear_command" false
                  msg "msg_m3" "model_switch" false
                  msg "msg_m4" "cli_restart" false
                  msg "msg_m5" "report_received" true ]

        Assert.Equal(1, info.NormalCount)
        Assert.Equal(3, List.length info.Specials)
        Assert.True(info.HasWorkTrigger)

    [<Fact>]
    let ``report_received is a work trigger for metsuke only`` () =
        let messages = [ msg "msg_m1" "report_received" false ]
        Assert.True((Classification.classify Metsuke messages).HasWorkTrigger)
        Assert.False((Classification.classify Ashigaru messages).HasWorkTrigger)
        Assert.False((Classification.classify Karo messages).HasWorkTrigger)

    [<Fact>]
    let ``report ids are oldest first`` () =
        let info =
            Classification.classify
                Metsuke
                [ msg "msg_r1" "report_received" false
                  msg "msg_x" "task_assigned" false
                  msg "msg_r2" "report_received" false ]

        Assert.Equal<MessageId list>([ messageId "msg_r1"; messageId "msg_r2" ], info.ReportIds)

    [<Fact>]
    let ``read messages are ignored entirely`` () =
        let info =
            Classification.classify Ashigaru [ msg "msg_m1" "task_assigned" true; msg "msg_m2" "clear_command" true ]

        Assert.Equal(0, info.NormalCount)
        Assert.Empty(info.Specials)
        Assert.False(info.HasWorkTrigger)

// ---------------------------------------------------------------------------
// Nudge suppression gates
// ---------------------------------------------------------------------------

module NudgeGateTests =

    let baseCtx =
        { UnreadCount = 3
          FinalEscalationOnly = false
          ShogunPresent = false
          SelfWatchActive = false
          AgentBusy = false
          Throttle = None
          Cli = Claude
          Now = t0 }

    [<Fact>]
    let ``all gates open sends inboxN`` () =
        Assert.Equal(SendNudge "inbox3", NudgeGates.decide baseCtx)

    [<Fact>]
    let ``zero unread wins over every other condition`` () =
        let ctx = { baseCtx with UnreadCount = 0; AgentBusy = true; ShogunPresent = true }
        Assert.Equal(Suppress SuppressReason.NoUnread, NudgeGates.decide ctx)

    [<Fact>]
    let ``gate order is final-escalation, shogun-present, self-watch, busy`` () =
        let ctx =
            { baseCtx with
                FinalEscalationOnly = true
                ShogunPresent = true
                SelfWatchActive = true
                AgentBusy = true }

        Assert.Equal(Suppress SuppressReason.FinalEscalationOnly, NudgeGates.decide ctx)
        Assert.Equal(Suppress SuppressReason.ShogunPresent, NudgeGates.decide { ctx with FinalEscalationOnly = false })

        Assert.Equal(
            Suppress SuppressReason.SelfWatchActive,
            NudgeGates.decide
                { ctx with
                    FinalEscalationOnly = false
                    ShogunPresent = false }
        )

        Assert.Equal(
            Suppress SuppressReason.AgentBusy,
            NudgeGates.decide
                { ctx with
                    FinalEscalationOnly = false
                    ShogunPresent = false
                    SelfWatchActive = false }
        )

    [<Fact>]
    let ``same count within 60s is throttled for claude`` () =
        let ctx = { baseCtx with Throttle = Some { LastCount = 3; SentAt = t0.AddSeconds(-30.0) } }
        Assert.Equal(Suppress SuppressReason.Throttled, NudgeGates.decide ctx)

    [<Fact>]
    let ``same count after 60s passes for claude`` () =
        let ctx = { baseCtx with Throttle = Some { LastCount = 3; SentAt = t0.AddSeconds(-61.0) } }
        Assert.Equal(SendNudge "inbox3", NudgeGates.decide ctx)

    [<Fact>]
    let ``codex throttle window is 300s`` () =
        let ctx =
            { baseCtx with
                Cli = Codex
                Throttle = Some { LastCount = 3; SentAt = t0.AddSeconds(-200.0) } }

        Assert.Equal(Suppress SuppressReason.Throttled, NudgeGates.decide ctx)
        Assert.Equal(SendNudge "inbox3", NudgeGates.decide { ctx with Now = plus 301 })

    [<Fact>]
    let ``changed count bypasses the throttle`` () =
        let ctx = { baseCtx with Throttle = Some { LastCount = 2; SentAt = t0.AddSeconds(-5.0) } }
        Assert.Equal(SendNudge "inbox3", NudgeGates.decide ctx)

// ---------------------------------------------------------------------------
// Escalation state machine
// ---------------------------------------------------------------------------

module EscalationTests =

    let cfg = EscalationConfig.defaults

    let input role cli busy now state : Escalation.Input =
        { Role = role
          Cli = cli
          Busy = busy
          Now = now
          State = state
          // Tests that exercise the RC-2 gate override this explicitly.
          MetsukeRc2Eligible = true }

    let started = { EscalationState.initial with FirstUnreadSeen = Some t0 }

    [<Fact>]
    let ``first observation stamps the timer`` () =
        let action, state = Escalation.decide cfg (input Ashigaru Claude false t0 EscalationState.initial)
        Assert.Equal(EscalationAction.NormalNudge, action)
        Assert.Equal(Some t0, state.FirstUnreadSeen)

    [<Fact>]
    let ``phase1 is a normal nudge`` () =
        let action, _ = Escalation.decide cfg (input Ashigaru Claude false (plus 60) started)
        Assert.Equal(EscalationAction.NormalNudge, action)

    [<Fact>]
    let ``phase2 escape only for copilot and kimi`` () =
        let at = plus 180

        for cli, expected in
            [ Claude, EscalationAction.NormalNudge
              Codex, EscalationAction.NormalNudge
              OpenCode, EscalationAction.NormalNudge
              Copilot, EscalationAction.RecoveryNudge
              Kimi, EscalationAction.RecoveryNudge ] do
            let action, _ = Escalation.decide cfg (input Ashigaru cli false at started)
            Assert.Equal(expected, action)

    [<Fact>]
    let ``shogun always gets a plain nudge even on escape-capable cli`` () =
        let action, _ = Escalation.decide cfg (input Shogun Copilot false (plus 180) started)
        Assert.Equal(EscalationAction.NormalNudge, action)

    [<Fact>]
    let ``phase3 sends context reset for ashigaru and metsuke`` () =
        for role in [ Ashigaru; Metsuke ] do
            let action, state = Escalation.decide cfg (input role Claude false (plus 300) started)
            Assert.Equal(EscalationAction.ContextReset, action)
            Assert.Equal(Some(plus 300), state.LastResetSentAt)

    [<Fact>]
    let ``phase3 for metsuke requires rc2 eligibility`` () =
        let action, _ =
            Escalation.decide cfg { input Metsuke Claude false (plus 300) started with MetsukeRc2Eligible = false }

        Assert.Equal(EscalationAction.NormalNudge, action)

    [<Fact>]
    let ``phase3 never resets shogun karo gunshi`` () =
        for role in [ Shogun; Karo; Gunshi ] do
            let action, _ = Escalation.decide cfg (input role Claude false (plus 3000) started)
            Assert.NotEqual(EscalationAction.ContextReset, action)

    [<Fact>]
    let ``phase3 on codex is non-destructive and restarts the ladder`` () =
        let action, state = Escalation.decide cfg (input Ashigaru Codex false (plus 300) started)
        Assert.Equal(EscalationAction.NormalNudge, action)
        Assert.Equal(Some(plus 300), state.FirstUnreadSeen)

    [<Fact>]
    let ``phase3 reset respects the cooldown`` () =
        let state = { started with LastResetSentAt = Some(plus 250) }
        let action, _ = Escalation.decide cfg (input Ashigaru Claude false (plus 300) state)
        Assert.Equal(EscalationAction.NormalNudge, action)

        let action2, _ = Escalation.decide cfg (input Ashigaru Claude false (plus 600) state)
        Assert.Equal(EscalationAction.ContextReset, action2)

    [<Fact>]
    let ``busy halts escalation keeping the timer for claude`` () =
        let action, state = Escalation.decide cfg (input Ashigaru Claude true (plus 300) started)
        Assert.Equal(EscalationAction.Halt "busy", action)
        Assert.Equal(Some t0, state.FirstUnreadSeen)

    [<Fact>]
    let ``busy resets the timer for non-claude clis`` () =
        let _, state = Escalation.decide cfg (input Ashigaru Codex true (plus 300) started)
        Assert.Equal(None, state.FirstUnreadSeen)

    [<Fact>]
    let ``rc1 resets new-context only when the trigger id leaves the unread set`` () =
        let state =
            { EscalationState.initial with
                MetsukeTriggerId = Some <| messageId "msg_r1"
                NewContextSent = true }

        Assert.False(Metsuke.shouldResetNewContext state (Set.ofList [ messageId "msg_r1"; messageId "msg_r2" ]))
        Assert.True(Metsuke.shouldResetNewContext state (Set.ofList [ messageId "msg_r2"; messageId "msg_r3" ]))
        Assert.False(Metsuke.shouldResetNewContext EscalationState.initial Set.empty)

    [<Fact>]
    let ``rc2 requires pending report and latched new-context`` () =
        let latched = { EscalationState.initial with NewContextSent = true }
        Assert.True(Metsuke.rc2Eligible latched true)
        Assert.False(Metsuke.rc2Eligible latched false)
        Assert.False(Metsuke.rc2Eligible EscalationState.initial true)

// ---------------------------------------------------------------------------
// CLI rules table
// ---------------------------------------------------------------------------

module CliRulesTests =

    [<Fact>]
    let ``reset commands match the legacy table`` () =
        Assert.Equal(SlashClear, (CliRules.forCli Claude).Reset)
        Assert.Equal(SlashNew, (CliRules.forCli Codex).Reset)
        Assert.Equal(SlashNew, (CliRules.forCli OpenCode).Reset)
        Assert.Equal(RestartProcess, (CliRules.forCli Copilot).Reset)
        Assert.Equal(SlashClear, (CliRules.forCli Kimi).Reset)

    [<Fact>]
    let ``model switch only for claude and kimi`` () =
        for cli in [ Claude; Kimi ] do
            Assert.True((CliRules.forCli cli).SupportsModelSwitch)

        for cli in [ Codex; Copilot; OpenCode ] do
            Assert.False((CliRules.forCli cli).SupportsModelSwitch)

    [<Fact>]
    let ``codex is the only phase3-reset-forbidden cli and carries the x prefix`` () =
        Assert.False((CliRules.forCli Codex).Phase3ResetAllowed)
        Assert.Equal(Some "x", (CliRules.forCli Codex).NudgePrefix)

        for cli in [ Claude; Copilot; Kimi; OpenCode ] do
            Assert.True((CliRules.forCli cli).Phase3ResetAllowed)
            Assert.Equal(None, (CliRules.forCli cli).NudgePrefix)

    [<Fact>]
    let ``startup prompt needed after reset for claude and codex`` () =
        Assert.True((CliRules.forCli Claude).NeedsStartupPromptAfterReset)
        Assert.True((CliRules.forCli Codex).NeedsStartupPromptAfterReset)
        Assert.False((CliRules.forCli OpenCode).NeedsStartupPromptAfterReset)

// ---------------------------------------------------------------------------
// Inbox YAML round-trip (external contract)
// ---------------------------------------------------------------------------

module InboxYamlTests =

    let legacySample =
        "messages:\n"
        + "- content: cmd_578を割り当てた。karo.yamlを参照し着手せよ。\n"
        + "  from: karo\n"
        + "  id: msg_20260720_101422_7aa75363\n"
        + "  read: false\n"
        + "  timestamp: '2026-07-20T10:14:22'\n"
        + "  type: task_assigned\n"

    [<Fact>]
    let ``parses the legacy pyyaml format`` () =
        match InboxYaml.parse legacySample with
        | Ok [ m ] ->
            Assert.Equal(messageId "msg_20260720_101422_7aa75363", m.Id)
            Assert.Equal(sender "karo", m.From)
            Assert.True(m.Read.IsUnread)
            Assert.Equal("2026-07-20T10:14:22", Timestamp.value m.Timestamp)
            Assert.Equal(MessageType.TaskAssigned, m.Type)
        | Ok other -> failwith $"expected 1 message, got %d{List.length other}"
        | Error e -> failwith e

    [<Fact>]
    let ``serialization keeps the contract literals`` () =
        let yaml =
            InboxYaml.serialize
                [ { Id = messageId "msg_x"
                    From = sender "karo"
                    Content = MessageContent.create "hello"
                    Type = MessageType.create "task_assigned"
                    Read = MessageRead.create false
                    Timestamp = Timestamp.create "2026-07-22T10:00:00" } ]

        Assert.Contains("read: false", yaml)
        Assert.Contains("timestamp: '2026-07-22T10:00:00'", yaml)
        Assert.Contains("type: task_assigned", yaml)

    [<Fact>]
    let ``round-trip preserves messages`` () =
        let original =
            [ msg "msg_m1" "task_assigned" false
              { msg "msg_m2" "report_received" true with
                  Content = MessageContent.create "multi\nline: with 'quotes' and ''' marks" } ]

        match InboxYaml.parse (InboxYaml.serialize original) with
        | Ok parsed -> Assert.Equal<Message list>(original, parsed)
        | Error e -> failwith e

    [<Fact>]
    let ``non msg-prefixed ids are accepted and round-trip verbatim`` () =
        // The inbox is hand-edited by humans and agents; an unusual id must
        // not make the whole file unparseable (v1-spec §6.2 degrade rule).
        let yaml = legacySample.Replace("msg_20260720_101422_7aa75363", "m1")

        match InboxYaml.parse yaml with
        | Ok [ m ] ->
            Assert.Equal(messageId "m1", m.Id)
            Assert.Contains("id: m1", InboxYaml.serialize [ m ])
        | Ok other -> failwith $"expected 1 message, got %d{List.length other}"
        | Error e -> failwith e

    [<Fact>]
    let ``unknown message types parse as Other and round-trip verbatim`` () =
        // Real inboxes carry free-form types (cmd_new, task_progress, …);
        // they are normal messages, never a parse error (v1-spec §6.2).
        let yaml = legacySample.Replace("task_assigned", "cmd_new")

        match InboxYaml.parse yaml with
        | Ok [ m ] ->
            Assert.Equal(MessageType.Other "cmd_new", m.Type)
            Assert.Contains("type: cmd_new", InboxYaml.serialize [ m ])

            let info = Classification.classify Karo [ m ]
            Assert.Equal(1, info.NormalCount)
            Assert.Empty(info.Specials)
            Assert.False(info.HasWorkTrigger)
        | Ok other -> failwith $"expected 1 message, got %d{List.length other}"
        | Error e -> failwith e

    [<Fact>]
    let ``unusual timestamps round-trip verbatim`` () =
        let yaml = legacySample.Replace("'2026-07-20T10:14:22'", "'20260720 101422 JST'")

        match InboxYaml.parse yaml with
        | Ok [ m ] ->
            Assert.Equal("20260720 101422 JST", Timestamp.value m.Timestamp)
            Assert.Contains("timestamp: '20260720 101422 JST'", InboxYaml.serialize [ m ])
        | Ok other -> failwith $"expected 1 message, got %d{List.length other}"
        | Error e -> failwith e

    [<Fact>]
    let ``empty message id fails the parse`` () =
        let yaml = legacySample.Replace("msg_20260720_101422_7aa75363", "''")

        match InboxYaml.parse yaml with
        | Error e -> Assert.Contains("message id is empty", e)
        | Ok _ -> failwith "expected parse error for empty id"

    [<Fact>]
    let ``empty inbox parses to empty list`` () =
        match InboxYaml.parse "messages: []\n" with
        | Ok [] -> ()
        | Ok _ -> failwith "expected empty"
        | Error e -> failwith e

    [<Fact>]
    let ``spool message with no id is rejected`` () =
        match InboxYaml.parseSpoolMessage "content: hi\nfrom: karo\n" with
        | Error _ -> ()
        | Ok _ -> failwith "expected rejection"

// ---------------------------------------------------------------------------
// Spool merge (idempotency)
// ---------------------------------------------------------------------------

module SpoolMergeTests =

    [<Fact>]
    let ``duplicate ids are dropped even replayed 222 times`` () =
        let inbox = [ msg "msg_a" "task_assigned" true ]
        let replayed = List.replicate 222 (msg "msg_dup" "task_assigned" false)
        let result = SpoolMerge.merge inbox replayed

        Assert.Equal(2, List.length result.Merged)
        Assert.Equal(1, List.length result.Accepted)
        Assert.Equal(221, List.length result.Duplicates)

    [<Fact>]
    let ``merging a message already in the inbox is a no-op`` () =
        let existing = msg "msg_a" "task_assigned" false
        let result = SpoolMerge.merge [ existing ] [ { existing with Content = MessageContent.create "changed" } ]
        Assert.Equal<Message list>([ existing ], result.Merged)
        Assert.Empty(result.Accepted)

    [<Fact>]
    let ``distinct new messages are appended in order`` () =
        let result = SpoolMerge.merge [ msg "msg_a" "x" true ] [ msg "msg_b" "x" false; msg "msg_c" "x" false ]

        Assert.Equal<MessageId list>([ "msg_a"; "msg_b"; "msg_c" ] |> List.map messageId, result.Merged |> List.map _.Id)

    [<Fact>]
    let ``overflow keeps all unread and trims only read`` () =
        let unread = [ for i in 1..40 -> msg $"msg_u%d{i}" "x" false ]
        let read = [ for i in 1..40 -> msg $"msg_r%d{i}" "x" true ]

        let kept =
            SpoolMerge.applyOverflowProtection SpoolMerge.defaultMaxTotal SpoolMerge.defaultKeepRead (read @ unread)

        Assert.Equal(40, kept |> List.filter _.Read.IsUnread |> List.length)
        let keptRead = kept |> List.filter _.Read.IsRead |> List.map (fun m -> m.Id)
        Assert.Equal(30, List.length keptRead)
        Assert.Equal<MessageId list>([ for i in 11..40 -> messageId $"msg_r%d{i}" ], keptRead)

    [<Fact>]
    let ``under the limit nothing is trimmed`` () =
        let messages = [ for i in 1..50 -> msg $"msg_m%d{i}" "x" (i % 2 = 0) ]

        Assert.Equal<Message list>(
            messages,
            SpoolMerge.applyOverflowProtection SpoolMerge.defaultMaxTotal SpoolMerge.defaultKeepRead messages
        )

// ---------------------------------------------------------------------------
// Task metadata & stale-busy net
// ---------------------------------------------------------------------------

module TaskMetaTests =

    [<Theory>]
    [<InlineData("20m", 1200)>]
    [<InlineData("600s", 600)>]
    [<InlineData("900", 900)>]
    [<InlineData("\"10min\"", 600)>]
    let ``duration formats parse to seconds`` (raw: string) (expected: int) =
        Assert.Equal(Some expected, TaskMeta.parseDuration raw)

    [<Fact>]
    let ``garbage duration is rejected`` () =
        Assert.Equal(None, TaskMeta.parseDuration "soon")
        Assert.Equal(None, TaskMeta.parseDuration "")

    [<Fact>]
    let ``status and expected_duration are scanned from task yaml`` () =
        let yaml =
            "task_id: subtask_1\nstatus: assigned\ndetails:\n  expected_duration: \"10min\"\n"

        let meta = TaskMeta.parse yaml
        Assert.Equal(Some "assigned", meta.Status)
        Assert.Equal(Some 600, meta.ExpectedDurationSeconds)

    [<Fact>]
    let ``fields absent yield none`` () =
        let meta = TaskMeta.parse "task_id: x\n"
        Assert.Equal(None, meta.Status)
        Assert.Equal(None, meta.ExpectedDurationSeconds)

module StaleBusyTests =

    let base' : StaleBusy.Input =
        { BusySince = Some t0
          Now = plus 700
          StaleBusyLimitSeconds = 600
          StaleBusyBufferSeconds = 300
          ExpectedDurationSeconds = None
          HeartbeatFresh = false }

    [<Fact>]
    let ``forces idle past the limit without heartbeat`` () =
        Assert.True(StaleBusy.shouldForceIdle base')

    [<Fact>]
    let ``fresh heartbeat blocks forcing`` () =
        Assert.False(StaleBusy.shouldForceIdle { base' with HeartbeatFresh = true })

    [<Fact>]
    let ``expected duration extends the ceiling`` () =
        let input = { base' with ExpectedDurationSeconds = Some 1200 }
        Assert.Equal(1500, StaleBusy.ceiling input)
        Assert.False(StaleBusy.shouldForceIdle input)
        Assert.True(StaleBusy.shouldForceIdle { input with Now = plus 1500 })

    [<Fact>]
    let ``no busy-since means nothing to force`` () =
        Assert.False(StaleBusy.shouldForceIdle { base' with BusySince = None })
