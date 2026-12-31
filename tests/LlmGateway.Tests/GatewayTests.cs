using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace LlmGateway.Tests;

[TestClass]
public sealed class GatewayTests
{
    private const string Reply = """{"choices":[{"message":{"content":"hi"}}],"usage":{"prompt_tokens":10,"completion_tokens":3,"prompt_tokens_details":{"cached_tokens":4}}}""";
    private const string Usage = "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":3}}\n\n";
    private const string Text = "data: {\"choices\":[{\"delta\":{\"content\":\"h\u00e9llo wo\"}}]}\n\n";
    private const string Done = "data: [DONE]\n\n";

    private const string Path = "/v1/chat/completions";

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("wrong")]
    [DataRow("server-secret")]
    public async Task WithoutAValidKey_NothingReachesTheServer(string? key)
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply));
        using var client = gateway.Client(null);
        if (key is not null)
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + key);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync(Path, Gateway.Chat())).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/models")).StatusCode);
        Assert.AreEqual(0, gateway.UpstreamRequests);
    }

    [TestMethod]
    public async Task ADisabledExpiredOrReplacedKeyIsRefusedAtOnce()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply));
        var key = gateway.AddUser();
        using var client = gateway.Client(key);
        async Task<HttpStatusCode> Try() => (await client.GetAsync("/v1/models")).StatusCode;

        Assert.AreEqual(HttpStatusCode.OK, await Try());
        gateway.Store.SetDisabled("ann", true);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await Try());
        gateway.Store.SetDisabled("ann", false);
        Assert.AreEqual(HttpStatusCode.OK, await Try());
        gateway.Store.SetExpires("ann", DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await Try());
        gateway.Store.SetExpires("ann", DateTimeOffset.UtcNow.AddDays(1));
        Assert.AreEqual(HttpStatusCode.OK, await Try());
        gateway.Store.RotateKey("ann");
        Assert.AreEqual(HttpStatusCode.Unauthorized, await Try());
    }

    [TestMethod]
    public async Task AReplyComesBackAndItsTokensAreRecorded()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply));
        using var client = gateway.Client(gateway.AddUser());
        var response = await client.PostAsync(Path, Gateway.Chat());
        Assert.AreEqual(Reply, await response.Content.ReadAsStringAsync());
        Assert.AreEqual("/v1/chat/completions", gateway.UpstreamPath);
        Assert.AreEqual("Bearer server-secret", gateway.UpstreamAuthorization);
        Assert.AreEqual(new UsageTotal("ann", 1, 10, 4, 3, 0, 0, 0), await gateway.UsageAsync());
    }

    [TestMethod]
    [DataRow("", false)]
    [DataRow(",\"stream_options\":{\"include_usage\":false}", false)]
    [DataRow(",\"stream_options\":{\"include_usage\":true}", true)]
    public async Task AStreamIsCounted_AndTheUsageEventGoesOnlyToThoseWhoAsked(string options, bool shown)
    {
        await using var gateway = new Gateway(Gateway.Replies(Text + Usage + Done, type: "text/event-stream"));
        using var client = gateway.Client(gateway.AddUser());
        var response = await client.PostAsync(Path, Gateway.Chat(",\"stream\":true" + options));
        Assert.AreEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(Text + (shown ? Usage : "") + Done, await response.Content.ReadAsStringAsync());
        Assert.IsTrue((bool)JsonNode.Parse(gateway.UpstreamBody!)!["stream_options"]!["include_usage"]!);
        Assert.AreEqual(new UsageTotal("ann", 1, 10, 0, 3, 0, 0, 0), await gateway.UsageAsync());
    }

    [TestMethod]
    public async Task AStreamArrivesAsItIsMade_AndStoppingItStopsTheServerAndRecordsAnEstimate()
    {
        var stopped = new TaskCompletionSource();
        await using var gateway = new Gateway(async (context, _) =>
        {
            context.RequestAborted.Register(() => stopped.TrySetResult());
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(Text);
            await context.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        using var client = gateway.Client(gateway.AddUser(concurrent: 1));
        using (var response = await client.SendAsync(new(HttpMethod.Post, Path) { Content = Gateway.Chat(",\"stream\":true") }, HttpCompletionOption.ResponseHeadersRead))
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            Assert.AreEqual(Text.TrimEnd(), await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // 12 characters of prompt (the role counts) and 8 of reply, at four to a token.
        Assert.AreEqual(new UsageTotal("ann", 1, 3, 0, 2, 1, 0, 1), await gateway.UsageAsync());
        // The place is free again.
        Assert.AreNotEqual(HttpStatusCode.TooManyRequests, (await client.PostAsync(Path, Gateway.Json("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task AStreamThatBreaksOff_IsNotPassedOffAsWhole()
    {
        await using var gateway = new Gateway(Gateway.Replies(Text, type: "text/event-stream"));
        using var client = gateway.Client(gateway.AddUser());
        await Assert.ThrowsAsync<HttpRequestException>(async () => await (await client.PostAsync(Path, Gateway.Chat(",\"stream\":true"))).Content.ReadAsStringAsync());
        Assert.AreEqual(new UsageTotal("ann", 1, 3, 0, 2, 0, 1, 1), await gateway.UsageAsync());
    }

    [TestMethod]
    public async Task MediaInsideTheRequestGoesThrough()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply));
        using var client = gateway.Client(gateway.AddUser());
        const string body = """{"model":"m1","messages":[{"role":"user","content":[{"type":"text","text":"see http://example.com"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AA=="}},{"type":"file","file":{"filename":"a.pdf","file_data":"data:application/pdf;base64,AA=="}}]}]}""";
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsync(Path, Gateway.Json(body))).StatusCode);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(gateway.UpstreamBody!)));
    }

    [TestMethod]
    public async Task AStreamMayHoldHalfACharacter_AndEndWithoutABlankLine()
    {
        const string stream = "data: {\"choices\":[{\"delta\":{\"content\":\"\\ud83d\"}}]}\n\ndata: [DONE]\n";
        await using var gateway = new Gateway(Gateway.Replies(stream, type: "text/event-stream"));
        using var client = gateway.Client(gateway.AddUser());
        Assert.AreEqual(stream + "\n", await (await client.PostAsync(Path, Gateway.Chat(",\"stream\":true"))).Content.ReadAsStringAsync());
        Assert.AreEqual(0, (await gateway.UsageAsync()).Errors);
    }

    [TestMethod]
    public async Task RequestsOverTheUsersOrTheWholeLimitAreRefused()
    {
        var release = new TaskCompletionSource();
        await using var gateway = new Gateway(async (context, _) => { await release.Task; await Gateway.Replies(Reply)(context, ""); }, ("MaxConcurrentRequests", "2"), ("MaxWaitSeconds", "0"));
        using var ann = gateway.Client(gateway.AddUser("ann", concurrent: 1));
        using var bob = gateway.Client(gateway.AddUser("bob", concurrent: 5));
        async Task Reached(int n) { for (var i = 0; i < 100 && gateway.UpstreamRequests < n; i++) await Task.Delay(50); Assert.AreEqual(n, gateway.UpstreamRequests); }

        var first = ann.PostAsync(Path, Gateway.Chat());
        await Reached(1);
        var over = await ann.PostAsync(Path, Gateway.Chat());
        Assert.AreEqual(HttpStatusCode.TooManyRequests, over.StatusCode);
        Assert.IsNotNull(over.Headers.RetryAfter);
        var second = bob.PostAsync(Path, Gateway.Chat());
        await Reached(2);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, (await bob.PostAsync(Path, Gateway.Chat())).StatusCode);

        release.SetResult();
        Assert.AreEqual(HttpStatusCode.OK, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await second).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await ann.PostAsync(Path, Gateway.Chat())).StatusCode);
    }

    [TestMethod]
    public async Task ARequestOverTheLimitWaitsForItsTurn_AndTheWaitIsRecorded()
    {
        var release = new SemaphoreSlim(0);
        await using var gateway = new Gateway(async (context, _) => { await release.WaitAsync(); await Gateway.Replies(Reply)(context, ""); }, ("MaxWaitingPerUser", "1"));
        using var client = gateway.Client(gateway.AddUser(concurrent: 1));
        var both = new[] { client.PostAsync(Path, Gateway.Chat()), client.PostAsync(Path, Gateway.Chat()) };
        await Task.Delay(500);
        Assert.AreEqual(1, gateway.UpstreamRequests);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, (await client.PostAsync(Path, Gateway.Chat())).StatusCode);
        release.Release(2);
        foreach (var response in await Task.WhenAll(both))
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var usage = await gateway.UsageAsync(2);
        Assert.AreEqual((2L, 1L, 0L), (usage.Requests, usage.Waited, usage.TimedOut));
        Assert.IsGreaterThan(0, usage.WaitedMilliseconds);
    }

    [TestMethod]
    public async Task ASlowUploadDoesNotHoldUpOthers()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply), ("MaxConcurrentRequests", "1"), ("MaxWaitSeconds", "0"));
        using var bob = gateway.Client(gateway.AddUser("bob"));
        using var slow = new System.Net.Sockets.TcpClient();
        await slow.ConnectAsync(gateway.Address.Host, gateway.Address.Port);
        await slow.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes($"POST {Path} HTTP/1.1\r\nHost: x\r\nAuthorization: Bearer {gateway.AddUser("ann")}\r\nContent-Length: 100\r\n\r\n{{"));
        await Task.Delay(500);
        Assert.AreEqual(HttpStatusCode.OK, (await bob.PostAsync(Path, Gateway.Chat())).StatusCode);
    }

    [TestMethod]
    public async Task ARequestThatWaitsTooLongIsRefusedAndCountedApart()
    {
        var release = new TaskCompletionSource();
        await using var gateway = new Gateway(async (context, _) => { await release.Task; await Gateway.Replies(Reply)(context, ""); }, ("MaxWaitSeconds", "1"));
        using var client = gateway.Client(gateway.AddUser(concurrent: 1));
        var both = new[] { client.PostAsync(Path, Gateway.Chat()), client.PostAsync(Path, Gateway.Chat()) };
        var refused = await await Task.WhenAny(both);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.IsNotNull(refused.Headers.RetryAfter);
        release.SetResult();
        await Task.WhenAll(both);
        var usage = await gateway.UsageAsync();
        Assert.AreEqual((1L, 1L, 1L, 0L), (usage.Requests, usage.Waited, usage.TimedOut, usage.Errors));
    }

    [TestMethod]
    public async Task AKeyDisabledWhileItsRequestWaitsIsRefused_AndLeavingGivesUpTheTurn()
    {
        var release = new SemaphoreSlim(0);
        await using var gateway = new Gateway(async (context, _) => { await release.WaitAsync(); await Gateway.Replies(Reply)(context, ""); }, ("MaxConcurrentRequests", "1"), ("MaxWaitingPerUser", "1"));
        using var ann = gateway.Client(gateway.AddUser("ann"));
        using var bob = gateway.Client(gateway.AddUser("bob"));
        var running = ann.PostAsync(Path, Gateway.Chat());
        for (var i = 0; i < 100 && gateway.UpstreamRequests < 1; i++) await Task.Delay(50);

        using (var stop = new CancellationTokenSource(500))
            await Assert.ThrowsAsync<OperationCanceledException>(() => bob.PostAsync(Path, Gateway.Chat(), stop.Token));
        await Task.Delay(500);
        // Only one of Bob's may wait, so this one shows that the first is gone.
        var waiting = bob.PostAsync(Path, Gateway.Chat());
        await Task.Delay(500);
        Assert.IsFalse(waiting.IsCompleted);
        gateway.Store.SetDisabled("bob", true);
        release.Release(5);
        Assert.AreEqual(HttpStatusCode.OK, (await running).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await waiting).StatusCode);
        Assert.AreEqual(1, gateway.UpstreamRequests);
        Assert.AreEqual(HttpStatusCode.OK, (await ann.PostAsync(Path, Gateway.Chat())).StatusCode);
    }

    [TestMethod]
    public async Task ADailyLimitCountsOnlyTodayAndOnlyThatUser()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply));
        using var ann = gateway.Client(gateway.AddUser("ann", daily: 13));
        using var bob = gateway.Client(gateway.AddUser("bob", daily: 13));
        gateway.Store.Record(new(gateway.Store.FindByName("ann")!.Id, DateTimeOffset.UtcNow.AddDays(-2), default, "m1", 5000, 0, 5000, false, "ok"));
        Assert.AreEqual(HttpStatusCode.OK, (await ann.PostAsync(Path, Gateway.Chat())).StatusCode);
        await gateway.UsageAsync();
        Assert.AreEqual(HttpStatusCode.TooManyRequests, (await ann.PostAsync(Path, Gateway.Chat())).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await bob.PostAsync(Path, Gateway.Chat())).StatusCode);
    }

    [TestMethod]
    public async Task OnlyKnownFieldsGoToTheServer()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply), ("MaxOutputTokens", "100"));
        using var client = gateway.Client(gateway.AddUser());
        await client.PostAsync(Path, Gateway.Chat(",\"temperature\":0.5,\"n\":1,\"priority\":-10,\"session\":\"x\",\"loras\":[],\"user\":\"someone\",\"max_tokens\":5000"));
        var sent = JsonNode.Parse(gateway.UpstreamBody!)!.AsObject();
        CollectionAssert.AreEquivalent((string[])["model", "messages", "temperature", "max_tokens"], sent.Select(p => p.Key).ToArray());
        Assert.AreEqual(100, (int)sent["max_tokens"]!);

        await client.PostAsync(Path, Gateway.Chat());
        Assert.AreEqual(100, (int)JsonNode.Parse(gateway.UpstreamBody!)!["max_tokens"]!);
        await client.PostAsync(Path, Gateway.Chat(",\"max_completion_tokens\":-1"));
        Assert.AreEqual(100, (int)JsonNode.Parse(gateway.UpstreamBody!)!["max_completion_tokens"]!);
    }

    [TestMethod]
    [DataRow("not json", 400)]
    [DataRow("[]", 400)]
    [DataRow("{}", 400)]
    [DataRow("""{"model":"m1"}""", 400)]
    [DataRow("""{"model":"other","messages":[]}""", 404)]
    [DataRow("""{"model":"m1","model":"m2","messages":[]}""", 400)]
    [DataRow("""{"model":"m1","messages":[],"n":4}""", 400)]
    [DataRow("""{"model":"m1","messages":[],"n":"1"}""", 400)]
    [DataRow("""{"model":"m1","messages":[],"stream":"yes"}""", 400)]
    [DataRow("""{"model":"m1","messages":[],"functions":[]}""", 400)]
    [DataRow("""{"model":"m1","messages":[{"role":"user","content":"x\ud83d"}]}""", 400)]
    [DataRow("""{"model":"m1","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"http://10.0.0.1/"}}]}]}""", 400)]
    [DataRow("""{"model":"m1","messages":[{"role":"user","content":[{"type":"image_url","image_url":"file:///etc/passwd"}]}]}""", 400)]
    [DataRow("""{"model":"m1","messages":[{"role":"user","content":[{"type":"image","image":"http://10.0.0.1/"}]}]}""", 400)]
    [DataRow("""{"model":"m1","messages":[{"role":"user","content":[{"type":"video","video":["http://10.0.0.1/"]}]}]}""", 400)]
    [DataRow("""{"model":"m1","messages":[{"role":"user","content":[{"type":"file","file":{"file_url":"http://10.0.0.1/"}}]}]}""", 400)]
    [DataRow("""{"model":"m1","messages":[{"role":"tool","content":[{"type":"image","source":{"url":"http://10.0.0.1/"}}]}]}""", 400)]
    [DataRow("""{"model":"m1","messages":[],"stream":true,"stream_options":1}""", 400)]
    public async Task ABadRequestIsRefusedWithAReason(string body, int status)
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply));
        using var client = gateway.Client(gateway.AddUser());
        var response = await client.PostAsync(Path, Gateway.Json(body));
        Assert.AreEqual(status, (int)response.StatusCode);
        Assert.IsNotNull(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!["message"]);
        Assert.AreEqual(0, gateway.UpstreamRequests);
    }

    [TestMethod]
    public async Task ARequestThatIsTooBigIsRefused()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply), ("MaxRequestMegabytes", "1"));
        using var client = gateway.Client(gateway.AddUser());
        client.DefaultRequestHeaders.ExpectContinue = true;
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync(Path, Gateway.Chat($",\"user\":\"{new string('x', 2_000_000)}\""))).StatusCode);
        Assert.AreEqual(0, gateway.UpstreamRequests);
    }

    [TestMethod]
    public async Task TheServersRefusalIsPassedOn_ButNotOneOfTheGatewaysOwnKey()
    {
        const string refusal = """{"error":{"message":"too long"}}""";
        var status = HttpStatusCode.BadRequest;
        await using var gateway = new Gateway((c, b) => Gateway.Replies(refusal, status)(c, b));
        using var client = gateway.Client(gateway.AddUser());
        var response = await client.PostAsync(Path, Gateway.Chat());
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(refusal, await response.Content.ReadAsStringAsync());

        status = HttpStatusCode.Unauthorized;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.PostAsync(Path, Gateway.Chat())).StatusCode);
        Assert.AreEqual(new UsageTotal("ann", 2, 0, 0, 0, 0, 2, 0), await gateway.UsageAsync(2));
    }

    [TestMethod]
    public async Task AServerThatIsDown_IsReportedWithoutItsAddress()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply), ("UpstreamUrl", "http://127.0.0.1:1/v1"));
        using var client = gateway.Client(gateway.AddUser());
        var response = await client.PostAsync(Path, Gateway.Chat());
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("127.0.0.1", await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task NothingElseOnTheServerCanBeReached()
    {
        await using var gateway = new Gateway(Gateway.Replies(Reply));
        using var client = gateway.Client(gateway.AddUser());
        foreach (var path in (string[])["/", "/metrics", "/diagnostics", "/admin/fleet", "/v1/load_lora_adapter", "/v1/completions", "/v1/chat/completions/input_tokens", "/v1/chat/completions/../../admin/fleet"])
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode, path);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsync(path, Gateway.Chat())).StatusCode, path);
        }
        Assert.AreEqual(0, gateway.UpstreamRequests);
        StringAssert.Contains(await client.GetStringAsync("/v1/models"), "\"m1\"");
    }
}
