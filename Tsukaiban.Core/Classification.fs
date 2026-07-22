namespace Tsukaiban.Core

/// Result of classifying an inbox snapshot, mirroring the legacy get_unread_info().
type UnreadInfo =
    { /// Count reported in the `inboxN` nudge = unread normals (specials are
      /// consumed by the broker itself and never counted).
      NormalCount: int
      Specials: (Message * SpecialCommand) list
      Normals: Message list
      HasWorkTrigger: bool
      /// Unread report_received ids, oldest first (metsuke per-QC reset detection, RC-1).
      ReportIds: string list }

module Classification =
    let classify (role: Role) (messages: Message list) : UnreadInfo =
        let unread = messages |> List.filter (fun m -> not m.Read)

        let specials, normals =
            unread
            |> List.fold
                (fun (specials, normals) m ->
                    match m.Type with
                    | MessageType.Special cmd -> ((m, cmd) :: specials, normals)
                    | _ -> (specials, m :: normals))
                ([], [])
            |> fun (s, n) -> (List.rev s, List.rev n)

        { NormalCount = List.length normals
          Specials = specials
          Normals = normals
          HasWorkTrigger = normals |> List.exists (fun m -> MessageType.isWorkTrigger role m.Type)
          ReportIds =
            unread
            |> List.filter (fun m -> m.Type = "report_received")
            |> List.map (fun m -> m.Id) }
