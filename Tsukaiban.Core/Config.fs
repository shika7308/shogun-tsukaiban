namespace Tsukaiban.Core

open System
open System.Collections.Generic
open YamlDotNet.Serialization

/// Runtime tunables. Resolution order: environment variable > config file >
/// built-in default (v1-spec §7.1). Env var names are the legacy ones so that
/// existing runbooks and test harnesses keep working; the config file uses the
/// same names for a single vocabulary.
type TsukaibanConfig =
    { EscalatePhase1: int
      EscalatePhase2: int
      EscalateCooldown: int
      InotifyTimeout: int
      StaleBusyLimit: int
      StaleBusyBuffer: int
      HeartbeatStale: int
      NudgeCooldownSec: int
      NudgeCooldownSecCodex: int
      IdleFlagDir: string
      AswPhase: int
      DisableNormalNudge: bool
      FinalEscalationOnly: bool
      DisableEscalation: bool
      ProcessTimeout: bool
      NoIdleFullRead: bool }

module TsukaibanConfig =

    let defaults =
        { EscalatePhase1 = 120
          EscalatePhase2 = 240
          EscalateCooldown = 300
          InotifyTimeout = 30
          StaleBusyLimit = 600
          StaleBusyBuffer = 300
          HeartbeatStale = 180
          NudgeCooldownSec = 60
          NudgeCooldownSecCodex = 300
          IdleFlagDir = "/tmp"
          AswPhase = 2
          DisableNormalNudge = false
          FinalEscalationOnly = false
          DisableEscalation = false
          ProcessTimeout = false
          NoIdleFullRead = true }

    let private parseFileMap (yaml: string) : Result<Dictionary<string, string>, string> =
        try
            let d = DeserializerBuilder().Build()
            let map = d.Deserialize<Dictionary<string, string>>(yaml)

            if isNull (box map) then
                Ok(Dictionary(StringComparer.OrdinalIgnoreCase))
            else
                Ok(Dictionary(map, StringComparer.OrdinalIgnoreCase))
        with ex ->
            Error $"config file parse failed: %s{ex.Message}"

    /// Load with explicit inputs so tests can inject both layers.
    /// Returns the resolved config plus warnings for malformed values
    /// (which fall back to the next layer rather than failing startup).
    let loadFrom (fileYaml: string option) (getEnv: string -> string option) : TsukaibanConfig * string list =
        let warnings = ResizeArray<string>()

        let fileMap =
            match fileYaml with
            | None -> Dictionary(StringComparer.OrdinalIgnoreCase)
            | Some yaml ->
                match parseFileMap yaml with
                | Ok m -> m
                | Error e ->
                    warnings.Add e
                    Dictionary(StringComparer.OrdinalIgnoreCase)

        let raw (name: string) : (string * string) option =
            match getEnv name with
            | Some v when not (String.IsNullOrWhiteSpace v) -> Some("env", v)
            | _ ->
                match fileMap.TryGetValue name with
                | true, v when not (String.IsNullOrWhiteSpace v) -> Some("file", v)
                | _ -> None

        let intOf (name: string) (def: int) =
            match raw name with
            | None -> def
            | Some(layer, v) ->
                match Int32.TryParse(v.Trim()) with
                | true, n -> n
                | false, _ ->
                    warnings.Add $"%s{name} (%s{layer}) is not an integer: %s{v} — using %d{def}"
                    def

        let boolOf (name: string) (def: bool) =
            match raw name with
            | None -> def
            | Some(layer, v) ->
                match v.Trim().ToLowerInvariant() with
                | "1"
                | "true"
                | "yes" -> true
                | "0"
                | "false"
                | "no" -> false
                | other ->
                    warnings.Add $"%s{name} (%s{layer}) is not a boolean: %s{other} — using %b{def}"
                    def

        let stringOf (name: string) (def: string) =
            match raw name with
            | None -> def
            | Some(_, v) -> v.Trim()

        let cfg =
            { EscalatePhase1 = intOf "ESCALATE_PHASE1" defaults.EscalatePhase1
              EscalatePhase2 = intOf "ESCALATE_PHASE2" defaults.EscalatePhase2
              EscalateCooldown = intOf "ESCALATE_COOLDOWN" defaults.EscalateCooldown
              InotifyTimeout = intOf "INOTIFY_TIMEOUT" defaults.InotifyTimeout
              StaleBusyLimit = intOf "STALE_BUSY_LIMIT" defaults.StaleBusyLimit
              StaleBusyBuffer = intOf "STALE_BUSY_BUFFER" defaults.StaleBusyBuffer
              HeartbeatStale = intOf "HEARTBEAT_STALE" defaults.HeartbeatStale
              NudgeCooldownSec = intOf "NUDGE_COOLDOWN_SEC" defaults.NudgeCooldownSec
              NudgeCooldownSecCodex = intOf "NUDGE_COOLDOWN_SEC_CODEX" defaults.NudgeCooldownSecCodex
              IdleFlagDir = stringOf "IDLE_FLAG_DIR" defaults.IdleFlagDir
              AswPhase = intOf "ASW_PHASE" defaults.AswPhase
              DisableNormalNudge = boolOf "ASW_DISABLE_NORMAL_NUDGE" defaults.DisableNormalNudge
              FinalEscalationOnly = boolOf "ASW_FINAL_ESCALATION_ONLY" defaults.FinalEscalationOnly
              DisableEscalation = boolOf "ASW_DISABLE_ESCALATION" defaults.DisableEscalation
              ProcessTimeout = boolOf "ASW_PROCESS_TIMEOUT" defaults.ProcessTimeout
              NoIdleFullRead = boolOf "ASW_NO_IDLE_FULL_READ" defaults.NoIdleFullRead }

        cfg, List.ofSeq warnings

    let toEscalationConfig (cfg: TsukaibanConfig) : EscalationConfig =
        { Phase1Seconds = cfg.EscalatePhase1
          Phase2Seconds = cfg.EscalatePhase2
          CooldownSeconds = cfg.EscalateCooldown }
