using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Eolent.FiscalCz.Tests;

/// <summary>Runs the hub's own fake authority (Node, Hub/fake-authority/server.mjs) on a free port and drives its control interface. The tests need Node 20 or later; the hub's server is the one the conformance material is written for, so there is a single fake to keep right.</summary>
internal sealed class HubFakeAuthority : IDisposable
{
    private readonly Process _process;
    private readonly HttpClient _control = new();

    private HubFakeAuthority(Process process, Uri baseAddress)
    {
        _process = process;
        BaseAddress = baseAddress;
    }

    public Uri BaseAddress { get; }

    /// <summary>The address a client posts to.</summary>
    public Uri Endpoint => new(BaseAddress, "eet/v4");

    public static async Task<HubFakeAuthority> StartAsync(int timeoutDelayMs = 6000)
    {
        var start = new ProcessStartInfo("node", [HubFiles.Path_("fake-authority", "server.mjs"), "--port", "0", "--timeout-delay-ms", timeoutDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture)])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start node.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var line = await process.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new InvalidOperationException("The fake authority printed nothing: " + await process.StandardError.ReadToEndAsync(timeout.Token));
        var address = line[(line.LastIndexOf("http://", StringComparison.Ordinal))..];
        return new HubFakeAuthority(process, new Uri(address.TrimEnd('/') + "/"));
    }

    public async Task ScriptAsync(params string[] answerIds)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { answers = answerIds, repeatLast = false }), Encoding.UTF8, "application/json");
        using var response = await _control.PutAsync(new Uri(BaseAddress, "_control/script"), content);
        response.EnsureSuccessStatusCode();
    }

    public async Task<JsonElement> RequestsAsync()
    {
        var doc = await _control.GetFromJsonAsync<JsonElement>(new Uri(BaseAddress, "_control/requests"));
        return doc.GetProperty("items");
    }

    public void Dispose()
    {
        _control.Dispose();
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }

        _process.Dispose();
    }
}
