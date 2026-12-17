namespace Eolent.FiscalCz.Message;

/// <summary>A signed request and the parts the vectors pin.</summary>
public sealed record SignedRequest(string Envelope, string CanonicalBody, string DigestValue, string CanonicalSignedInfo, string SignatureValue);
