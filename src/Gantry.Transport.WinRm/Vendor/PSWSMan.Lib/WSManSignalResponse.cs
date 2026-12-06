using System;
using System.Linq;
using System.Xml.Linq;

namespace PSWSMan.Lib;

/// <summary>The response to a WinRS Signal request.</summary>
internal sealed class WSManSignalResponse : IWSManPayload<WSManSignalResponse>
{
    private WSManSignalResponse()
    { }

    /// <inheritdoc />
    public static WSManSignalResponse Parse(ReadOnlySpan<byte> data, Guid? relatesTo = null)
    {
        XElement body = WSManEnvelope.Parse(data, relatesTo, WSManAction.SignalResponse);
        XElement response = WSManEnvelope.RequireAcknowledgement(body, WSManNamespace.rsp + "SignalResponse");
        // MS-WSMV 2.2.4.39 allows extension elements from other namespaces.
        if (response.Elements().Any(e => e.Name.Namespace == WSManNamespace.rsp ||
            e.Name.Namespace == XNamespace.None))
            throw new WSManProtocolException("Invalid WinRS SignalResponse content.");
        return new();
    }
}
