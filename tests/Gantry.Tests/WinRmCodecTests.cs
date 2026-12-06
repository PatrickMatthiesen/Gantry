using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using PSWSMan.Lib;
using Xunit;
using static PSWSMan.Lib.WSManNamespace;

namespace Gantry.Tests;

public sealed class WinRmCodecTests
{
    private static readonly Guid RequestId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ShellId = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid CommandId = new("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtherId = new("44444444-4444-4444-4444-444444444444");
    private const string ShellUri = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/cmd";

    [Theory]
    [InlineData("ShellId", false)]
    [InlineData("ShellID", true)]
    public void CreateAcceptsEndpointReference(string selectorName, bool includeShell)
    {
        var created = Created(selectorName);
        var envelope = Envelope(WSManAction.CreateResponse, created);
        if (includeShell)
            envelope.Element(s + "Body")!.Add(new XElement(rsp + "Shell",
                new XElement(rsp + "ShellId", ShellId),
                new XElement(rsp + "ResourceUri", ShellUri)));
        var response = WSManCreateResponse.Parse(Bytes(envelope), RequestId);
        Assert.Equal(ShellId, response.ShellId);
        Assert.Equal(ShellUri, response.ResourceUri);
        var selector = Assert.Single(response.Selectors.ToXml().Elements());
        Assert.Equal(selectorName, (string?)selector.Attribute("Name"));
        Assert.Equal($"uuid:{ShellId}", selector.Value);
    }

    [Fact]
    public void CreateAcceptsOptionalShellWithoutIdentifiers()
    {
        var response = WSManCreateResponse.Parse(Bytes(Envelope(WSManAction.CreateResponse,
            Created(), new XElement(rsp + "Shell", new XElement(rsp + "Name", "example")))), RequestId);
        Assert.Equal(ShellId, response.ShellId);
    }

    [Theory]
    [InlineData("ShellId")]
    [InlineData("ResourceUri")]
    public void CreateRejectsInconsistentOptionalShell(string field)
    {
        string value = field == "ShellId" ? OtherId.ToString() : "urn:other";
        var envelope = Envelope(WSManAction.CreateResponse, Created(),
            new XElement(rsp + "Shell", new XElement(rsp + field, value)));
        Assert.Throws<WSManProtocolException>(() => WSManCreateResponse.Parse(Bytes(envelope), RequestId));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("wrong name")]
    [InlineData("empty id")]
    [InlineData("non-scalar id")]
    [InlineData("wrong URI")]
    [InlineData("duplicate URI")]
    public void CreateRejectsInvalidEndpointReference(string problem)
    {
        var created = Created();
        var reference = created.Element(wsa + "ReferenceParameters")!;
        var selectors = reference.Element(wsman + "SelectorSet")!;
        var selector = selectors.Element(wsman + "Selector")!;
        switch (problem)
        {
            case "missing":
                selector.Remove();
                break;
            case "duplicate":
                selectors.Add(new XElement(selector));
                break;
            case "wrong name":
                selector.SetAttributeValue("Name", "Other");
                break;
            case "empty id":
                selector.Value = Guid.Empty.ToString();
                break;
            case "non-scalar id":
                selector.ReplaceNodes(new XElement("value", ShellId));
                break;
            case "wrong URI":
                reference.Element(wsman + "ResourceURI")!.Value = "urn:other";
                break;
            case "duplicate URI":
                reference.Add(new XElement(wsman + "ResourceURI", ShellUri));
                break;
        }

        Assert.Throws<WSManProtocolException>(() => WSManCreateResponse.Parse(
            Bytes(Envelope(WSManAction.CreateResponse, created)), RequestId));
    }

    [Fact]
    public void CommandResponseRequiresOneScalarNonemptyIdentifier()
    {
        var command = new XElement(rsp + "CommandResponse", new XElement(rsp + "CommandId", CommandId));
        var envelope = Envelope(WSManAction.CommandResponse, command);
        Assert.Equal(CommandId, WSManCommandResponse.Parse(Bytes(envelope), RequestId).CommandId);

        command.Add(new XElement(rsp + "CommandId", OtherId));
        Assert.Throws<WSManProtocolException>(() => WSManCommandResponse.Parse(Bytes(envelope), RequestId));
        command.ReplaceNodes(new XElement(rsp + "CommandId", Guid.Empty));
        Assert.Throws<WSManProtocolException>(() => WSManCommandResponse.Parse(Bytes(envelope), RequestId));
        command.ReplaceNodes(new XElement(rsp + "CommandId", new XElement("value", CommandId)));
        Assert.Throws<WSManProtocolException>(() => WSManCommandResponse.Parse(Bytes(envelope), RequestId));
    }

    [Fact]
    public void SendAcceptsEmptyAcknowledgementAndOptionalDesiredStream()
    {
        var response = new XElement(rsp + "SendResponse");
        var envelope = Envelope(WSManAction.SendResponse, response);
        Assert.NotNull(WSManSendResponse.Parse(Bytes(envelope), RequestId));

        response.Add(new XElement(rsp + "DesiredStream", new XAttribute("Name", "stdin")));
        Assert.NotNull(WSManSendResponse.Parse(Bytes(envelope), RequestId));

        var stream = response.Element(rsp + "DesiredStream")!;
        stream.SetAttributeValue("CommandId", CommandId);
        stream.SetAttributeValue("End", "true");
        stream.SetAttributeValue("Unit", "urn:example:record");
        stream.SetAttributeValue("EndUnit", "1");
        stream.Value = "YQ==";
        Assert.NotNull(WSManSendResponse.Parse(Bytes(envelope), RequestId));
    }

    [Fact]
    public void SignalAcceptsEmptyAcknowledgementAndExtensionElements()
    {
        var response = new XElement(rsp + "SignalResponse");
        var envelope = Envelope(WSManAction.SignalResponse, response);
        Assert.NotNull(WSManSignalResponse.Parse(Bytes(envelope), RequestId));
        response.Add(new XElement(XName.Get("Status", "urn:example:extension"), "completed"));
        Assert.NotNull(WSManSignalResponse.Parse(Bytes(envelope), RequestId));
    }

    [Theory]
    [InlineData("SendResponse", WSManAction.SendResponse)]
    [InlineData("SignalResponse", WSManAction.SignalResponse)]
    public void AcknowledgementRequiresMatchingBodyElement(string name, string action)
    {
        var response = new XElement(rsp + name);
        var unrelated = new XElement(rsp + "ReceiveResponse");
        Func<byte[], object> parse = name == "SendResponse"
            ? data => WSManSendResponse.Parse(data, RequestId)
            : data => WSManSignalResponse.Parse(data, RequestId);

        Assert.NotNull(parse(Bytes(Envelope(action, response))));
        Assert.Throws<WSManProtocolException>(() => parse(Bytes(Envelope(action, unrelated))));
        Assert.Throws<WSManProtocolException>(() => parse(Bytes(Envelope(action))));
        Assert.Throws<WSManProtocolException>(() => parse(Bytes(Envelope(action, response, new XElement(response)))));
        Assert.Throws<WSManProtocolException>(() => parse(Bytes(Envelope(action, response, unrelated))));
        Assert.Throws<WSManProtocolException>(() => parse(Bytes(Envelope(action, new XElement(rsp + name, unrelated)))));
    }

    [Fact]
    public void SendDesiredStreamRequiresSchemaCompatibleContent()
    {
        var stream = new XElement(rsp + "DesiredStream");
        var response = new XElement(rsp + "SendResponse", stream);
        var envelope = Envelope(WSManAction.SendResponse, response);
        Assert.Throws<WSManProtocolException>(() => WSManSendResponse.Parse(Bytes(envelope), RequestId));

        stream.SetAttributeValue("Name", "stdin");
        stream.SetAttributeValue("End", "yes");
        Assert.Throws<WSManProtocolException>(() => WSManSendResponse.Parse(Bytes(envelope), RequestId));
    }

    [Theory]
    [InlineData("duplicate action")]
    [InlineData("nested action")]
    [InlineData("duplicate body")]
    [InlineData("wrong correlation")]
    public void BothParsersValidateResponseEnvelope(string problem)
    {
        var create = Envelope(WSManAction.CreateResponse, Created());
        var receive = Envelope(WSManAction.ReceiveResponse, Receive());
        foreach (var envelope in new[] { create, receive })
        {
            var header = envelope.Element(s + "Header")!;
            switch (problem)
            {
                case "duplicate action":
                    header.Add(new XElement(header.Element(wsa + "Action")!));
                    break;
                case "nested action":
                    var action = header.Element(wsa + "Action")!;
                    action.ReplaceNodes(new XElement("value", action.Value));
                    break;
                case "duplicate body":
                    envelope.Add(new XElement(s + "Body"));
                    break;
                case "wrong correlation":
                    header.Element(wsa + "RelatesTo")!.Value = $"uuid:{OtherId}";
                    break;
            }
        }

        Assert.Throws<WSManProtocolException>(() => WSManCreateResponse.Parse(Bytes(create), RequestId));
        Assert.Throws<WSManProtocolException>(() => WSManReceiveResponse.Parse(Bytes(receive), RequestId, CommandId));
    }

    [Fact]
    public void ReceiveDecodesOrderedStreamsAndState()
    {
        var envelope = Envelope(WSManAction.ReceiveResponse, Receive(
            Stream("stdout", "aGVsbG8="),
            Stream("stderr", "d29ybGQ="),
            Stream("stdout", null),
            State(CommandId, new XElement(rsp + "ExitCode", 0))));
        var response = WSManReceiveResponse.Parse(Bytes(envelope), RequestId, CommandId);

        Assert.Equal(CommandState.Done, response.State);
        Assert.Equal(0, response.ExitCode);
        Assert.Collection(response.Chunks,
            chunk => { Assert.Equal("stdout", chunk.Name); Assert.Equal("hello"u8.ToArray(), chunk.Data); },
            chunk => { Assert.Equal("stderr", chunk.Name); Assert.Equal("world"u8.ToArray(), chunk.Data); },
            chunk => { Assert.Equal("stdout", chunk.Name); Assert.Empty(chunk.Data); });
    }

    [Theory]
    [InlineData("3221225786", unchecked((int)3221225786u))]
    [InlineData("4294967295", -1)]
    [InlineData("-1", -1)]
    public void ReceiveAcceptsSignedAndUnsigned32BitExitCodes(string value, int expected)
    {
        var envelope = Envelope(WSManAction.ReceiveResponse, Receive(
            State(CommandId, new XElement(rsp + "ExitCode", value))));
        var response = WSManReceiveResponse.Parse(Bytes(envelope), RequestId, CommandId);
        Assert.Equal(expected, response.ExitCode);
    }

    [Fact]
    public void ReceiveAllowsEmptyResponse()
    {
        var response = WSManReceiveResponse.Parse(Bytes(Envelope(WSManAction.ReceiveResponse, Receive())),
            RequestId, CommandId);
        Assert.Null(response.State);
        Assert.Empty(response.Chunks);
    }

    [Fact]
    public void ReceiveWithoutExpectedCommandAllowsShellOutput()
    {
        var stream = Stream("stdout", "aGVsbG8=");
        stream.Attribute("CommandId")!.Remove();
        var response = WSManReceiveResponse.Parse(Bytes(Envelope(WSManAction.ReceiveResponse, Receive(stream))), RequestId);
        Assert.Equal("hello"u8.ToArray(), Assert.Single(response.Chunks).Data);
    }

    [Theory]
    [InlineData("different stream")]
    [InlineData("missing stream id")]
    [InlineData("different state")]
    [InlineData("missing state id")]
    [InlineData("duplicate state")]
    [InlineData("missing state")]
    [InlineData("duplicate exit code")]
    [InlineData("nested exit code")]
    public void ReceiveRejectsInvalidCommandFields(string problem)
    {
        var stream = Stream("stdout", "aGVsbG8=");
        var state = State(CommandId);
        var response = Receive(stream, state);
        switch (problem)
        {
            case "different stream":
                stream.SetAttributeValue("CommandId", OtherId);
                break;
            case "missing stream id":
                stream.Attribute("CommandId")!.Remove();
                break;
            case "different state":
                state.SetAttributeValue("CommandId", OtherId);
                break;
            case "missing state id":
                state.Attribute("CommandId")!.Remove();
                break;
            case "duplicate state":
                response.Add(new XElement(state));
                break;
            case "missing state":
                state.Attribute("State")!.Remove();
                break;
            case "duplicate exit code":
                state.Add(new XElement(rsp + "ExitCode", 0), new XElement(rsp + "ExitCode", 0));
                break;
            case "nested exit code":
                state.Add(new XElement(rsp + "ExitCode", new XElement("value", 0)));
                break;
        }

        var error = Assert.Throws<WSManProtocolException>(() => WSManReceiveResponse.Parse(
            Bytes(Envelope(WSManAction.ReceiveResponse, response)), RequestId, CommandId));
        Assert.DoesNotContain("aGVsbG8=", error.ToString());
    }

    [Fact]
    public void ReceivePreservesTimeoutFaultCode()
    {
        var fault = new XElement(s + "Fault",
            new XElement(s + "Code", new XElement(s + "Value", "s:Receiver")),
            new XElement(s + "Reason", new XElement(s + "Text", "Example timeout")),
            new XElement(s + "Detail", new XElement(wsmanfault + "WSManFault",
                new XAttribute("Code", "2150858793"), new XElement(wsmanfault + "Message", "Example fault detail"))));
        var envelope = Envelope(WSManAction.Fault, fault);
        var error = Assert.Throws<WSManFault>(() => WSManReceiveResponse.Parse(Bytes(envelope), RequestId, CommandId));
        Assert.Equal(unchecked((int)2150858793u), error.WSManFaultCode);
        Assert.DoesNotContain("Example fault detail", error.ToString());
        Assert.Throws<WSManProtocolException>(() =>
            WSManReceiveResponse.Parse(Bytes(envelope), OtherId, CommandId));
    }

    [Fact]
    public void NormalAndStreamingParsersEnforceXmlLimits()
    {
        var create = Envelope(WSManAction.CreateResponse, Created());
        var receive = Envelope(WSManAction.ReceiveResponse, Receive());

        Assert.Throws<WSManProtocolException>(() => WSManCreateResponse.Parse(WithDtd(create), RequestId));
        Assert.Throws<WSManProtocolException>(() => WSManReceiveResponse.Parse(WithDtd(receive), RequestId, CommandId));

        create.Element(s + "Header")!.Add(NestedElements());
        receive.Element(s + "Header")!.Add(NestedElements());
        Assert.Throws<WSManProtocolException>(() => WSManCreateResponse.Parse(Bytes(create), RequestId));
        Assert.Throws<WSManProtocolException>(() => WSManReceiveResponse.Parse(Bytes(receive), RequestId, CommandId));
    }

    [Fact]
    public void RetainedPsrpParserEnforcesXmlLimits()
    {
        var obj = new XElement("Obj", new XElement("MS",
            new XElement("Version", new XAttribute("N", "protocolversion"), "2.3")));
        Assert.Equal(new Version(2, 3), PSRPMessage.GetProtocolVersion(PsrpMessage(Bytes(obj))));
        Assert.Throws<FormatException>(() => PSRPMessage.GetProtocolVersion(PsrpMessage(WithDtd(obj))));
        obj.Add(NestedElements());
        Assert.Throws<FormatException>(() => PSRPMessage.GetProtocolVersion(PsrpMessage(Bytes(obj))));
    }

    [Fact]
    public void VendoredTypesAreNotExported()
        => Assert.DoesNotContain(typeof(WSManCreateResponse).Assembly.GetExportedTypes(),
            type => type.Namespace == "PSWSMan.Lib");

    private static XElement Envelope(string action, params XElement[] children) =>
        new(s + "Envelope",
            new XElement(s + "Header", new XElement(wsa + "Action", action),
                new XElement(wsa + "RelatesTo", $"uuid:{RequestId}")),
            new XElement(s + "Body", children));

    private static XElement Created(string selectorName = "ShellId") =>
        new(wst + "ResourceCreated",
            new XElement(wsa + "Address", "http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous"),
            new XElement(wsa + "ReferenceParameters",
                new XElement(wsman + "ResourceURI", ShellUri),
                new XElement(wsman + "SelectorSet",
                    new XElement(wsman + "Selector", new XAttribute("Name", selectorName), $"uuid:{ShellId}"))));

    private static XElement Receive(params XElement[] elements) =>
        new(rsp + "ReceiveResponse", new XAttribute("SequenceId", 0), elements);

    private static XElement Stream(string name, string? content) =>
        new(rsp + "Stream", new XAttribute("Name", name), new XAttribute("CommandId", CommandId), content);

    private static XElement State(Guid id, params XElement[] elements) =>
        new(rsp + "CommandState", new XAttribute("State", CommandState.Done),
            new XAttribute("CommandId", id), elements);

    private static byte[] Bytes(XElement xml) => Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting));

    private static byte[] WithDtd(XElement xml) =>
        Encoding.UTF8.GetBytes($"<!DOCTYPE {xml.Name.LocalName}>{xml.ToString(SaveOptions.DisableFormatting)}");

    private static XElement NestedElements()
    {
        var root = new XElement("extension");
        var current = root;
        for (var i = 0; i < 65; i++)
        {
            var child = new XElement("item");
            current.Add(child);
            current = child;
        }
        return root;
    }

    private static byte[] PsrpMessage(byte[] xml)
    {
        byte[] message = new byte[40 + xml.Length];
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(4), PSRPMessageType.SessionCapability);
        xml.CopyTo(message, 40);
        return message;
    }
}
