namespace Eolent.FiscalCz.Message;

/// <summary>The names of the public interface (WSDL and XSD, interface 4.1) and of the signature profile of the hub's vectors.</summary>
public static class EetNames
{
    /// <summary>The target namespace of the public XSD.</summary>
    public const string Namespace = "http://fs.gov.cz/eet/schema/v4";

    /// <summary>The SOAPAction of the operation OdeslaniTrzby: a name in the public WSDL, not an address.</summary>
    public const string SoapAction = "http://fs.gov.cz/eet/OdeslaniTrzby";

    internal const string Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    internal const string Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    internal const string Wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    internal const string Ds = "http://www.w3.org/2000/09/xmldsig#";
    internal const string ExcC14N = "http://www.w3.org/2001/10/xml-exc-c14n#";
    internal const string RsaSha256 = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256";
    internal const string Sha256 = "http://www.w3.org/2001/04/xmlenc#sha256";
    internal const string X509Token = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-x509-token-profile-1.0#X509v3";
    internal const string Base64Binary = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary";
    internal const string BodyId = "id-body";
    internal const string TokenId = "id-token";
}
