using System;
using System.Xml.Linq;

namespace PSWSMan.Lib;

/// <summary>An exception representing a fault returned by the WSMan server.</summary>
public class WSManFault : WSManException
{
    /// <summary>The SOAP fault code.</summary>
    public string? Code { get; }

    /// <summary>The SOAP fault subcode.</summary>
    public string? SubCode { get; }

    /// <summary>The SOAP fault reason text.</summary>
    public string? Reason { get; }

    /// <summary>The WSMan fault detail URI.</summary>
    public string? FaultDetail { get; }

    /// <summary>The WSMan error code.</summary>
    public int? WSManFaultCode { get; }

    /// <summary>The machine that reported the fault.</summary>
    public string? Machine { get; }

    /// <summary>The WSMan fault message.</summary>
    public string? FaultMessage { get; }

    /// <summary>Creates a new WSMan fault.</summary>
    public WSManFault() { }

    /// <summary>Creates a new WSMan fault with a message.</summary>
    /// <param name="message">The error message.</param>
    public WSManFault(string message) : base(message) { }

    /// <summary>Creates a new WSMan fault with a message and inner exception.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this fault.</param>
    public WSManFault(string message, Exception innerException) :
        base(message, innerException)
    { }

    internal WSManFault(string message, string? code, string? subCode, string? reason, string? faultDetail,
        int? wsmanFaultCode, string? machine, string? faultMessage) : base(message)
    {
        Code = code;
        SubCode = subCode;
        Reason = reason;
        FaultDetail = faultDetail;
        WSManFaultCode = wsmanFaultCode;
        Machine = machine;
        FaultMessage = faultMessage;
    }

    internal static WSManFault FromPayload(XElement body)
    {
        XElement fault = body.Element(WSManNamespace.s + "Fault")
            ?? throw new WSManProtocolException("WSMan fault response is missing the s:Fault element");

        XElement? wsmanFault = fault.Element(WSManNamespace.s + "Detail")?
            .Element(WSManNamespace.wsmanfault + "WSManFault");
        int? wsmanFaultCode = uint.TryParse(wsmanFault?.Attribute("Code")?.Value, out var tempCode)
            ? (int?)tempCode : null;

        return new WSManFault("Received a WSMan fault.", null, null, null, null, wsmanFaultCode, null, null);
    }
}
