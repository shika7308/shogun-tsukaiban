namespace Tsukaiban.Core

open System
open System.IO
open System.Text.Json

[<RequireQualifiedAccess>]
type LogEvent =
    | None
    | Info of agent: string * event: string * detail: string
    | Warn of agent: string * event: string * detail: string
    | Error of agent: string * event: string * detail: string
    | Shadow of agent: string * event: string * detail: string

/// Dual logging (v1-spec §7.2): a terse human-readable line to stdout (the
/// pane the lord glances at) and a structured JSONL record to a single file
/// with size-based self-rotation. Log failure never takes the broker down.
type Logger(logPath: string, ?maxBytes: int64, ?generations: int, ?stdout: string -> unit) =
    let maxBytes = defaultArg maxBytes (10L * 1024L * 1024L)
    let generations = defaultArg generations 5
    let stdout = defaultArg stdout Console.WriteLine
    let gate = obj ()

    let rotateIfNeeded () =
        try
            let info = FileInfo logPath

            if info.Exists && info.Length >= maxBytes then
                for i in (generations - 1) .. -1 .. 1 do
                    let src = $"%s{logPath}.%d{i}"
                    let dst = $"%s{logPath}.%d{i + 1}"

                    if File.Exists src then
                        File.Move(src, dst, overwrite = true)

                File.Move(logPath, $"%s{logPath}.1", overwrite = true)
        with _ ->
            ()

    member _.Log(level: string, agent: string, event: string, detail: string) =
        let now = DateTimeOffset.Now

        let line =
            let ts = now.ToString "HH:mm:ss"
            let suffix = if detail = "" then "" else " — " + detail
            $"%s{ts} [%s{level}] %-10s{agent} %s{event}%s{suffix}"

        let record =
            JsonSerializer.Serialize
                {| ts = now.ToString "o"
                   level = level
                   agent = agent
                   event = event
                   detail = detail |}

        lock gate (fun () ->
            try
                stdout line
            with _ ->
                ()

            try
                let dir = Path.GetDirectoryName logPath

                if not (String.IsNullOrEmpty dir) then
                    Directory.CreateDirectory dir |> ignore

                rotateIfNeeded ()
                File.AppendAllText(logPath, record + Environment.NewLine)
            with _ ->
                ())

    member this.Info(agent, event, detail) = this.Log("info", agent, event, detail)
    member this.Warn(agent, event, detail) = this.Log("warn", agent, event, detail)
    member this.Error(agent, event, detail) = this.Log("error", agent, event, detail)

    /// Shadow-run decisions get their own level so the equivalence tooling
    /// can filter them (v1-spec §8 stage 1).
    member this.Shadow(agent, event, detail) = this.Log("shadow", agent, event, detail)


module Logger =
    let inline log (logger: Logger) (event: LogEvent) =
        match event with
        | LogEvent.None -> ()
        | LogEvent.Info (agent, event, detail) -> logger.Info(agent, event, detail)
        | LogEvent.Warn (agent, event, detail) -> logger.Warn(agent, event, detail)
        | LogEvent.Error (agent, event, detail) -> logger.Error(agent, event, detail)
        | LogEvent.Shadow (agent, event, detail) -> logger.Shadow(agent, event, detail)
