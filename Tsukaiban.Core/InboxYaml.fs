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

    /// CLIMutable gives the record the parameterless constructor and settable
    /// properties YamlDotNet needs; F# code still sees an immutable record.
    [<CLIMutable>]
    type MessageDto =
        { Content: string
          From: string
          Id: string
          Read: bool
          [<YamlMember(ScalarStyle = ScalarStyle.SingleQuoted)>]
          Timestamp: string
          Type: string }

    [<CLIMutable>]
    type InboxDto =
        { Messages: list<MessageDto> }

    let private toMessage (dto: MessageDto) =
        result {
            let! id = dto.Id |> MessageId.create
            let! from = dto.From |> Sender.create
            let content = dto.Content |> MessageContent.create
            let msgType = dto.Type |> MessageType.create
            let msgRead = dto.Read |> MessageRead.create
            let ts = dto.Timestamp |> Timestamp.create
            return
                { Message.Id = id
                  From = from
                  Content = content
                  Type = msgType
                  Read = msgRead
                  Timestamp = ts }
        }

    let private toDto (m: Message) : MessageDto =
        { MessageDto.Content = m.Content |> MessageContent.value
          From = m.From |> Sender.value
          Id = m.Id |> MessageId.value
          Read = m.Read |> MessageRead.value
          Timestamp = m.Timestamp |> Timestamp.value
          Type = m.Type |> MessageType.value }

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
                dto.Messages |> List.traverseResultM toMessage
        with ex ->
            Error $"inbox yaml parse failed: %s{ex.Message}"

    let serialize (messages: Message list) : string =
        let dto = { InboxDto.Messages = messages |> List.map toDto }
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
