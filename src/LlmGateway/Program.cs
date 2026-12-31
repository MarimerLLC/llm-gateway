using LlmGateway;
using Microsoft.Extensions.Options;

// A first argument like --Gateway:Name=value is configuration for the gateway; anything else is a command.
var isCommand = args is [var first, ..] && (!first.StartsWith("--") || first == "--help");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = isCommand ? [] : args, ContentRootPath = AppContext.BaseDirectory });

if (isCommand)
{
    var path = builder.Configuration["Gateway:Database"] ?? new GatewayOptions().Database;
    return CommandLine.Run(args, () => new Store(path), Console.Out, Console.Error);
}

builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);
builder.Services.AddOptions<GatewayOptions>().BindConfiguration("Gateway")
    .Validate<ILogger<GatewayOptions>>((o, log) =>
    {
        if (o.Problem() is not { } problem)
            return true;
        log.LogCritical("{Problem}", problem);
        return false;
    }, "The Gateway configuration is not valid; see the log.")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(s => new Store(s.GetRequiredService<IOptions<GatewayOptions>>().Value.Database));
builder.Services.AddSingleton<Limiter>();
builder.Services.AddSingleton<ChatEndpoint>();
builder.Services.AddHostedService<Retention>();
builder.Services.AddHttpClient(ChatEndpoint.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)   // a long prompt can take minutes to read
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10) });

var app = builder.Build();
app.MapGet("/health", () => "ok");
app.MapGet("/v1/models", (HttpContext context, ChatEndpoint chat) => chat.ModelsAsync(context));
app.MapPost("/v1/chat/completions", (HttpContext context, ChatEndpoint chat) => chat.CompleteAsync(context));
app.Run();
return 0;

public partial class Program;
