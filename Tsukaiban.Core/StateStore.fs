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

    type ThrottleDto() =
        member val LastCount = 0 with get, set
        member val SentAt = DateTimeOffset.MinValue with get, set

    type AgentDto() =
        member val FirstUnreadSeen = Nullable<DateTimeOffset>() with get, set
        member val LastResetSentAt = Nullable<DateTimeOffset>() with get, set
        member val NewContextSent = false with get, set
        member val MetsukeTriggerId: string = null with get, set
        member val Throttle: ThrottleDto = Unchecked.defaultof<ThrottleDto> with get, set

    let private jsonOptions =
        JsonSerializerOptions(WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

    let private toDto (s: PersistedAgentState) : AgentDto =
        let dto =
            AgentDto(
                FirstUnreadSeen = Option.toNullable s.Escalation.FirstUnreadSeen,
                LastResetSentAt = Option.toNullable s.Escalation.LastResetSentAt,
                NewContextSent = s.Escalation.NewContextSent,
                MetsukeTriggerId = Option.toObj s.Escalation.MetsukeTriggerId
            )

        match s.Throttle with
        | Some t -> dto.Throttle <- ThrottleDto(LastCount = t.LastCount, SentAt = t.SentAt)
        | None -> ()

        dto

    let private ofDto (dto: AgentDto) : PersistedAgentState =
        { Escalation =
            { FirstUnreadSeen = Option.ofNullable dto.FirstUnreadSeen
              LastResetSentAt = Option.ofNullable dto.LastResetSentAt
              NewContextSent = dto.NewContextSent
              MetsukeTriggerId = Option.ofObj dto.MetsukeTriggerId }
          Throttle =
            if isNull (box dto.Throttle) then
                None
            else
                Some
                    { LastCount = dto.Throttle.LastCount
                      SentAt = dto.Throttle.SentAt } }

    /// Missing or unreadable state degrades to empty — the daemon rebuilds
    /// from the inbox YAML, which is the authority.
    let load (path: string) : Map<string, PersistedAgentState> * string option =
        if not (File.Exists path) then
            Map.empty, None
        else
            try
                let json = File.ReadAllText path
                let dict = JsonSerializer.Deserialize<Dictionary<string, AgentDto>>(json, jsonOptions)

                if isNull (box dict) then
                    Map.empty, Some $"state file %s{path} was empty — starting fresh"
                else
                    dict |> Seq.map (fun kv -> kv.Key, ofDto kv.Value) |> Map.ofSeq, None
            with ex ->
                Map.empty, Some $"state file %s{path} unreadable (%s{ex.Message}) — starting fresh"

    let save (path: string) (states: Map<string, PersistedAgentState>) : Result<unit, string> =
        let dict = Dictionary<string, AgentDto>()
        states |> Map.iter (fun k v -> dict[k] <- toDto v)
        AtomicFile.writeAllText path (JsonSerializer.Serialize(dict, jsonOptions))
