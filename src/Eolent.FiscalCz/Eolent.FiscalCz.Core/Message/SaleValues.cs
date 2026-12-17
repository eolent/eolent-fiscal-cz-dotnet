namespace Eolent.FiscalCz.Message;

/// <summary>The six values that identify a sale to the authority (PRD O3). They never change between the attempts of a sale.</summary>
/// <param name="EicPopl">The taxpayer's EIC, for example CZ99999990.</param>
/// <param name="IdJednotky">The registration unit, 1 to 999999999.</param>
/// <param name="IdPokl">The point of sale, 1 to 20 characters.</param>
/// <param name="PoradCis">The number of the sale, 1 to 25 characters.</param>
/// <param name="DatTrzby">The time of the sale, with its offset, to the whole second.</param>
/// <param name="CelkTrzba">The amount in CZK with two decimals.</param>
public sealed record SaleValues(string EicPopl, int IdJednotky, string IdPokl, string PoradCis, DateTimeOffset DatTrzby, decimal CelkTrzba);

/// <summary>What one attempt adds to the sale (PRD T1).</summary>
/// <param name="UuidZpravy">A new UUID for every attempt.</param>
/// <param name="DatOdesl">The time of this attempt.</param>
/// <param name="PrvniZaslani">True on the first attempt of a sale only.</param>
/// <param name="Overeni">True for a verification send (a connection test): never a sale.</param>
public sealed record AttemptHeader(string UuidZpravy, DateTimeOffset DatOdesl, bool PrvniZaslani, bool Overeni = false);
