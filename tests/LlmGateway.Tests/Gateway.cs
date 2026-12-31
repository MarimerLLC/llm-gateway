using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace LlmGateway.Tests;

/// <summary>The gateway on a real port, in front of a model server that each test scripts.</summary>
internal sealed class Gateway : IAsyncDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("llm-gateway-").FullName;
    private readonly WebApplication _upstream;
    private readonly WebApplicationFactory<Program> _factory;

    public Gateway(Func<HttpContext, string, Task> upstream, params (string Name, string Value)[] settings)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _upstream = builder.Build();
        _upstream.Run(async context =>
        {
            UpstreamPath = context.Request.Path;
            UpstreamAuthorization = context.Request.Headers.Authorization;
            UpstreamBody = await new StreamReader(context.Request.Body).ReadToEndAsync();
            UpstreamRequests++;
            await upstream(context, UpstreamBody);
        });
        _upstream.StartAsync().GetAwaiter().GetResult();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Gateway:UpstreamUrl", _upstream.Urls.Single() + "/v1");
            b.UseSetting("Gateway:UpstreamApiKey", "server-secret");
            b.UseSetting("Gateway:Models:0", "m1");
            b.UseSetting("Gateway:Database", Path.Combine(_directory, "test.db"));
            foreach (var (name, value) in settings)
                b.UseSetting($"Gateway:{name}", value);
        });
        _factory.UseKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0));
        _factory.StartServer();
        Store = _factory.Services.GetRequiredService<Store>();
        Address = _factory.ClientOptions.BaseAddress;
    }

    public Store Store { get; }

    public Uri Address { get; }

    public string? UpstreamPath { get; private set; }

    public string? UpstreamAuthorization { get; private set; }

    public string? UpstreamBody { get; private set; }

    public int UpstreamRequests { get; private set; }

    public HttpClient Client(string? key)
    {
        var client = new HttpClient { BaseAddress = Address };
        if (key is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    public string AddUser(string name = "ann", int concurrent = 2, long daily = 0, DateTimeOffset? expires = null) => Store.AddUser(name, expires, concurrent, daily);

    public static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    public static StringContent Chat(string extra = "") => Json($$"""{"model":"m1","messages":[{"role":"user","content":"12345678"}]{{extra}}}""");

    /// <summary>The usage row is written after the reply ends, so wait for it.</summary>
    public async Task<UsageTotal> UsageAsync(int requests = 1)
    {
        for (var i = 0; i < 100; i++)
        {
            var total = Store.Totals(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)).SingleOrDefault();
            if (total?.Requests >= requests)
                return total;
            await Task.Delay(50);
        }
        throw new AssertFailedException("No usage was recorded.");
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _upstream.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, true);
    }

    public static Func<HttpContext, string, Task> Replies(string body, HttpStatusCode status = HttpStatusCode.OK, string type = "application/json") => async (context, _) =>
    {
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = type;
        await context.Response.WriteAsync(body);
    };
}
