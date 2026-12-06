using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace PSWSMan.Lib;

/// <summary>Helpers for parsing and validating the common parts of a WSMan response envelope.</summary>
internal static class WSManEnvelope
{
    internal const int MaxEnvelopeSize = 150 * 1024;
    private const int MaxXmlDepth = 64;

    private static readonly XmlReaderSettings s_readerSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreWhitespace = true,
        MaxCharactersInDocument = MaxEnvelopeSize,
    };

    // Check depth before building any XML tree or decoding stream data. The first
    // pass never reads node values, so it does not create a string of stream data.
    internal static XmlReader CreateBoundedReader(Stream stream)
    {
        using (XmlReader check = XmlReader.Create(stream, s_readerSettings))
        {
            while (check.Read())
            {
                if (check.Depth > MaxXmlDepth)
                    throw new XmlException("XML depth exceeds the protocol limit.");
            }
        }

        stream.Position = 0;
        return XmlReader.Create(stream, s_readerSettings);
    }

    /// <summary>Parses a raw WSMan response and validates the common header values.</summary>
    public static XElement Parse(
        ReadOnlySpan<byte> data,
        Guid? relatesTo = null,
        string? expectedAction = null)
    {
        if (data.IsEmpty || data.Length > MaxEnvelopeSize)
            throw new WSManProtocolException("Invalid WSMan response envelope size.");

        XElement envelope;
        try
        {
            unsafe
            {
                fixed (byte* ptr = data)
                {
                    using UnmanagedMemoryStream stream = new(ptr, data.Length);
                    using XmlReader reader = CreateBoundedReader(stream);
                    envelope = XElement.Load(reader);
                    if (reader.MoveToContent() != XmlNodeType.None)
                        throw new WSManProtocolException("Unexpected content after WSMan envelope.");
                }
            }
        }
        catch (XmlException)
        {
            throw new WSManProtocolException("Received invalid WSMan XML.");
        }

        if (envelope.Name != WSManNamespace.s + "Envelope")
            throw new WSManProtocolException("Invalid WSMan envelope root.");

        XElement header = RequireElement(envelope, WSManNamespace.s + "Header");
        XElement body = RequireElement(envelope, WSManNamespace.s + "Body");
        if (!envelope.Elements().SequenceEqual(new[] { header, body }))
            throw new WSManProtocolException("Invalid WSMan envelope structure.");

        RequireContainer(body);
        string action = ParseHeader(header, relatesTo);
        if (action == WSManAction.Fault || action == WSManAction.FaultAddressing)
            throw WSManFault.FromPayload(body);
        if (expectedAction is not null && action != expectedAction)
            throw new WSManProtocolException("Unexpected WSMan response action.");

        return body;
    }

    internal static string ParseHeader(XElement header, Guid? relatesTo)
    {
        string action = Scalar(RequireElement(header, WSManNamespace.wsa + "Action"));
        XElement? related = OptionalElement(header, WSManNamespace.wsa + "RelatesTo");
        Guid? actual = related is null ? null : ParseUuid(Scalar(related));
        if (relatesTo is not null && actual != relatesTo)
            throw new WSManProtocolException("WSMan response correlation mismatch.");
        return action;
    }

    internal static void RequireContainer(XElement element)
    {
        if (element.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
            throw new WSManProtocolException("Invalid WSMan element content.");
    }

    internal static XElement? OptionalElement(XElement parent, XName name)
    {
        RequireContainer(parent);
        using var matches = parent.Elements(name).GetEnumerator();
        if (!matches.MoveNext())
            return null;
        XElement result = matches.Current;
        if (matches.MoveNext())
            throw new WSManProtocolException("Duplicate WSMan element.");
        return result;
    }

    internal static XElement RequireElement(XElement parent, XName name)
        => OptionalElement(parent, name)
            ?? throw new WSManProtocolException("Missing required WSMan element.");

    internal static XElement RequireAcknowledgement(XElement body, XName name)
    {
        XElement response = RequireElement(body, name);
        if (body.Elements().Count() != 1 || response.Attributes().Any(a => !a.IsNamespaceDeclaration))
            throw new WSManProtocolException("Invalid WinRS acknowledgement body.");
        RequireContainer(response);
        return response;
    }

    internal static string Scalar(XElement element)
    {
        if (element.HasElements || string.IsNullOrWhiteSpace(element.Value))
            throw new WSManProtocolException("Invalid WSMan scalar value.");
        return element.Value.Trim();
    }

    /// <summary>Parses a uuid:XXX reference value into a nonempty Guid.</summary>
    public static Guid ParseUuid(string value)
    {
        ReadOnlySpan<char> raw = value.AsSpan().Trim();
        if (raw.StartsWith("uuid:", StringComparison.OrdinalIgnoreCase))
            raw = raw[5..];

        if (!Guid.TryParse(raw, out Guid result) || result == Guid.Empty)
            throw new WSManProtocolException("Invalid WSMan UUID.");

        return result;
    }
}
