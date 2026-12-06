using System;
using System.Linq;
using System.Xml.Linq;

namespace PSWSMan.Lib;

/// <summary>The response to a WinRS Command request.</summary>
internal sealed class WSManCommandResponse : IWSManPayload<WSManCommandResponse>
{
    /// <summary>The identifier of the command that was started.</summary>
    public Guid CommandId { get; }

    private WSManCommandResponse(Guid commandId)
    {
        CommandId = commandId;
    }

    /// <inheritdoc />
    public static WSManCommandResponse Parse(ReadOnlySpan<byte> data, Guid? relatesTo = null)
    {
        XElement body = WSManEnvelope.Parse(data, relatesTo, WSManAction.CommandResponse);

        XElement command = WSManEnvelope.RequireElement(body, WSManNamespace.rsp + "CommandResponse");
        XElement id = WSManEnvelope.RequireElement(command, WSManNamespace.rsp + "CommandId");
        if (body.Elements().Count() != 1 || command.Elements().Count() != 1)
            throw new WSManProtocolException("Invalid WinRS CommandResponse body.");
        Guid commandId = WSManEnvelope.ParseUuid(WSManEnvelope.Scalar(id));

        return new(commandId);
    }
}
