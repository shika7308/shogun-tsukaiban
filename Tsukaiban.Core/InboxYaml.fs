namespace Tsukaiban.Core

open System.Collections.Generic
open YamlDotNet.Core
open YamlDotNet.Serialization
open YamlDotNet.Serialization.NamingConventions

/// Serialization of queue/inbox/{agent}.yaml. The on-disk shape is an external
/// contract shared with agent instructions, hooks, and (during migration) the
/// legacy bash watchers:
///   - keys in alphabetical order: content, from, id, read, timestamp, type
///   - `read: false` exactly (stop_hook greps this literal)
///   - timestamp single-quoted so YAML parsers keep it a string, not a datetime
module InboxYaml =
    open FsToolkit.ErrorHandling

    /// Mutable class with a parameterless constructor — YamlDotNet cannot
    /// construct immutable F# records. Domain types enter at toMessage.
    type MessageDto() =
        member val Content = "" with get, set
        member val From = "" with get, set
        member val Id = "" with get, set
        member val Read = false with get, set

        [<YamlMember(ScalarStyle = ScalarStyle.SingleQuoted)>]
        member val Timestamp = "" with get, set

        member val Type = "" with get, set

    type InboxDto() =
        member val Messages = List<MessageDto>() with get, set

    let private toMessage (dto: MessageDto) =
        result {
            let! id = dto.Id |> MessageId.create
            return
                { Id = id
                  From = dto.From
                  Content = dto.Content
                  Type = dto.Type
                  Read = dto.Read
                  Timestamp = dto.Timestamp }
        }

    let private toDto (m: Message) : MessageDto =
        MessageDto(
            Content = m.Content,
            From = m.From,
            Id = (m.Id |> MessageId.value),
            Read = m.Read,
            Timestamp = m.Timestamp,
            Type = m.Type)

    let private deserializer =
        DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()

    let private serializer =
        SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build()

    let parse (yaml: string) : Result<Message list, string> =
        try
            let dto = deserializer.Deserialize<InboxDto>(yaml)

            if isNull (box dto) || isNull (box dto.Messages) then
                Ok []
            else
                dto.Messages |> List.ofSeq |> List.traverseResultM toMessage
        with ex ->
            Error $"inbox yaml parse failed: %s{ex.Message}"

    let serialize (messages: Message list) : string =
        let dto = InboxDto(Messages = List<_>(messages |> Seq.map toDto))
        serializer.Serialize(dto)

    /// A spool file (queue/spool/{agent}/{msg_id}.yaml) holds exactly one
    /// message mapping with the same fields as an inbox entry.
    let parseSpoolMessage (yaml: string) : Result<Message, string> =
        try
            let dto = deserializer.Deserialize<MessageDto>(yaml)

            if isNull (box dto) then Error "spool yaml is empty"
            elif System.String.IsNullOrWhiteSpace dto.Id then Error "spool message has no id"
            else toMessage dto
        with ex ->
            Error $"spool yaml parse failed: %s{ex.Message}"
