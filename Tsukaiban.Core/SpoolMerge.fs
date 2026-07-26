namespace Tsukaiban.Core

/// Pure merge of spooled messages into an inbox. Idempotency by msg id is the
/// design-level fix for the 2026-07-03 duplicate-append corruption (a message
/// appended 222 times): replaying the same spool file any number of times
/// cannot change the result.
module SpoolMerge =

    type MergeResult =
        { Merged: Message list
          /// Spool messages actually appended (not already present by id).
          Accepted: Message list
          /// Spool messages dropped as duplicates — their files can be deleted.
          Duplicates: Message list }

    let merge (inbox: Message list) (incoming: Message list) : MergeResult =
        let known = inbox |> List.map (fun m -> m.Id) |> Set.ofList

        let accepted, duplicates, _ =
            incoming
            |> List.fold
                (fun (accepted, duplicates, seen: Set<MessageId>) m ->
                    if Set.contains m.Id seen then
                        (accepted, m :: duplicates, seen)
                    else
                        (m :: accepted, duplicates, Set.add m.Id seen))
                ([], [], known)

        let accepted = List.rev accepted
        let duplicates = List.rev duplicates

        { Merged = inbox @ accepted
          Accepted = accepted
          Duplicates = duplicates }

    /// Legacy overflow protection: when total exceeds maxTotal, keep all unread
    /// plus only the most recent keepRead read messages. Unread is never trimmed.
    let applyOverflowProtection (maxTotal: int) (keepRead: int) (messages: Message list) : Message list =
        if List.length messages <= maxTotal then
            messages
        else
            let readTail =
                messages
                |> List.filter _.Read.IsRead
                |> List.rev
                |> List.truncate keepRead
                |> Set.ofList

            messages |> List.filter (fun m -> m.Read.IsUnread || Set.contains m readTail)

    let defaultMaxTotal = 50
    let defaultKeepRead = 30
