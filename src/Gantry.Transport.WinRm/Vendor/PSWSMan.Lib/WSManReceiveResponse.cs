using System;
using System.Collections.Generic;
using System.Xml.Linq;
using System.Xml;
using System.Security.Cryptography;
using System.Globalization;
using System.IO;
using System.Linq;

namespace PSWSMan.Lib;

/// <summary>One rsp:Stream element of a Receive response.</summary>
/// <param name="Name">The name of the stream, e.g. stdout.</param>
/// <param name="Data">The decoded bytes of the chunk.</param>
internal sealed record WSManStreamChunk(string Name, byte[] Data);

/// <summary>The response to a WinRS Receive request.</summary>
internal sealed class WSManReceiveResponse : IWSManPayload<WSManReceiveResponse>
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
        => Parse(data, relatesTo, null);

    /// <summary>Parses a Receive response and checks the command identifier when provided.</summary>
    public static WSManReceiveResponse Parse(ReadOnlySpan<byte> data, Guid? relatesTo, Guid? expectedCommandId)
    {
        // Read stream content directly into mutable bytes, without creating an XML
        // tree or string containing the base64 file payload.
        if (data.IsEmpty || data.Length > WSManEnvelope.MaxEnvelopeSize)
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
                    using XmlReader reader = WSManEnvelope.CreateBoundedReader(stream);
                    reader.MoveToContent();
                    reader.ReadStartElement("Envelope", WSManNamespace.s.NamespaceName);
                    reader.MoveToContent();
                    if (!reader.IsStartElement("Header", WSManNamespace.s.NamespaceName))
                        throw new WSManProtocolException("Missing WSMan response header.");
                    var header = (XElement)XNode.ReadFrom(reader);
                    string action = WSManEnvelope.ParseHeader(header, relatesTo);

                    reader.MoveToContent();
                    reader.ReadStartElement("Body", WSManNamespace.s.NamespaceName);
                    reader.MoveToContent();
                    if (action == WSManAction.Fault || action == WSManAction.FaultAddressing)
                    {
                        if (!reader.IsStartElement("Fault", WSManNamespace.s.NamespaceName))
                            throw new WSManProtocolException("Missing WSMan fault.");
                        var fault = (XElement)XNode.ReadFrom(reader);
                        ReadEnvelopeEnd(reader);
                        throw WSManFault.FromPayload(new XElement(WSManNamespace.s + "Body", fault));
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

                                ValidateCommandId(reader.GetAttribute("CommandId"), expectedCommandId);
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
                                if (state is not null)
                                    throw new WSManProtocolException("Duplicate WinRS command state.");
                                var command = (XElement)XNode.ReadFrom(reader);
                                ValidateCommandId((string?)command.Attribute("CommandId"), expectedCommandId);
                                state = (string?)command.Attribute("State");
                                if (state is not (CommandState.Done or CommandState.Pending or CommandState.Running))
                                    throw new WSManProtocolException("Invalid WinRS command state.");
                                XElement? raw = WSManEnvelope.OptionalElement(command, WSManNamespace.rsp + "ExitCode");
                                if (command.Elements().Count() != (raw is null ? 0 : 1))
                                    throw new WSManProtocolException("Unexpected WinRS command state content.");
                                if (raw is not null)
                                {
                                    string value = WSManEnvelope.Scalar(raw);
                                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exit))
                                    {
                                        if (!uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsigned))
                                            throw new WSManProtocolException("Invalid WinRS exit status.");
                                        // Preserve the bit pattern of DWORD process exit codes in the signed result.
                                        exit = unchecked((int)unsigned);
                                    }
                                    exitCode = exit;
                                }
                            }
                            else
                                throw new WSManProtocolException("Unexpected WinRS ReceiveResponse element.");
                        }
                        reader.ReadEndElement();
                    }
                    ReadEnvelopeEnd(reader);

                    return new(state, exitCode, chunks);
                }
            }
        }
        catch (Exception error)
        {
            foreach (var chunk in chunks)
                CryptographicOperations.ZeroMemory(chunk.Data);
            if (error is WSManFault or WSManProtocolException)
                throw;
            // Never expose XML parser details or server data.
            throw new WSManProtocolException("Invalid WinRS Receive response.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static void ValidateCommandId(string? value, Guid? expected)
    {
        // CommandId is absent for shell-level output, but is mandatory for
        // output or status pertaining to a command.
        Guid? actual = value is null ? null : WSManEnvelope.ParseUuid(value);
        if (expected is not null && actual != expected)
            throw new WSManProtocolException("WinRS command identifier mismatch.");
    }

    private static void ReadEnvelopeEnd(XmlReader reader)
    {
        reader.MoveToContent();
        if (reader.NodeType != XmlNodeType.EndElement || reader.LocalName != "Body" ||
            reader.NamespaceURI != WSManNamespace.s.NamespaceName)
            throw new WSManProtocolException("Invalid WSMan body structure.");
        reader.ReadEndElement();
        reader.MoveToContent();
        if (reader.NodeType != XmlNodeType.EndElement || reader.LocalName != "Envelope" ||
            reader.NamespaceURI != WSManNamespace.s.NamespaceName)
            throw new WSManProtocolException("Invalid WSMan envelope structure.");
        reader.ReadEndElement();
        if (reader.MoveToContent() != XmlNodeType.None)
            throw new WSManProtocolException("Unexpected content after WSMan envelope.");
    }
}
