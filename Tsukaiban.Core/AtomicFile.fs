namespace Tsukaiban.Core

open System
open System.IO

/// tmp-in-same-dir + rename. Readers never observe a half-written file —
/// the same guarantee the legacy Python layer got from os.replace().
module AtomicFile =

    let writeAllText (path: string) (content: string) : Result<unit, string> =
        try
            let dir = Path.GetDirectoryName(path: string)

            if not (String.IsNullOrEmpty dir) then
                Directory.CreateDirectory dir |> ignore

            let suffix = Guid.NewGuid().ToString "N"
            let tmp = Path.Combine(dir, $".%s{Path.GetFileName path}.tmp-%s{suffix}")
            File.WriteAllText(tmp, content)
            File.Move(tmp, path, overwrite = true)
            Ok()
        with ex ->
            Error $"atomic write to %s{path} failed: %s{ex.Message}"
