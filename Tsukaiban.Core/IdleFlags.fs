namespace Tsukaiban.Core

open System
open System.IO

/// The idle/heartbeat flag files are an external contract with the agent-side
/// Claude Code hooks (stop_hook_inbox.sh touches idle, post_tool_heartbeat.sh
/// touches heartbeat) — the daemon only reads them, plus the one legacy write
/// path: forcing idle when stale-busy is detected.
module IdleFlags =

    let idleFlagPath (dir: string) (agent: AgentId) =
        Path.Combine(dir, $"shogun_idle_%s{AgentId.value agent}")

    let heartbeatPath (dir: string) (agent: AgentId) =
        Path.Combine(dir, $"shogun_heartbeat_%s{AgentId.value agent}")

    /// claude contract: flag present = idle, absent = busy.
    let isIdle (dir: string) (agent: AgentId) = File.Exists(idleFlagPath dir agent)

    /// Fresh heartbeat = the agent is alive mid-task; stale-busy forcing must not fire.
    let heartbeatFresh (dir: string) (agent: AgentId) (now: DateTimeOffset) (staleSeconds: int) =
        let path = heartbeatPath dir agent

        if not (File.Exists path) then
            false
        else
            try
                let mtime = DateTimeOffset(File.GetLastWriteTimeUtc path, TimeSpan.Zero)
                now.ToUniversalTime() - mtime < TimeSpan.FromSeconds(float staleSeconds)
            with _ ->
                false

    /// Initial idle flag at startup (claude only in legacy: welcome screen = idle,
    /// prevents the false-busy deadlock) and the stale-busy forced-idle path.
    let touchIdle (dir: string) (agent: AgentId) : Result<unit, string> =
        try
            Directory.CreateDirectory dir |> ignore
            File.WriteAllText(idleFlagPath dir agent, "")
            Ok()
        with ex ->
            Error $"touch idle flag failed: %s{ex.Message}"
