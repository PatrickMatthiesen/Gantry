using System;
using System.Buffers.Text;
using System.Linq;
using System.Xml.Linq;

namespace PSWSMan.Lib;

/// <summary>The response to a WinRS Send request.</summary>
internal sealed class WSManSendResponse : IWSManPayload<WSManSendResponse>
{
    private WSManSendResponse()
    { }

    /// <inheritdoc />
    public static WSManSendResponse Parse(ReadOnlySpan<byte> data, Guid? relatesTo = null)
    {
        XElement body = WSManEnvelope.Parse(data, relatesTo, WSManAction.SendResponse);
        XElement response = WSManEnvelope.RequireAcknowledgement(body, WSManNamespace.rsp + "SendResponse");
        // MS-WSMV 2.2.4.33 permits one optional DesiredStream of StreamType.
        XElement? stream = WSManEnvelope.OptionalElement(response, WSManNamespace.rsp + "DesiredStream");
        if (response.Elements().Count() != (stream is null ? 0 : 1))
            throw new WSManProtocolException("Invalid WinRS SendResponse content.");
        if (stream is not null)
        {
            if (stream.HasElements || string.IsNullOrWhiteSpace((string?)stream.Attribute("Name")) ||
                !Base64.IsValid(stream.Value.AsSpan()))
                throw new WSManProtocolException("Invalid WinRS desired stream.");

            foreach (XAttribute attribute in stream.Attributes().Where(a => !a.IsNamespaceDeclaration))
            {
                if (attribute.Name.Namespace != XNamespace.None ||
                    attribute.Name.LocalName is not ("Name" or "CommandId" or "End" or "Unit" or "EndUnit"))
                    throw new WSManProtocolException("Invalid WinRS desired stream attribute.");
                if (attribute.Name.LocalName is "End" or "EndUnit" &&
                    attribute.Value.Trim() is not ("true" or "false" or "0" or "1"))
                    throw new WSManProtocolException("Invalid WinRS desired stream attribute.");
            }
        }
        return new();
    }
}
