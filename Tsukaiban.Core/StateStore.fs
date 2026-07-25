namespace Tsukaiban.Core

open System
open System.IO
open System.Collections.Generic
open System.Text.Json

/// Everything the broker privately remembers about one agent. Lost-on-restart
/// state in the bash implementation (design goal 2).
type PersistedAgentState =
    { Escalation: EscalationState
      Throttle: ThrottleState option }

module PersistedAgentState =
    let initial =
        { Escalation = EscalationState.initial
          Throttle = None }

/// queue/state/tsukaiban.json — broker-private state, never read by agents.
/// The inbox YAML is always the authority: a missing or corrupt state file
/// degrades to a fresh state, never to a crash (v1-spec §6.2).
module StateStore =
    open System.Text.Json.Serialization

    type ThrottleDto =
        { LastCount: int
          SentAt: DateTimeOffset }

    type AgentDto =
        { FirstUnreadSeen: Option<DateTimeOffset>
          LastResetSentAt: Option<DateTimeOffset>
          NewContextSent: bool
          MetsukeTriggerId: Option<MessageId>
          Throttle: Option<ThrottleDto> }

    let private jsonOptions =
        let options =
            JsonSerializerOptions(WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase)
        options.Converters.Add(JsonFSharpConverter())
        options

    let private toDto (s: PersistedAgentState) : AgentDto =
        let throttle =
            match s.Throttle with
            | Some t -> Some <| { ThrottleDto.LastCount = t.LastCount; SentAt = t.SentAt }
            | None -> None
        let dto =
            { AgentDto.FirstUnreadSeen = s.Escalation.FirstUnreadSeen
              LastResetSentAt = s.Escalation.LastResetSentAt
              NewContextSent = s.Escalation.NewContextSent
              MetsukeTriggerId = s.Escalation.MetsukeTriggerId
              Throttle = throttle }


        dto

    let private ofDto (dto: AgentDto) : PersistedAgentState =
        { Escalation =
            { FirstUnreadSeen = dto.FirstUnreadSeen
              LastResetSentAt = dto.LastResetSentAt
              NewContextSent = dto.NewContextSent
              MetsukeTriggerId = dto.MetsukeTriggerId }
          Throttle =
            dto.Throttle
            |> Option.map (fun throttle ->
                { LastCount = throttle.LastCount
                  SentAt = throttle.SentAt } )
        }

    /// Missing or unreadable state degrades to empty — the daemon rebuilds
    /// from the inbox YAML, which is the authority.
    let load (path: string) : Result<Map<string, PersistedAgentState>, string> =
        if not (File.Exists path) then
            Ok Map.empty
        else
            try
                let json = File.ReadAllText path
                let dict = JsonSerializer.Deserialize<Dictionary<string, AgentDto>>(json, jsonOptions)

                if isNull (box dict) then
                    Error $"state file %s{path} was empty — starting fresh"
                else
                    dict |> Seq.map (fun kv -> kv.Key, ofDto kv.Value) |> Map.ofSeq |> Ok
            with ex ->
                Error $"state file %s{path} unreadable (%s{ex.Message}) — starting fresh"

    let save (path: string) (states: Map<string, PersistedAgentState>) : Result<unit, string> =
        let dict = Dictionary<string, AgentDto>()
        states |> Map.iter (fun k v -> dict[k] <- toDto v)
        AtomicFile.writeAllText path (JsonSerializer.Serialize(dict, jsonOptions))
