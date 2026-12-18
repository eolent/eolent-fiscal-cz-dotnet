using System.Security.Cryptography.X509Certificates;
using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Outbox;

namespace Eolent.FiscalCz.Client;

/// <summary>What one attempt did, with what a person may later look at (PRD O4).</summary>
/// <param name="Outcome">What the answer means for the sale.</param>
/// <param name="Request">The signed request; null when a local check rejected the sale before it was built.</param>
/// <param name="Call">The call; null when no call was made.</param>
/// <param name="LocalProblems">The local checks that failed, if any.</param>
public sealed record AttemptResult(AnswerOutcome Outcome, SignedRequest? Request, CallResult? Call, IReadOnlyList<LocalCheckProblem> LocalProblems);

/// <summary>Runs one attempt of one sale: the local checks, the signed message, the call and the decision on the answer. A local rejection makes no call.</summary>
public sealed class AttemptSender
{
    private readonly EetClient _client;
    private readonly AuthorityTrust _trust;
    private readonly EetEnvironment _environment;

    /// <summary>Makes a sender for one taxpayer's environment.</summary>
    public AttemptSender(EetClient client, AuthorityTrust trust, EetEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(trust);
        _client = client;
        _trust = trust;
        _environment = environment;
    }

    /// <summary>Sends an attempt of a sale. <paramref name="plan"/> carries the new uuid_zpravy and prvni_zaslani of the outbox (T1).</summary>
    public async Task<AttemptResult> SendAsync(SaleValues sale, AttemptPlan plan, X509Certificate2 taxpayerCertificate, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(taxpayerCertificate);
        var problems = LocalChecks.Sale(sale).ToList();
        problems.AddRange(LocalChecks.Uuid(plan.UuidZpravy));
        if (TaxpayerCertificateCheck.Check(taxpayerCertificate, sale.EicPopl, now) is { } certificateProblem)
        {
            problems.Add(new LocalCheckProblem("certificate", certificateProblem == "expired" ? "The taxpayer's certificate has expired." : "The certificate's common name is not the taxpayer's EIC."));
        }

        SignedRequest? request = null;
        if (problems.Count == 0)
        {
            request = EetRequestSigner.Sign(EetRequestSigner.BodyXml(new AttemptHeader(plan.UuidZpravy, now, plan.PrvniZaslani), sale), taxpayerCertificate);
            problems.AddRange(LocalChecks.Envelope(request.Envelope));
        }

        if (problems.Count > 0)
        {
            return new AttemptResult(new AnswerOutcome(AnswerOutcomeKind.Rejected, null, false, false, null, [], LocalCheck: true), request, null, problems);
        }

        var call = await _client.SendAsync(request!.Envelope, cancellationToken).ConfigureAwait(false);
        var outcome = call.Status == CallStatus.Answered
            ? AnswerClassifier.Operational(call.Body!, plan.UuidZpravy, _environment, _trust, now)
            : new AnswerOutcome(AnswerOutcomeKind.Transient, null, false, false, null, []);
        return new AttemptResult(outcome, request, call, []);
    }

    /// <summary>Sends a verification-mode message (PRD C1, A4): the authority checks the message and the certificate and answers without registering anything. <paramref name="sale"/> is a test value, never a stored sale. The same local checks run first, so a wrong certificate is reported without a call.</summary>
    public async Task<AttemptResult> VerifyAsync(SaleValues sale, string uuidZpravy, X509Certificate2 taxpayerCertificate, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(uuidZpravy);
        ArgumentNullException.ThrowIfNull(taxpayerCertificate);
        var problems = LocalChecks.Sale(sale).ToList();
        problems.AddRange(LocalChecks.Uuid(uuidZpravy));
        if (TaxpayerCertificateCheck.Check(taxpayerCertificate, sale.EicPopl, now) is { } certificateProblem)
        {
            problems.Add(new LocalCheckProblem("certificate", certificateProblem == "expired" ? "The taxpayer's certificate has expired." : "The certificate's common name is not the taxpayer's EIC."));
        }

        SignedRequest? request = null;
        if (problems.Count == 0)
        {
            request = EetRequestSigner.Sign(EetRequestSigner.BodyXml(new AttemptHeader(uuidZpravy, now, true, Overeni: true), sale), taxpayerCertificate);
            problems.AddRange(LocalChecks.Envelope(request.Envelope));
        }

        if (problems.Count > 0)
        {
            return new AttemptResult(new AnswerOutcome(AnswerOutcomeKind.Rejected, null, false, false, null, [], LocalCheck: true), request, null, problems);
        }

        var call = await _client.SendAsync(request!.Envelope, cancellationToken).ConfigureAwait(false);
        var outcome = call.Status == CallStatus.Answered
            ? AnswerClassifier.Verification(call.Body!, uuidZpravy)
            : new AnswerOutcome(AnswerOutcomeKind.Transient, null, false, false, null, []);
        return new AttemptResult(outcome, request, call, []);
    }
}
