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
        | s when not <| nameRegex.Value.IsMatch(s) ->
            Error $"agent id contains invalid characters: %s{s}"
        | s -> Ok(AgentId s)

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

/// One inbox message. Field set is the external contract of queue/inbox/{agent}.yaml.
/// Timestamp is kept verbatim as a string to round-trip the legacy format exactly.
type Message =
    { Id: string
      From: string
      Content: string
      Type: string
      Read: bool
      Timestamp: string }

[<RequireQualifiedAccess>]
type SpecialCommand =
    | ClearCommand
    | ModelSwitch
    | CliRestart

module MessageType =
    let (|Special|_|) (msgType: string) =
        match msgType with
        | "clear_command" -> Some SpecialCommand.ClearCommand
        | "model_switch" -> Some SpecialCommand.ModelSwitch
        | "cli_restart" -> Some SpecialCommand.CliRestart
        | _ -> None

    /// task_assigned triggers auto context reset for everyone;
    /// report_received additionally triggers it for metsuke only (1-session-1-QC rule).
    let isWorkTrigger (role: Role) (msgType: string) =
        msgType = "task_assigned" || (role = Metsuke && msgType = "report_received")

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
