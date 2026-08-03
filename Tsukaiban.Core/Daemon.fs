namespace Tsukaiban.Core

open System
open System.IO
open System.Threading
open System.Threading.Tasks

/// Hosts one async loop per agent inside a single process (v1-spec §2).
/// Each loop has its own exception boundary: one agent's failure never
/// propagates to the others or to the daemon (the broker-never-dies invariant).
type Daemon(cfg: TsukaibanConfig, paths: RepoPaths, agents: AgentContext list, tmux: ITmux, logger: Logger) =

    let delivery = Delivery(tmux, logger)
    let cycle = AgentCycle(cfg, paths, tmux, logger, delivery)
    let states = StateManager(paths.StateFile, logger)

    let signals =
        agents
        |> List.map (fun a -> AgentId.value a.Agent, new SemaphoreSlim(0, 1))
        |> Map.ofList

    let wake (agentName: string) =
        match Map.tryFind agentName signals with
        | Some sem ->
            try
                sem.Release() |> ignore
            with :? SemaphoreFullException ->
                () // a wake is already pending; one pass covers both
        | None -> ()

    /// Route filesystem events to the owning agent's loop. Inbox files are
    /// {agent}.yaml; spool files live under spool/{agent}/.
    let routeEvent (fullPath: string) =
        let name = Path.GetFileNameWithoutExtension fullPath

        if Map.containsKey name signals then
            wake name
        else
            let dir = Path.GetFileName(Path.GetDirectoryName fullPath)

            if Map.containsKey dir signals then wake dir

    let watchers = ResizeArray<FileSystemWatcher>()

    let startWatcher (dir: string) (includeSubdirs: bool) =
        try
            Directory.CreateDirectory dir |> ignore
            let w = new FileSystemWatcher(dir)
            w.IncludeSubdirectories <- includeSubdirs

            w.NotifyFilter <-
                NotifyFilters.LastWrite
                ||| NotifyFilters.FileName
                ||| NotifyFilters.CreationTime

            let handler (e: FileSystemEventArgs) = routeEvent e.FullPath
            w.Changed.Add handler
            w.Created.Add handler
            w.Renamed.Add(fun e -> routeEvent e.FullPath)
            w.EnableRaisingEvents <- true
            watchers.Add w
        with ex ->
            // The safety-net tick still drives every loop if watching fails
            // (the WSL2-inotify lesson from the legacy main loop).
            logger.Warn("daemon", "watcher-start", $"%s{dir}: %s{ex.Message}")

    member private _.AgentLoop(ctx: AgentContext, ct: CancellationToken) : Task =
        task {
            let sem = signals[AgentId.value ctx.Agent]
            let tickMs = cfg.InotifyTimeout * 1000

            // Startup pass first: collect anything that accumulated while down.
            while not ct.IsCancellationRequested do
                try
                    // Debounce after a wake so a writer finishing its rename is
                    // not raced (the legacy 0.3s delay).
                    do! Task.Delay(300, ct)
                    do! cycle.Run(ctx, DateTimeOffset.Now, states)
                with
                | :? OperationCanceledException -> ()
                | ex ->
                    // Exception boundary: log and keep the loop alive.
                    logger.Error(AgentId.value ctx.Agent, "cycle-crash", ex.ToString())

                try
                    let! _ = sem.WaitAsync(tickMs, ct)
                    ()
                with :? OperationCanceledException ->
                    ()
        }

    member this.Run(ct: CancellationToken) : Task =
        task {
            let mode (a: AgentContext) =
                match a.Mode with
                | Shadow -> "shadow"
                | Live -> "live"

            for a in agents do
                logger.Info("daemon", "agent", $"%s{AgentId.value a.Agent} pane=%s{a.Pane |> Pane.value} cli=%s{CliType.name a.Cli} mode=%s{mode a}")

            startWatcher paths.InboxDir false
            startWatcher paths.SpoolDir true

            let loops = agents |> List.map (fun a -> this.AgentLoop(a, ct))

            do! Task.WhenAll loops
            watchers |> Seq.iter (fun w -> w.Dispose())
        }
