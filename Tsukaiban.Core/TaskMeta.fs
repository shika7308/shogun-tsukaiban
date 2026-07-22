namespace Tsukaiban.Core

open System
open System.IO
open System.Text.RegularExpressions

/// The little tsukaiban needs to know from queue/tasks/{agent}.yaml:
/// the declared expected_duration (stale-busy ceiling extension) and the
/// status (auto-recovery cancellation guard). The file's full schema belongs
/// to karo/agents; only these two fields are contract here.
module TaskMeta =

    /// Legacy formats: "20m" / "600s" / "900" (bare = seconds).
    let parseDuration (raw: string) : int option =
        let m = Regex.Match(raw.Trim().Trim('"', '\''), @"^(\d+)\s*(m|min|s|sec)?$", RegexOptions.IgnoreCase)

        if not m.Success then
            None
        else
            let n = int m.Groups[1].Value

            match m.Groups[2].Value.ToLowerInvariant() with
            | "m"
            | "min" -> Some(n * 60)
            | _ -> Some n

    type Meta =
        { Status: string option
          ExpectedDurationSeconds: int option }

    let empty = { Status = None; ExpectedDurationSeconds = None }

    let private firstMatch (pattern: string) (text: string) =
        let m = Regex.Match(text, pattern, RegexOptions.Multiline)
        if m.Success then Some(m.Groups[1].Value.Trim().Trim('"', '\'')) else None

    /// Line-pattern scan rather than a full YAML parse: task files vary in
    /// structure and are edited by agents mid-task; an unparseable file must
    /// still yield whatever these fields say (the legacy reader behaved the same).
    let parse (yaml: string) : Meta =
        { Status = firstMatch @"^status:\s*(.+)$" yaml
          ExpectedDurationSeconds =
            firstMatch @"^\s*expected_duration:\s*(.+)$" yaml
            |> Option.bind parseDuration }

    let read (taskYamlPath: string) : Meta =
        try
            if File.Exists taskYamlPath then
                parse (File.ReadAllText taskYamlPath)
            else
                empty
        with _ ->
            empty

/// Stale-busy safety net (legacy agent_is_busy ceiling): an agent that stays
/// busy with pending unread beyond a ceiling, without a fresh heartbeat, is
/// presumed wedged and its idle flag is force-created.
module StaleBusy =

    type Input =
        { /// When busy-with-unread began (the escalation timer start).
          BusySince: DateTimeOffset option
          Now: DateTimeOffset
          StaleBusyLimitSeconds: int
          StaleBusyBufferSeconds: int
          ExpectedDurationSeconds: int option
          HeartbeatFresh: bool }

    let ceiling (input: Input) =
        match input.ExpectedDurationSeconds with
        | Some d -> max input.StaleBusyLimitSeconds (d + input.StaleBusyBufferSeconds)
        | None -> input.StaleBusyLimitSeconds

    let shouldForceIdle (input: Input) =
        match input.BusySince with
        | None -> false
        | Some since ->
            not input.HeartbeatFresh
            && input.Now - since >= TimeSpan.FromSeconds(float (ceiling input))
