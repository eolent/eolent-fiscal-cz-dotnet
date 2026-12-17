using System.Globalization;
using System.Xml;

namespace Eolent.FiscalCz.Message;

/// <summary>What kind of answer the authority gave.</summary>
public enum AnswerKind
{
    /// <summary>Not an answer this code understands.</summary>
    Invalid = 0,

    /// <summary>A Potvrzeni: the sale is accepted, with a POK.</summary>
    Acknowledgement,

    /// <summary>A Chyba: an error code.</summary>
    Error,
}

/// <summary>An answer (Odpoved) of the authority. Warnings (Varovani, codes 1 to 7) and error codes (Chyba) are two namespaces and never mix.</summary>
public sealed record AuthorityAnswer(AnswerKind Kind, string? Pok, bool TestMark, int? ErrorCode, string? Uuid, IReadOnlyList<int> Warnings)
{
    /// <summary>The answer for anything that cannot be read: treated as no answer.</summary>
    public static AuthorityAnswer Invalid { get; } = new(AnswerKind.Invalid, null, false, null, null, []);

    /// <summary>Reads the body of an answer envelope.</summary>
    public static AuthorityAnswer Read(string envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        try
        {
            var doc = Xml.Load(envelope);
            var odpoved = Xml.Find(doc, "Odpoved");
            if (odpoved is null)
            {
                return Invalid;
            }

            var header = Xml.Find(odpoved, "Hlavicka");
            var warnings = new List<int>();
            AuthorityAnswer? core = null;
            foreach (var node in odpoved.ChildNodes)
            {
                if (node is not XmlElement child)
                {
                    continue;
                }

                switch (child.LocalName)
                {
                    case "Varovani":
                        warnings.Add(int.Parse(child.GetAttribute("kod_varov"), CultureInfo.InvariantCulture));
                        break;
                    case "Potvrzeni":
                        core = new AuthorityAnswer(AnswerKind.Acknowledgement, child.GetAttribute("pok"), child.GetAttribute("test") == "true", null, null, []);
                        break;
                    case "Chyba":
                        core = new AuthorityAnswer(AnswerKind.Error, null, child.GetAttribute("test") == "true", int.Parse(child.GetAttribute("kod"), CultureInfo.InvariantCulture), null, []);
                        break;
                    default:
                        break;
                }
            }

            if (core is null)
            {
                return Invalid;
            }

            var uuid = header is not null && header.HasAttribute("uuid_zpravy") ? header.GetAttribute("uuid_zpravy") : null;
            return core with { Uuid = uuid, Warnings = warnings };
        }
        catch (Exception e) when (e is XmlException or FormatException or OverflowException)
        {
            return Invalid;
        }
    }
}
