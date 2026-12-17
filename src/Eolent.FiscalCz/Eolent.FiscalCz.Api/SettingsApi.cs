using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Application.Settings;
using Eolent.FiscalCz.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.FiscalCz.Api;

/// <summary>A taxpayer as the API shows it (PRD A4). The certificate and its password are never shown: only whether a certificate is set, when, and when it stops being valid (C3).</summary>
public sealed record TaxpayerResponse(
    Guid Id,
    Guid SellerId,
    string EicPopl,
    string Environment,
    bool Enabled,
    string? AuthorisingEic,
    bool MultiTaxpayer,
    int ResponseTimeLimitSeconds,
    string? DefaultUnit,
    string? DefaultPointOfSale,
    bool CertificateIsSet,
    DateTimeOffset? CertificateSetAt,
    DateTimeOffset? CertificateNotAfter,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Version);

/// <summary>A registration unit. <c>warnings</c> has <c>unit.softRule</c> when the number breaks the authority's soft rule (at least two digits, the last one from 1 to 4): it is allowed, but worth a look.</summary>
public sealed record UnitResponse(Guid Id, Guid TaxpayerId, int IdJednotky, string Name, IReadOnlyList<string> Warnings, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string Version);

/// <summary>A point of sale within a unit.</summary>
public sealed record PointOfSaleResponse(Guid Id, Guid UnitId, string IdPokl, string? Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string Version);

/// <summary>The envelope of a list of taxpayers.</summary>
public sealed record TaxpayerListResponse(IReadOnlyList<TaxpayerResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The envelope of a list of units.</summary>
public sealed record UnitListResponse(IReadOnlyList<UnitResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The envelope of a list of points of sale.</summary>
public sealed record PointOfSaleListResponse(IReadOnlyList<PointOfSaleResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The body that creates a taxpayer. It is created disabled.</summary>
public sealed record CreateTaxpayer(Guid? SellerId, string? EicPopl, string? Environment, string? AuthorisingEic, bool? MultiTaxpayer, int? ResponseTimeLimitSeconds, string? DefaultUnit, string? DefaultPointOfSale);

/// <summary>The body that sets a taxpayer's certificate: the PKCS#12 file in Base64 and its password. Both are written and never read back.</summary>
public sealed record SetCertificate(string? Certificate, string? Password);

/// <summary>The body that creates a registration unit.</summary>
public sealed record CreateUnit(Guid? TaxpayerId, int? IdJednotky, string? Name);

/// <summary>The body that creates a point of sale.</summary>
public sealed record CreatePointOfSale(Guid? UnitId, string? IdPokl, string? Name);

/// <summary>What the authority said to a verification-mode send (A4).</summary>
public sealed record ConnectionTestResponse(string Result, int? ErrorCode, IReadOnlyList<int> Warnings, IReadOnlyList<string> Problems);

/// <summary>The settings operations (PRD A4): taxpayers, their certificates, units, points of sale, and the connection test. All need <c>FiscalCz.Settings.Manage</c>. The sets are small, so a list is paged in memory after the store has read it.</summary>
public static class SettingsApi
{
    private static readonly ListQuerySpec TaxpayerSpec = Spec("sellerId");
    private static readonly ListQuerySpec UnitSpec = Spec("taxpayerId");
    private static readonly ListQuerySpec PointSpec = Spec("unitId");

    private static ListQuerySpec Spec(string filter) => new()
    {
        Filterable = [new ListFilterSpec(filter, ListFilterType.Uuid)],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: false),
    };

    /// <summary>Maps the operations.</summary>
    public static IEndpointRouteBuilder MapSettings(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        const string manage = "FiscalCz.Settings.Manage";
        endpoints.MapGet("/api/v1/fiscal-cz/taxpayers", (Func<HttpContext, ITaxpayerStore, ListCursorCodec, Task<IResult>>)ListTaxpayersAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzTaxpayersList", Tenancy.TenantScoped, "Taxpayer", "The taxpayers of the current tenant, oldest first; filter[sellerId]. The certificate is never shown, only whether it is set and when it expires.")
            .EolentList(TaxpayerSpec)
            .Produces<TaxpayerListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/fiscal-cz/taxpayers", (Func<HttpContext, TaxpayerSettingsService, Task<IResult>>)CreateTaxpayerAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzTaxpayersCreate", Tenancy.TenantScoped, "Taxpayer", "Add a taxpayer: the seller, the EIC, the environment and the response-time limit. It is created disabled; set its certificate, then enable it with a PATCH of enabled.")
            .Accepts<CreateTaxpayer>("application/json")
            .Produces<TaxpayerResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/fiscal-cz/taxpayers/{taxpayerId}", (Func<string, HttpContext, ITaxpayerStore, Task<IResult>>)GetTaxpayerAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzTaxpayersGet", Tenancy.TenantScoped, "Taxpayer", "One taxpayer.")
            .Produces<TaxpayerResponse>(StatusCodes.Status200OK);
        endpoints.MapMethods("/api/v1/fiscal-cz/taxpayers/{taxpayerId}", ["PATCH"], (Func<string, HttpContext, TaxpayerSettingsService, Task<IResult>>)PatchTaxpayerAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzTaxpayersUpdate", Tenancy.TenantScoped, "Taxpayer", "Change authorisingEic, multiTaxpayer, responseTimeLimitSeconds, defaultUnit, defaultPointOfSale or enabled; a field that is left out is unchanged. Enabling needs a certificate that is valid and has the EIC as its common name, and a passed verification-mode send. The seller, the EIC and the environment never change.")
            .Accepts<JsonElement>("application/json")
            .Produces<TaxpayerResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/fiscal-cz/taxpayers/{taxpayerId}/certificate", (Func<string, HttpContext, TaxpayerSettingsService, Task<IResult>>)SetCertificateAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzTaxpayersSetCertificate", Tenancy.TenantScoped, "Taxpayer", "Set the certificate (a PKCS#12 file in Base64) and its password. Both are write-only: no operation returns them, and they are never logged, evented or audited. The taxpayer is disabled until it is enabled again.")
            .Accepts<SetCertificate>("application/json")
            .Produces<TaxpayerResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/fiscal-cz/taxpayers/{taxpayerId}/certificate", (Func<string, HttpContext, TaxpayerSettingsService, Task<IResult>>)ClearCertificateAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzTaxpayersClearCertificate", Tenancy.TenantScoped, "Taxpayer", "Remove the certificate and its password; the taxpayer is disabled.")
            .Produces<TaxpayerResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/fiscal-cz/taxpayers/{taxpayerId}/test", (Func<string, HttpContext, TaxpayerSettingsService, Task<IResult>>)TestAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzTaxpayersTest", Tenancy.TenantScoped, "Taxpayer", "Send a message in the authority's verification mode: it checks the certificate and the message and registers nothing. Answers 200 with result works, reportsError (with the error code), noAnswer or notReady (a missing setting or a failed local check, with the codes).")
            .Produces<ConnectionTestResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/fiscal-cz/units", (Func<HttpContext, ITaxpayerStore, ListCursorCodec, Task<IResult>>)ListUnitsAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzUnitsList", Tenancy.TenantScoped, "RegistrationUnit", "The registration units, oldest first; filter[taxpayerId].")
            .EolentList(UnitSpec)
            .Produces<UnitListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/fiscal-cz/units", (Func<HttpContext, TaxpayerSettingsService, Task<IResult>>)CreateUnitAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzUnitsCreate", Tenancy.TenantScoped, "RegistrationUnit", "Add a registration unit (1 to 999999999) to a taxpayer. A number that breaks the authority's soft rule is saved, with the warning unit.softRule.")
            .Accepts<CreateUnit>("application/json")
            .Produces<UnitResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/fiscal-cz/units/{unitId}", (Func<string, HttpContext, ITaxpayerStore, Task<IResult>>)GetUnitAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzUnitsGet", Tenancy.TenantScoped, "RegistrationUnit", "One registration unit.")
            .Produces<UnitResponse>(StatusCodes.Status200OK);
        endpoints.MapMethods("/api/v1/fiscal-cz/units/{unitId}", ["PATCH"], (Func<string, HttpContext, TaxpayerSettingsService, Task<IResult>>)PatchUnitAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzUnitsUpdate", Tenancy.TenantScoped, "RegistrationUnit", "Rename a registration unit. Its number never changes.")
            .Accepts<JsonElement>("application/json")
            .Produces<UnitResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/fiscal-cz/points-of-sale", (Func<HttpContext, ITaxpayerStore, ListCursorCodec, Task<IResult>>)ListPointsAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzPointsOfSaleList", Tenancy.TenantScoped, "PointOfSale", "The points of sale, oldest first; filter[unitId].")
            .EolentList(PointSpec)
            .Produces<PointOfSaleListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/fiscal-cz/points-of-sale", (Func<HttpContext, TaxpayerSettingsService, Task<IResult>>)CreatePointAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzPointsOfSaleCreate", Tenancy.TenantScoped, "PointOfSale", "Add a point of sale (1 to 20 characters of 0-9 a-z A-Z . , : ; / # - _ and space) to a unit.")
            .Accepts<CreatePointOfSale>("application/json")
            .Produces<PointOfSaleResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/fiscal-cz/points-of-sale/{pointId}", (Func<string, HttpContext, ITaxpayerStore, Task<IResult>>)GetPointAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzPointsOfSaleGet", Tenancy.TenantScoped, "PointOfSale", "One point of sale.")
            .Produces<PointOfSaleResponse>(StatusCodes.Status200OK);
        endpoints.MapMethods("/api/v1/fiscal-cz/points-of-sale/{pointId}", ["PATCH"], (Func<string, HttpContext, TaxpayerSettingsService, Task<IResult>>)PatchPointAsync)
            .RequirePermission(manage)
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzPointsOfSaleUpdate", Tenancy.TenantScoped, "PointOfSale", "Rename a point of sale. Its code never changes.")
            .Accepts<JsonElement>("application/json")
            .Produces<PointOfSaleResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    /// <summary>The API shape of a taxpayer: no certificate, no password.</summary>
    public static TaxpayerResponse Show(Taxpayer t) => new(
        t.Id, t.SellerId, t.EicPopl, t.Environment, t.Enabled, t.AuthorisingEic, t.MultiTaxpayer, t.ResponseTimeLimitSeconds, t.DefaultUnit, t.DefaultPointOfSale,
        TaxpayerCertificates.IsSet(t), t.CertificateSetAt, t.CertificateNotAfter, t.CreatedAt, t.UpdatedAt, t.Version);

    /// <summary>The API shape of a unit.</summary>
    public static UnitResponse Show(RegistrationUnit u) => new(u.Id, u.TaxpayerId, u.IdJednotky, u.Name, RegistrationUnit.BreaksSoftRule(u.IdJednotky) ? [TaxpayerSettingsService.UnitSoftRuleWarning] : [], u.CreatedAt, u.UpdatedAt, u.Version);

    /// <summary>The API shape of a point of sale.</summary>
    public static PointOfSaleResponse Show(PointOfSale p) => new(p.Id, p.UnitId, p.IdPokl, p.Name, p.CreatedAt, p.UpdatedAt, p.Version);

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static string Field(string problem) => problem.Split('.')[0] switch
    {
        "eic_popl" => "eicPopl",
        "eic_poverujiciho" => "authorisingEic",
        "id_jednotky" => "idJednotky",
        "id_pokl" => "idPokl",
        "connection" => "enabled",
        var other => other,
    };

    /// <summary>Turns the result of a settings operation into the value, or into the error the platform answers: 404, 409 or a validation error whose items name the fields and the reason.</summary>
    internal static T Unwrap<T>(SettingsResult<T> result)
        where T : class
        => result.Status switch
        {
            SettingsStatus.Ok => result.Value!,
            SettingsStatus.NotFound => throw EolentException.NotFound(),
            SettingsStatus.Conflict => throw new EolentException(SettingsErrors.Conflict, StatusCodes.Status409Conflict),
            _ => throw new EolentValidationException([.. result.Problems.Select(static p => new ValidationItem(SettingsErrors.Invalid, "/" + Field(p), null, new Dictionary<string, object?> { ["reason"] = p }))]),
        };

    private static async Task<JsonElement> ReadObjectAsync(HttpContext context)
    {
        var body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
        return body.ValueKind == JsonValueKind.Object ? body : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
    }

    private static async Task<T> ReadBodyAsync<T>(HttpContext context)
        where T : class
        => await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);

    private static EolentValidationException Required(string field) => new([new ValidationItem("Eolent.Validation.Required", "/" + field)]);

    /// <summary>Pages a list that the store has read whole: the same filters, sort, cursor and envelope as any list (spec/api-conventions.md section 5), over a set that is small by nature.</summary>
    private static (IReadOnlyList<T> Items, string? Next, int? Total) Page<T>(HttpContext context, ListQuerySpec spec, ListCursorCodec codec, string purpose, IEnumerable<T> all, Func<T, (DateTimeOffset At, Guid Id)> key)
    {
        var request = ListQueryParser.Parse(context.Request, spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt")
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var items = (sort.Descending ? all.OrderByDescending(x => key(x).At).ThenByDescending(x => key(x).Id) : all.OrderBy(x => key(x).At).ThenBy(x => key(x).Id)).ToList();
        var total = request.IncludeTotal ? items.Count : (int?)null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(purpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            items = [.. items.Where(x => sort.Descending
                ? key(x).At < at || (key(x).At == at && key(x).Id.CompareTo(id) < 0)
                : key(x).At > at || (key(x).At == at && key(x).Id.CompareTo(id) > 0))];
        }

        var page = items.Take(request.Limit).ToList();
        string? next = null;
        if (items.Count > request.Limit)
        {
            var (lastAt, lastId) = key(page[^1]);
            next = codec.Encode(purpose, request, [lastAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), lastId.ToString()]);
        }

        return (page, next, total);
    }

    private static Guid? FilterId(HttpContext context, ListQuerySpec spec, string name)
    {
        var request = ListQueryParser.Parse(context.Request, spec);
        return request.Equal.TryGetValue(name, out var values) && values.Count == 1 && values[0] is Guid id ? id : null;
    }

    private static async Task<IResult> ListTaxpayersAsync(HttpContext context, ITaxpayerStore store, ListCursorCodec codec)
    {
        var all = await store.ListAsync(FilterId(context, TaxpayerSpec, "sellerId"), context.RequestAborted).ConfigureAwait(false);
        var (items, next, total) = Page(context, TaxpayerSpec, codec, "fiscal-cz-taxpayers", all, static t => (t.CreatedAt, t.Id));
        return Results.Json(new TaxpayerListResponse([.. items.Select(Show)], next, total));
    }

    private static async Task<IResult> ListUnitsAsync(HttpContext context, ITaxpayerStore store, ListCursorCodec codec)
    {
        var all = await store.ListUnitsAsync(FilterId(context, UnitSpec, "taxpayerId"), context.RequestAborted).ConfigureAwait(false);
        var (items, next, total) = Page(context, UnitSpec, codec, "fiscal-cz-units", all, static u => (u.CreatedAt, u.Id));
        return Results.Json(new UnitListResponse([.. items.Select(Show)], next, total));
    }

    private static async Task<IResult> ListPointsAsync(HttpContext context, ITaxpayerStore store, ListCursorCodec codec)
    {
        var all = await store.ListPointsAsync(FilterId(context, PointSpec, "unitId"), context.RequestAborted).ConfigureAwait(false);
        var (items, next, total) = Page(context, PointSpec, codec, "fiscal-cz-points", all, static p => (p.CreatedAt, p.Id));
        return Results.Json(new PointOfSaleListResponse([.. items.Select(Show)], next, total));
    }

    private static async Task<IResult> GetTaxpayerAsync(string taxpayerId, HttpContext context, ITaxpayerStore store)
        => Results.Ok(Show(await store.GetAsync(ParseId(taxpayerId), context.RequestAborted).ConfigureAwait(false) ?? throw EolentException.NotFound()));

    private static async Task<IResult> GetUnitAsync(string unitId, HttpContext context, ITaxpayerStore store)
        => Results.Ok(Show(await store.GetUnitAsync(ParseId(unitId), context.RequestAborted).ConfigureAwait(false) ?? throw EolentException.NotFound()));

    private static async Task<IResult> GetPointAsync(string pointId, HttpContext context, ITaxpayerStore store)
        => Results.Ok(Show(await store.GetPointAsync(ParseId(pointId), context.RequestAborted).ConfigureAwait(false) ?? throw EolentException.NotFound()));

    private static async Task<IResult> CreateTaxpayerAsync(HttpContext context, TaxpayerSettingsService service)
    {
        var body = await ReadBodyAsync<CreateTaxpayer>(context).ConfigureAwait(false);
        var taxpayer = Unwrap(await service.CreateAsync(
            body.SellerId ?? throw Required("sellerId"),
            body.EicPopl ?? throw Required("eicPopl"),
            body.Environment ?? throw Required("environment"),
            body.AuthorisingEic,
            body.MultiTaxpayer ?? false,
            body.ResponseTimeLimitSeconds ?? 5,
            body.DefaultUnit,
            body.DefaultPointOfSale,
            context.RequestAborted).ConfigureAwait(false));
        return Results.Created($"/api/v1/fiscal-cz/taxpayers/{taxpayer.Id}", Show(taxpayer));
    }

    private static async Task<IResult> PatchTaxpayerAsync(string taxpayerId, HttpContext context, TaxpayerSettingsService service)
    {
        var id = ParseId(taxpayerId);
        var body = await ReadObjectAsync(context).ConfigureAwait(false);
        string? Text(string name) => body.GetProperty(name).ValueKind == JsonValueKind.String ? body.GetProperty(name).GetString() : body.GetProperty(name).ValueKind == JsonValueKind.Null ? null : throw new EolentValidationException([new ValidationItem(SettingsErrors.Invalid, "/" + name)]);
        bool? Flag(string name) => !body.TryGetProperty(name, out var v) ? null : v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw new EolentValidationException([new ValidationItem(SettingsErrors.Invalid, "/" + name)]);
        int? Number(string name) => !body.TryGetProperty(name, out var v) ? null : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : throw new EolentValidationException([new ValidationItem(SettingsErrors.Invalid, "/" + name)]);
        var changes = new TaxpayerChanges(
            body.TryGetProperty("authorisingEic", out _), body.TryGetProperty("authorisingEic", out _) ? Text("authorisingEic") : null,
            Flag("multiTaxpayer"), Number("responseTimeLimitSeconds"),
            body.TryGetProperty("defaultUnit", out _), body.TryGetProperty("defaultUnit", out _) ? Text("defaultUnit") : null,
            body.TryGetProperty("defaultPointOfSale", out _), body.TryGetProperty("defaultPointOfSale", out _) ? Text("defaultPointOfSale") : null);
        var taxpayer = Unwrap(await service.UpdateAsync(id, changes, context.RequestAborted).ConfigureAwait(false));
        if (Flag("enabled") is { } enabled)
        {
            taxpayer = Unwrap(enabled ? await service.EnableAsync(id, context.RequestAborted).ConfigureAwait(false) : await service.DisableAsync(id, context.RequestAborted).ConfigureAwait(false));
        }

        return Results.Ok(Show(taxpayer));
    }

    private static async Task<IResult> SetCertificateAsync(string taxpayerId, HttpContext context, TaxpayerSettingsService service)
    {
        var body = await ReadBodyAsync<SetCertificate>(context).ConfigureAwait(false);
        byte[] file;
        try
        {
            file = Convert.FromBase64String(body.Certificate ?? throw Required("certificate"));
        }
        catch (FormatException)
        {
            throw new EolentValidationException([new ValidationItem(SettingsErrors.Invalid, "/certificate", null, new Dictionary<string, object?> { ["reason"] = "certificate" })]);
        }

        return Results.Ok(Show(Unwrap(await service.SetCertificateAsync(ParseId(taxpayerId), file, body.Password ?? throw Required("password"), context.RequestAborted).ConfigureAwait(false))));
    }

    private static async Task<IResult> ClearCertificateAsync(string taxpayerId, HttpContext context, TaxpayerSettingsService service)
        => Results.Ok(Show(Unwrap(await service.ClearCertificateAsync(ParseId(taxpayerId), context.RequestAborted).ConfigureAwait(false))));

    private static async Task<IResult> TestAsync(string taxpayerId, HttpContext context, TaxpayerSettingsService service)
    {
        var outcome = Unwrap(await service.TestConnectionAsync(ParseId(taxpayerId), context.RequestAborted).ConfigureAwait(false));
        return Results.Ok(new ConnectionTestResponse(outcome.Result, outcome.ErrorCode, outcome.Warnings, outcome.Problems));
    }

    private static async Task<IResult> CreateUnitAsync(HttpContext context, TaxpayerSettingsService service)
    {
        var body = await ReadBodyAsync<CreateUnit>(context).ConfigureAwait(false);
        var unit = Unwrap(await service.AddUnitAsync(body.TaxpayerId ?? throw Required("taxpayerId"), body.IdJednotky ?? throw Required("idJednotky"), body.Name ?? throw Required("name"), context.RequestAborted).ConfigureAwait(false));
        return Results.Created($"/api/v1/fiscal-cz/units/{unit.Id}", Show(unit));
    }

    private static async Task<IResult> PatchUnitAsync(string unitId, HttpContext context, TaxpayerSettingsService service)
    {
        var body = await ReadObjectAsync(context).ConfigureAwait(false);
        var name = body.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : throw Required("name");
        return Results.Ok(Show(Unwrap(await service.RenameUnitAsync(ParseId(unitId), name!, context.RequestAborted).ConfigureAwait(false))));
    }

    private static async Task<IResult> CreatePointAsync(HttpContext context, TaxpayerSettingsService service)
    {
        var body = await ReadBodyAsync<CreatePointOfSale>(context).ConfigureAwait(false);
        var point = Unwrap(await service.AddPointOfSaleAsync(body.UnitId ?? throw Required("unitId"), body.IdPokl ?? throw Required("idPokl"), body.Name, context.RequestAborted).ConfigureAwait(false));
        return Results.Created($"/api/v1/fiscal-cz/points-of-sale/{point.Id}", Show(point));
    }

    private static async Task<IResult> PatchPointAsync(string pointId, HttpContext context, TaxpayerSettingsService service)
    {
        var body = await ReadObjectAsync(context).ConfigureAwait(false);
        var name = body.TryGetProperty("name", out var n) ? n.ValueKind == JsonValueKind.String ? n.GetString() : n.ValueKind == JsonValueKind.Null ? null : throw new EolentValidationException([new ValidationItem(SettingsErrors.Invalid, "/name")]) : throw Required("name");
        return Results.Ok(Show(Unwrap(await service.RenamePointOfSaleAsync(ParseId(pointId), name, context.RequestAborted).ConfigureAwait(false))));
    }
}

/// <summary>The error codes of the settings operations; each has a message in <c>i18n/en.json</c> and <c>i18n/cs.json</c>.</summary>
public static class SettingsErrors
{
    /// <summary>A value is not acceptable; the item names the field and its <c>reason</c> argument says why (for example <c>certificate.expired</c>).</summary>
    public const string Invalid = "FiscalCz.Settings.Invalid";

    /// <summary>The same thing exists already, another taxpayer of the seller is enabled, or the row changed meanwhile.</summary>
    public const string Conflict = "FiscalCz.Settings.Conflict";
}
