module ShogunTsukaiban.Program

open System
open System.IO
open System.Threading
open Tsukaiban.Core

/// Walk up from a starting directory to the multi-agent-shogun checkout
/// (identified by its queue/inbox directory).
let private findRepoRoot (start: string) : string option =
    let rec walk (dir: DirectoryInfo) =
        if isNull dir then None
        elif Directory.Exists(Path.Combine(dir.FullName, "queue", "inbox")) then Some dir.FullName
        else walk dir.Parent

    walk (DirectoryInfo start)

type private Options =
    { Root: string option
      LiveAgents: Set<string>
      AllLive: bool }

let private parseArgs (argv: string array) =
    let rec go (opts: Options) =
        function
        | [] -> Ok opts
        | "--root" :: path :: rest -> go { opts with Root = Some path } rest
        | "--live-agents" :: names :: rest ->
            let set =
                (names: string).Split(',') |> Array.map (fun s -> s.Trim()) |> Set.ofArray

            go { opts with LiveAgents = set } rest
        | "--all-live" :: rest -> go { opts with AllLive = true } rest
        | unknown :: _ -> Error $"unknown argument: %s{unknown}"

    go
        { Root = None
          LiveAgents = Set.empty
          AllLive = false }
        (List.ofArray argv)

[<EntryPoint>]
let main argv =
    match parseArgs argv with
    | Error e ->
        eprintfn $"%s{e}"
        eprintfn "usage: shogun-tsukaiban [--root <repo>] [--live-agents a,b,...] [--all-live]"
        eprintfn "default mode is shadow for every agent (v1-spec §8 stage 1)."
        2
    | Ok opts ->

    let root =
        opts.Root
        |> Option.orElseWith (fun () -> findRepoRoot (Directory.GetCurrentDirectory()))

    match root with
    | None ->
        eprintfn "could not locate the multi-agent-shogun repo (no queue/inbox found upward of cwd); pass --root"
        2
    | Some root ->

    let paths = RepoPaths.ofRoot root
    let logger = Logger(paths.LogFile)

    let configYaml =
        let path = Path.Combine(root, "config", "tsukaiban.yaml")
        if File.Exists path then Some(File.ReadAllText path) else None

    let cfg, warnings =
        TsukaibanConfig.loadFrom configYaml (Environment.GetEnvironmentVariable >> Option.ofObj)

    warnings |> List.iter (fun w -> logger.Warn("daemon", "config", w))

    let tmux = RealTmux() :> ITmux

    let agents =
        tmux.ListAgentPanes()
        |> List.choose (fun (pane, agentName, cli) ->
            match AgentId.create agentName with
            | Error e ->
                logger.Warn("daemon", "registry", $"pane %s{pane}: %s{e}")
                None
            | Ok agent ->
                let mode =
                    if opts.AllLive || Set.contains agentName opts.LiveAgents then
                        Live
                    else
                        Shadow

                Some
                    { Agent = agent
                      Pane = pane
                      // Missing @agent_cli falls back codex-safe, as the legacy
                      // supervisor did.
                      Cli = cli |> Option.map CliType.parse |> Option.defaultValue Codex
                      Mode = mode })

    if List.isEmpty agents then
        logger.Error("daemon", "startup", "no agent panes found (@agent_id unset everywhere?) — nothing to do")
        1
    else

    logger.Info("daemon", "startup", $"root=%s{root} agents=%d{List.length agents}")

    use cts = new CancellationTokenSource()

    Console.CancelKeyPress.Add(fun e ->
        e.Cancel <- true
        logger.Info("daemon", "shutdown", "SIGINT")
        cts.Cancel())

    let daemon = Daemon(cfg, paths, agents, tmux, logger)

    try
        daemon.Run(cts.Token).GetAwaiter().GetResult()
        0
    with :? OperationCanceledException ->
        0
