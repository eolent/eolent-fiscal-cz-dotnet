using System.Security.Cryptography.X509Certificates;

namespace Eolent.FiscalCz.Message;

/// <summary>Why an acknowledgement's signature was not accepted (PRD T8). Any of them makes the answer "no answer", a transient failure.</summary>
public enum AuthoritySignatureFailure
{
    /// <summary>The signature is accepted.</summary>
    None = 0,

    /// <summary>The digest or the signature does not verify, or the envelope is not a signed one.</summary>
    Signature,

    /// <summary>The signer's certificate is not valid at the time of the check.</summary>
    SignerExpired,

    /// <summary>The signer's common name is not the expected one.</summary>
    Subject,

    /// <summary>The signer does not chain to a trusted root.</summary>
    Chain,
}

/// <summary>The trust the sidecar holds for the authority's acknowledgements: deployment configuration, never a constant.</summary>
/// <param name="Roots">The trusted roots.</param>
/// <param name="Intermediates">The intermediate certificates the chain may use.</param>
/// <param name="SubjectCommonName">The common name the signer must have.</param>
public sealed record AuthorityTrust(IReadOnlyList<X509Certificate2> Roots, IReadOnlyList<X509Certificate2> Intermediates, string SubjectCommonName);

/// <summary>Checks the signature of an acknowledgement: it verifies, the signer is valid and has the expected subject, and chains to a trusted root.</summary>
public static class AuthoritySignatureCheck
{
    /// <summary>Checks an answer envelope at a given time; <see cref="AuthoritySignatureFailure.None"/> means accepted.</summary>
    public static AuthoritySignatureFailure Check(string envelope, AuthorityTrust trust, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(trust);
        var verified = EnvelopeVerifier.Verify(envelope);
        if (!verified.Ok || verified.Signer is null)
        {
            return AuthoritySignatureFailure.Signature;
        }

        var signer = verified.Signer;
        if (now < signer.NotBefore || now > signer.NotAfter)
        {
            return AuthoritySignatureFailure.SignerExpired;
        }

        if (signer.GetNameInfo(X509NameType.SimpleName, false) != trust.SubjectCommonName)
        {
            return AuthoritySignatureFailure.Subject;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        foreach (var root in trust.Roots)
        {
            chain.ChainPolicy.CustomTrustStore.Add(root);
        }

        foreach (var intermediate in trust.Intermediates)
        {
            chain.ChainPolicy.ExtraStore.Add(intermediate);
        }

        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        return chain.Build(signer) ? AuthoritySignatureFailure.None : AuthoritySignatureFailure.Chain;
    }
}
