module Tsukaiban.Core.Utils

[<RequireQualifiedAccess>]
module String =
    open System.Text.RegularExpressions

    let inline safeTrim (s: string) =
        match s with
        | null -> ""
        | s -> s.Trim()

    let inline (|Match|_|) (pattern: Regex) (input: string) =
        let result = pattern.Match(input)
        match result.Success with
        | true -> Some(result)
        | false -> None

    let inline (|IsMatch|_|) (pattern: Regex) (input: string) =
        pattern.IsMatch(input)

[<RequireQualifiedAccess>]
module Result =
    let inline tryProtect (f: 'a -> 'b) (v: 'a) : Result<'b, exn> =
        try
            Ok (f v)
        with ex ->
            Error ex
