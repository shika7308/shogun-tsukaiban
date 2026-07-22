module Tsukaiban.Core.Utils

module String =
    let inline safeTrim (s: string) =
        match s with
        | null -> ""
        | s -> s.Trim()
