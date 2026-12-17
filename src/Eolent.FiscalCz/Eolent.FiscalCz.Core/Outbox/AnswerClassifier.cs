using Eolent.FiscalCz.Message;

namespace Eolent.FiscalCz.Outbox;

/// <summary>The environment a taxpayer sends to. The address of each is deployment configuration.</summary>
public enum EetEnvironment
{
    /// <summary>The authority's test system.</summary>
    Playground = 0,

    /// <summary>The live system.</summary>
    Production,
}

/// <summary>What an answer means for the sale (or the connection test) that was sent.</summary>
public enum AnswerOutcomeKind
{
    /// <summary>The sale is acknowledged.</summary>
    Acknowledged = 0,

    /// <summary>A final error or a wrong address: the sale is rejected until a person resends it.</summary>
    Rejected,

    /// <summary>No usable answer: the sale waits and is tried again.</summary>
    Transient,

    /// <summary>A verification answered with error 0: the connection works.</summary>
    ConnectionWorks,

    /// <summary>A verification answered with another error: the test reports the code.</summary>
    ReportsError,
}

/// <summary>The decision on one answer.</summary>
/// <param name="Kind">What happens next.</param>
/// <param name="Pok">The acknowledgement code, for an acknowledged sale.</param>
/// <param name="Playground">An acknowledged sale of the playground, never to be shown as a valid code.</param>
/// <param name="WrongAddress">A rejection because the answer belongs to the other environment: an alert, a wrong address is configured.</param>
/// <param name="ErrorCode">The authority's error code, when there was one.</param>
/// <param name="Warnings">The warning codes (1 to 7) that came with the answer.</param>
/// <param name="LocalCheck">A rejection by a local check, before any call: the authority was never asked.</param>
public sealed record AnswerOutcome(AnswerOutcomeKind Kind, string? Pok, bool Playground, bool WrongAddress, int? ErrorCode, IReadOnlyList<int> Warnings, bool LocalCheck = false)
{
    internal static AnswerOutcome Of(AnswerOutcomeKind kind, int? code = null, IReadOnlyList<int>? warnings = null) => new(kind, null, false, false, code, warnings ?? []);
}

/// <summary>Decides what an answer means (PRD T2, T3, T8 and T9). An answer that is not an acknowledgement of this very attempt is treated as no answer.</summary>
public static class AnswerClassifier
{
    /// <summary>The error code of a temporary technical error: the sale is tried again.</summary>
    public const int TemporaryError = -1;

    /// <summary>The error code of a passed verification.</summary>
    public const int VerificationPassed = 0;

    /// <summary>Classifies the answer to a sale.</summary>
    public static AnswerOutcome Operational(string answerEnvelope, string attemptUuid, EetEnvironment environment, AuthorityTrust trust, DateTimeOffset now)
    {
        var answer = Read(answerEnvelope, attemptUuid);
        if (answer is null)
        {
            return AnswerOutcome.Of(AnswerOutcomeKind.Transient);
        }

        if (answer.Kind == AnswerKind.Error)
        {
            // Error 0 is the answer to a verification: for a sale it is not an acknowledgement and not a rejection (PRD T8).
            return answer.ErrorCode is TemporaryError or VerificationPassed
                ? AnswerOutcome.Of(AnswerOutcomeKind.Transient, answer.ErrorCode, answer.Warnings)
                : AnswerOutcome.Of(AnswerOutcomeKind.Rejected, answer.ErrorCode, answer.Warnings);
        }

        if (AuthoritySignatureCheck.Check(answerEnvelope, trust, now) != AuthoritySignatureFailure.None)
        {
            return AnswerOutcome.Of(AnswerOutcomeKind.Transient);
        }

        var pok = answer.Pok ?? string.Empty;
        var ff = pok.EndsWith("-ff", StringComparison.OrdinalIgnoreCase);
        var accepted = environment == EetEnvironment.Production ? !answer.TestMark && !ff : answer.TestMark && ff;
        return accepted
            ? new AnswerOutcome(AnswerOutcomeKind.Acknowledged, pok, environment == EetEnvironment.Playground, false, null, answer.Warnings)
            : new AnswerOutcome(AnswerOutcomeKind.Rejected, null, false, true, null, answer.Warnings);
    }

    /// <summary>Classifies the answer to a verification send (a connection test, no sale).</summary>
    public static AnswerOutcome Verification(string answerEnvelope, string attemptUuid)
    {
        var answer = Read(answerEnvelope, attemptUuid);
        if (answer is null || answer.Kind != AnswerKind.Error)
        {
            return AnswerOutcome.Of(AnswerOutcomeKind.Transient);
        }

        return answer.ErrorCode == VerificationPassed
            ? AnswerOutcome.Of(AnswerOutcomeKind.ConnectionWorks, null, answer.Warnings)
            : AnswerOutcome.Of(AnswerOutcomeKind.ReportsError, answer.ErrorCode, answer.Warnings);
    }

    private static AuthorityAnswer? Read(string envelope, string attemptUuid)
    {
        var answer = AuthorityAnswer.Read(envelope);
        if (answer.Kind == AnswerKind.Invalid)
        {
            return null;
        }

        // When the answer carries a uuid_zpravy it must be this attempt's (PRD T8).
        return answer.Uuid is not null && !string.Equals(answer.Uuid, attemptUuid, StringComparison.OrdinalIgnoreCase) ? null : answer;
    }
}
