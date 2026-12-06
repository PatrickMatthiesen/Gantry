using System;
using System.Collections.Generic;
using System.Xml.Linq;
using System.Xml;
using System.Security.Cryptography;
using System.Globalization;
using System.IO;

namespace PSWSMan.Lib;

/// <summary>One rsp:Stream element of a Receive response.</summary>
/// <param name="Name">The name of the stream, e.g. stdout.</param>
/// <param name="Data">The decoded bytes of the chunk.</param>
public sealed record WSManStreamChunk(string Name, byte[] Data);

/// <summary>The response to a WinRS Receive request.</summary>
public sealed class WSManReceiveResponse : IWSManPayload<WSManReceiveResponse>
{
    /// <summary>The state URI of the command, if returned, see <see cref="CommandState"/> for known values.</summary>
    public string? State { get; }

    /// <summary>The exit code of the command, if it has finished.</summary>
    public int? ExitCode { get; }

    /// <summary>Every chunk of output in the order the server returned it, across all streams.</summary>
    public IReadOnlyList<WSManStreamChunk> Chunks { get; }

    private WSManReceiveResponse(string? state, int? exitCode, IReadOnlyList<WSManStreamChunk> chunks)
    {
        State = state;
        ExitCode = exitCode;
        Chunks = chunks;
    }

    /// <inheritdoc />
    public static WSManReceiveResponse Parse(ReadOnlySpan<byte> data, Guid? relatesTo = null)
    {
        // Read stream content directly into mutable bytes, without creating an XML
        // tree or string containing the base64 file payload.
        if (data.IsEmpty || data.Length > 150 * 1024)
            throw new WSManProtocolException("Invalid WSMan response envelope size.");
        List<WSManStreamChunk> chunks = new();
        byte[] buffer = new byte[data.Length];
        try
        {
            unsafe
            {
                fixed (byte* ptr = data)
                {
                    using UnmanagedMemoryStream stream = new(ptr, data.Length);
                    using XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                        IgnoreWhitespace = true,
                        MaxCharactersInDocument = 150 * 1024
                    });
                    reader.MoveToContent();
                    reader.ReadStartElement("Envelope", WSManNamespace.s.NamespaceName);
                    reader.MoveToContent();
                    if (!reader.IsStartElement("Header", WSManNamespace.s.NamespaceName))
                        throw new WSManProtocolException("Missing WSMan response header.");
                    var header = (XElement)XNode.ReadFrom(reader);
                    var action = header.Element(WSManNamespace.wsa + "Action")?.Value;
                    if (relatesTo is not null &&
                        (header.Element(WSManNamespace.wsa + "RelatesTo") is not { } related ||
                         WSManEnvelope.ParseUuid(related.Value) != relatesTo))
                        throw new WSManProtocolException("WSMan response correlation mismatch.");

                    reader.MoveToContent();
                    reader.ReadStartElement("Body", WSManNamespace.s.NamespaceName);
                    reader.MoveToContent();
                    if (action == WSManAction.Fault || action == WSManAction.FaultAddressing)
                    {
                        if (!reader.IsStartElement("Fault", WSManNamespace.s.NamespaceName))
                            throw new WSManProtocolException("Missing WSMan fault.");
                        int? code = null;
                        using (var fault = reader.ReadSubtree())
                        {
                            while (fault.Read())
                            {
                                if (fault.IsStartElement("WSManFault", WSManNamespace.wsmanfault.NamespaceName) &&
                                    uint.TryParse(fault.GetAttribute("Code"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                                    code = unchecked((int)parsed);
                            }
                        }

                        throw new WSManFault("Received a WSMan fault.", null, null, null, null, code, null, null);
                    }
                    if (action != WSManAction.ReceiveResponse)
                        throw new WSManProtocolException("Unexpected WSMan response action.");

                    string? state = null;
                    int? exitCode = null;
                    var empty = reader.IsEmptyElement;
                    reader.ReadStartElement("ReceiveResponse", WSManNamespace.rsp.NamespaceName);
                    if (!empty)
                    {
                        while (reader.MoveToContent() == XmlNodeType.Element)
                        {
                            if (reader.IsStartElement("Stream", WSManNamespace.rsp.NamespaceName))
                            {
                                var name = reader.GetAttribute("Name");
                                if (name is not ("stdout" or "stderr"))
                                    throw new WSManProtocolException("Unexpected WinRS stream.");

                                int length = 0;
                                int read;
                                do
                                {
                                    if (length == buffer.Length)
                                        throw new WSManProtocolException("WinRS stream exceeds its envelope.");
                                    read = reader.ReadElementContentAsBase64(buffer, length, buffer.Length - length);
                                    length += read;
                                } while (read != 0);
                                chunks.Add(new(name, buffer.AsSpan(0, length).ToArray()));
                                CryptographicOperations.ZeroMemory(buffer.AsSpan(0, length));
                            }
                            else if (reader.IsStartElement("CommandState", WSManNamespace.rsp.NamespaceName))
                            {
                                var command = (XElement)XNode.ReadFrom(reader);
                                state = command.Attribute("State")?.Value;
                                var raw = command.Element(WSManNamespace.rsp + "ExitCode")?.Value;
                                if (!string.IsNullOrWhiteSpace(raw))
                                {
                                    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exit))
                                        throw new WSManProtocolException("Invalid WinRS exit status.");
                                    exitCode = exit;
                                }
                            }
                            else
                                reader.Skip();
                        }
                        reader.ReadEndElement();
                    }
                    reader.MoveToContent();
                    reader.ReadEndElement(); // Body
                    reader.MoveToContent();
                    reader.ReadEndElement(); // Envelope
                    if (reader.MoveToContent() != XmlNodeType.None)
                        throw new WSManProtocolException("Unexpected content after WSMan envelope.");

                    return new(state, exitCode, chunks);
                }
            }
        }
        catch (Exception error)
        {
            foreach (var chunk in chunks)
                CryptographicOperations.ZeroMemory(chunk.Data);
            if (error is WSManFault)
                throw;
            // Never expose XML parser details or server data.
            throw new WSManProtocolException("Invalid WinRS Receive response.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
