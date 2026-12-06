using System;
using System.Linq;
using System.Xml.Linq;

namespace PSWSMan.Lib;

/// <summary>The response to a WinRS shell Create request.</summary>
internal sealed class WSManCreateResponse : IWSManPayload<WSManCreateResponse>
{
    /// <summary>The selectors that identify the created shell.</summary>
    public SelectorSet Selectors { get; }

    /// <summary>The identifier of the created shell.</summary>
    public Guid ShellId { get; }

    /// <summary>The resource URI of the created shell.</summary>
    public string ResourceUri { get; }

    private WSManCreateResponse(SelectorSet selectors, Guid shellId, string resourceUri)
    {
        Selectors = selectors;
        ShellId = shellId;
        ResourceUri = resourceUri;
    }

    /// <inheritdoc />
    public static WSManCreateResponse Parse(ReadOnlySpan<byte> data, Guid? relatesTo = null)
    {
        XElement body = WSManEnvelope.Parse(data, relatesTo, WSManAction.CreateResponse);

        XElement created = WSManEnvelope.RequireElement(body, WSManNamespace.wst + "ResourceCreated");
        XElement reference = WSManEnvelope.RequireElement(created, WSManNamespace.wsa + "ReferenceParameters");
        string resourceUri = WSManEnvelope.Scalar(WSManEnvelope.RequireElement(reference, WSManNamespace.wsman + "ResourceURI"));
        if (resourceUri != WSManNamespace.rsp.NamespaceName + "/cmd")
            throw new WSManProtocolException("Unexpected WinRS resource URI.");

        XElement selectors = WSManEnvelope.RequireElement(reference, WSManNamespace.wsman + "SelectorSet");
        WSManEnvelope.RequireContainer(selectors);
        XElement[] entries = selectors.Elements().ToArray();
        if (entries.Length != 1 || entries[0].Name != WSManNamespace.wsman + "Selector" ||
            !string.Equals((string?)entries[0].Attribute("Name"), "ShellId", StringComparison.OrdinalIgnoreCase))
            throw new WSManProtocolException("Invalid WinRS shell selector.");

        string selectorValue = WSManEnvelope.Scalar(entries[0]);
        Guid shellId = WSManEnvelope.ParseUuid(selectorValue);

        XElement? shell = WSManEnvelope.OptionalElement(body, WSManNamespace.rsp + "Shell");
        if (body.Elements().Count() != (shell is null ? 1 : 2))
            throw new WSManProtocolException("Invalid WinRS CreateResponse body.");
        if (shell is not null)
        {
            XElement? id = WSManEnvelope.OptionalElement(shell, WSManNamespace.rsp + "ShellId");
            XElement? uri = WSManEnvelope.OptionalElement(shell, WSManNamespace.rsp + "ResourceUri");
            if (id is not null && WSManEnvelope.ParseUuid(WSManEnvelope.Scalar(id)) != shellId)
                throw new WSManProtocolException("WinRS shell identifier mismatch.");
            if (uri is not null && WSManEnvelope.Scalar(uri) != resourceUri)
                throw new WSManProtocolException("WinRS shell resource URI mismatch.");
        }

        // Copy only the validated selector, not arbitrary response attributes.
        SelectorSet result = new();
        result.Add((string)entries[0].Attribute("Name")!, selectorValue);
        return new(result, shellId, resourceUri);
    }
}
