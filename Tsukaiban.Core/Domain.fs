namespace Tsukaiban.Core

open System
open Tsukaiban.Core.Utils

/// Roles derive from agent id naming shared with the parent repo's agent_registry.
type Role =
    | Shogun
    | Karo
    | Gunshi
    | Metsuke
    | Ashigaru

type [<Struct>] AgentId = private AgentId of string

module AgentId =
    open System.Text.RegularExpressions

    let private nameRegex = Lazy<Regex>(fun () -> Regex("^[\w-]+$", RegexOptions.Compiled ||| RegexOptions.Singleline))
    let create (raw: string) : Result<AgentId, string> =
        match String.safeTrim raw with
        | "" -> Error "agent id is empty"
        | s & String.IsMatch nameRegex.Value -> Ok(AgentId s)
        | s -> Error $"agent id contains invalid characters: %s{s}"

    let value (AgentId s) = s

    let toRole (AgentId s) =
        match s with
        | "shogun" -> Shogun
        | "karo" -> Karo
        | "gunshi" -> Gunshi
        | "metsuke" -> Metsuke
        | _ -> Ashigaru


type CliType =
    | Claude
    | Codex
    | Copilot
    | Kimi
    | OpenCode

module CliType =
    /// Unknown values fall back to Codex (codex-safe default, per legacy spec).
    let parse (raw: string) =
        match (String.safeTrim raw).ToLowerInvariant() with
        | "claude" -> Claude
        | "codex" -> Codex
        | "copilot" -> Copilot
        | "kimi" -> Kimi
        | "opencode" -> OpenCode
        | _ -> Codex

    let name =
        function
        | Claude -> "claude"
        | Codex -> "codex"
        | Copilot -> "copilot"
        | Kimi -> "kimi"
        | OpenCode -> "opencode"

type [<Struct>] MessageId = private MessageId of string

/// Deliberately lenient (non-empty only): the inbox YAML is an external
/// contract hand-edited by humans and agents, and one unusual id must not
/// make the whole inbox unparseable — the daemon degrades, never wedges
/// (v1-spec §6.2). Ids round-trip verbatim.
module MessageId =
    let create (raw: string) : Result<MessageId, string> =
        match String.safeTrim raw with
        | "" -> Error "message id is empty"
        | s -> Ok(MessageId s)

    let value (MessageId s) = s

type [<Struct>] Sender = private Sender of string

/// Who wrote a message. Deliberately wider than AgentId: infrastructure
/// (e.g. the legacy inbox_watcher) also sends, and senders are not
/// addressable — no pane, no inbox, no role. Lenient like MessageId
/// (non-empty only, round-trips verbatim) so one unusual `from:` cannot
/// wedge the inbox parse. v2: Sender = Agent of AgentId | Infra of string.
module Sender =
    let create (raw: string) : Result<Sender, string> =
        match String.safeTrim raw with
        | "" -> Error "sender is empty"
        | s -> Ok(Sender s)

    let ofAgent (a: AgentId) = Sender(AgentId.value a)

    let value (Sender s) = s

type [<Struct>] MessageContent = private MessageContent of string

module MessageContent =
    let create (raw: string) = MessageContent raw
    let value (MessageContent s) = s

[<RequireQualifiedAccess>]
type SpecialCommand =
    | ClearCommand
    | ModelSwitch
    | CliRestart

/// The type set is open on purpose: the inbox carries free-form types
/// (cmd_new, task_progress, …) beside the ones the daemon acts on. Unknown
/// types are Other — normal messages that count toward the nudge, never a
/// parse error (one unusual type must not wedge the inbox, v1-spec §6.2).
[<RequireQualifiedAccess>]
type MessageType =
    | TaskAssigned
    | ReportReceived
    | SpecialCommand of SpecialCommand
    | Other of string

module MessageType =
    let create (raw: string) : MessageType =
        match raw with
        | "task_assigned" -> MessageType.TaskAssigned
        | "report_received" -> MessageType.ReportReceived
        | "clear_command" -> MessageType.SpecialCommand SpecialCommand.ClearCommand
        | "model_switch" -> MessageType.SpecialCommand SpecialCommand.ModelSwitch
        | "cli_restart" -> MessageType.SpecialCommand SpecialCommand.CliRestart
        | s -> MessageType.Other s

    let value (msgType: MessageType) =
        match msgType with
        | MessageType.TaskAssigned -> "task_assigned"
        | MessageType.ReportReceived -> "report_received"
        | MessageType.SpecialCommand SpecialCommand.ClearCommand -> "clear_command"
        | MessageType.SpecialCommand SpecialCommand.ModelSwitch -> "model_switch"
        | MessageType.SpecialCommand SpecialCommand.CliRestart -> "cli_restart"
        | MessageType.Other s -> s

    let (|Special|_|) (msgType: MessageType) =
        match msgType with
        | MessageType.SpecialCommand cmd -> Some cmd
        | _ -> None

    /// task_assigned triggers auto context reset for everyone;
    /// report_received additionally triggers it for metsuke only (1-session-1-QC rule).
    let isWorkTrigger (role: Role) (msgType: MessageType) =
        msgType = MessageType.TaskAssigned || (role = Metsuke && msgType = MessageType.ReportReceived)

type [<Struct>] MessageRead = private MessageRead of bool with
    member this.IsRead = let (MessageRead b) = this in b
    member this.IsUnread = not this.IsRead

module MessageRead =
    let create raw = MessageRead raw
    let value (MessageRead b) = b

/// Kept verbatim as a string to round-trip the legacy format exactly
/// (`'2026-07-20T10:14:22'` — no offset, second precision). The daemon never
/// does time arithmetic on message timestamps; parse on demand via
/// tryToDateTimeOffset if that ever changes.
type [<Struct>] Timestamp = private Timestamp of string

module Timestamp =
    open System.Globalization

    /// Legacy wire format written by inbox_write.sh and the daemon's own hints.
    let ofDateTimeOffset (ts: DateTimeOffset) =
        Timestamp(ts.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture))

    let create (raw: string) = Timestamp raw

    let value (Timestamp s) = s

    let tryToDateTimeOffset (Timestamp s) =
        match DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal) with
        | true, ts -> Some ts
        | false, _ -> None

/// One inbox message. Field set is the external contract of queue/inbox/{agent}.yaml.
/// Timestamp is kept verbatim as a string to round-trip the legacy format exactly.
type Message =
    { Id: MessageId
      From: Sender
      Content: MessageContent
      Type: MessageType
      Read: MessageRead
      Timestamp: Timestamp }

/// A pane that may receive a plain nudge string. Any agent qualifies, shogun included.
type NudgeTarget = { Agent: AgentId; Pane: string }

/// A pane that may receive CLI commands (/clear, /model, Escape sequences).
/// Not constructible for the shogun pane — type-level enforcement of the
/// "never inject CLI commands into the shogun pane" safety invariant.
type CommandTarget = private { agent: AgentId; pane: string }

module CommandTarget =
    let ofNudgeTarget (t: NudgeTarget) : CommandTarget option =
        match AgentId.toRole t.Agent with
        | Shogun -> None
        | _ -> Some { agent = t.Agent; pane = t.Pane }

    let agent (t: CommandTarget) = t.agent
    let pane (t: CommandTarget) = t.pane
