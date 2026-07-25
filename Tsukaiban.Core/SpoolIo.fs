namespace Tsukaiban.Core

open System.IO

/// Filesystem side of the maildir-style write path (v1-spec §3): collect
/// queue/spool/{agent}/*.yaml, merge idempotently into queue/inbox/{agent}.yaml,
/// then delete consumed spool files. The daemon is the sole writer of the inbox,
/// so no locking is involved anywhere.
module SpoolIo =

    type MergeOutcome =
        { AcceptedIds: MessageId list
          DuplicateIds: MessageId list
          /// Unparseable spool files, moved to the malformed/ subdirectory so
          /// they stop being retried but remain as evidence.
          MalformedFiles: string list
          TotalMessages: int }

    /// Create the inbox with the legacy empty shape if it does not exist yet.
    let ensureInbox (inboxPath: string) : Result<unit, string> =
        if File.Exists inboxPath then
            Ok()
        else
            AtomicFile.writeAllText inboxPath "messages: []\n"

    /// Spool file names start with the msg id (msg_YYYYMMDD_HHMMSS_rand), so
    /// name order approximates arrival order.
    let private spoolFiles (spoolDir: string) =
        if Directory.Exists spoolDir then
            Directory.GetFiles(spoolDir, "*.yaml") |> Array.sort |> List.ofArray
        else
            []

    let private quarantine (spoolDir: string) (file: string) =
        try
            let dir = Path.Combine(spoolDir, "malformed")
            Directory.CreateDirectory dir |> ignore
            File.Move(file, Path.Combine(dir, Path.GetFileName file), overwrite = true)
        with _ ->
            // Even quarantine failing must not take the broker down; the file
            // will be re-quarantined on the next pass.
            ()

    /// One collect-and-merge pass. A malformed *inbox* aborts the pass with an
    /// error and leaves spool files in place (the inbox is the authority — never
    /// overwrite what we could not read). Malformed *spool* files are quarantined.
    let mergeSpool (spoolDir: string) (inboxPath: string) : Result<MergeOutcome, string> =
        match ensureInbox inboxPath with
        | Error e -> Error e
        | Ok() ->

        let inboxYaml =
            try
                Ok(File.ReadAllText inboxPath)
            with ex ->
                Error $"inbox read failed: %s{ex.Message}"

        match inboxYaml |> Result.bind InboxYaml.parse with
        | Error e -> Error e
        | Ok inbox ->

        let files = spoolFiles spoolDir

        let parsed, malformed =
            files
            |> List.fold
                (fun (parsed, malformed) file ->
                    let content =
                        try
                            Ok(File.ReadAllText file)
                        with ex ->
                            Error ex.Message

                    match content |> Result.bind InboxYaml.parseSpoolMessage with
                    | Ok m -> ((file, m) :: parsed, malformed)
                    | Error _ -> (parsed, file :: malformed))
                ([], [])
            |> fun (p, m) -> (List.rev p, List.rev m)

        malformed |> List.iter (quarantine spoolDir)

        let result = SpoolMerge.merge inbox (parsed |> List.map snd)

        let finalMessages =
            SpoolMerge.applyOverflowProtection SpoolMerge.defaultMaxTotal SpoolMerge.defaultKeepRead result.Merged

        // Write only when something was accepted: during shadow/migration the
        // legacy writer still owns the file, and an overflow-trim-only write
        // here would fight it. Overflow applies whenever we do write.
        let writeNeeded = not (List.isEmpty result.Accepted)

        let writeResult =
            if writeNeeded then
                AtomicFile.writeAllText inboxPath (InboxYaml.serialize finalMessages)
            else
                Ok()

        match writeResult with
        | Error e -> Error e
        | Ok() ->
            // Spool files are deleted only after the inbox write succeeded —
            // a crash in between just replays them idempotently next pass.
            parsed
            |> List.iter (fun (file, _) ->
                try
                    File.Delete file
                with _ ->
                    ())

            Ok
                { AcceptedIds = result.Accepted |> List.map (fun m -> m.Id)
                  DuplicateIds = result.Duplicates |> List.map (fun m -> m.Id)
                  MalformedFiles = malformed
                  TotalMessages = List.length finalMessages }
