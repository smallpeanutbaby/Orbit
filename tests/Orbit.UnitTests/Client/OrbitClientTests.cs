using System.Net;
using Orbit.Client;

namespace Orbit.UnitTests.Client;

public sealed class OrbitClientTests
{
    private static readonly Uri First = new("https://one.local:8848");
    private static readonly Uri Second = new("https://two.local:8848");
    private const string Beat = "/nacos/v1/ns/instance/beat";
    private static readonly Dictionary<string, string> Fields = new() { ["serviceName"] = "a+b & c" };

    private sealed record Call(HttpMethod Method, Uri Uri, string? Auth, string? Body);

    private sealed class Handler(Func<int, HttpStatusCode> reply) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return new HttpResponseMessage(reply(Calls.Count)) { Content = new StringContent("原样返回\n") };
        }
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task GetFailsOverAndPrefersTheSuccessfulNode(int code)
    {
        var handler = new Handler(i => i == 1 ? (HttpStatusCode)code : HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second], "sample");

        Assert.Equal("原样返回\n", await client.GetAsync("/api/overview?namespaceId=dev"));
        await client.GetAsync("/health");

        Assert.Equal(new[] { First.Host, Second.Host, Second.Host }, handler.Calls.Select(c => c.Uri.Host));
        Assert.Equal("?namespaceId=dev", handler.Calls[1].Uri.Query);
        Assert.All(handler.Calls, c => Assert.Equal("Bearer sample", c.Auth));
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task HeartbeatReplaysTheSameEncodedFormAfterTimeoutAndTransportFailure()
    {
        var handler = new Handler(i => i switch
        {
            1 => throw new TaskCanceledException("timeout"),
            2 => throw new HttpRequestException(HttpRequestError.ConnectionError),
            _ => HttpStatusCode.OK
        });
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second, new("https://three.local")]);
        await client.SendAsync(HttpMethod.Put, Beat, Fields);

        Assert.Equal(new[] { "one.local", "two.local", "three.local" }, handler.Calls.Select(c => c.Uri.Host));
        Assert.All(handler.Calls, c => Assert.Equal("serviceName=a%2Bb+%26+c", c.Body));
    }

    [Theory]
    [InlineData("POST", "/nacos/v1/cs/configs")]
    [InlineData("PUT", "/nacos/v1/ns/instance")]
    [InlineData("DELETE", "/nacos/v1/ns/instance?namespaceId=dev")]
    public async Task DoesNotReplayWritesWithUncertainOutcome(string method, string path)
    {
        var handler = new Handler(_ => HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second]);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(new(method), path, Fields));

        var call = Assert.Single(handler.Calls);
        Assert.Equal(method, call.Method.Method);
        if (method == "DELETE")
        {
            Assert.Null(call.Body);
            Assert.Equal("?namespaceId=dev&serviceName=a%2Bb+%26+c", call.Uri.Query);
        }
        else Assert.Equal("serviceName=a%2Bb+%26+c", call.Body);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task PreservesNonRetryableStatus(int code)
    {
        var handler = new Handler(_ => (HttpStatusCode)code);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second]);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/api/overview"));
        Assert.Equal((HttpStatusCode)code, error.StatusCode);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task VisitsEachDistinctEndpointAtMostOnce()
    {
        var handler = new Handler(i => i == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.GatewayTimeout);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, First, Second]);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/health"));
        Assert.Equal(HttpStatusCode.GatewayTimeout, error.StatusCode);
        Assert.Equal(new[] { First.Host, Second.Host }, handler.Calls.Select(c => c.Uri.Host));
    }

    [Fact]
    public async Task CallerCancellationStopsFailover()
    {
        using var source = new CancellationTokenSource();
        var handler = new Handler(_ =>
        {
            source.Cancel();
            throw new OperationCanceledException(source.Token);
        });
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/health", source.Token));
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData("https://outside.local/")]
    [InlineData("//outside.local/")]
    [InlineData("/\\outside.local")]
    [InlineData("/%2Foutside.local")]
    [InlineData("/api/../health")]
    public async Task RejectsAmbiguousPathsBeforeSendingAuthorization(string path)
    {
        var handler = new Handler(_ => HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First], "sample");
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAsync(path));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public void RequiresNonemptyHttpOriginsWithoutCredentialsOrPaths()
    {
        using var http = new HttpClient(new Handler(_ => HttpStatusCode.OK));
        Assert.Throws<ArgumentException>(() => new OrbitClient(http, []));
        Assert.Throws<ArgumentException>(() => new OrbitClient(http, [new("ftp://one.local")]));
        Assert.Throws<ArgumentException>(() => new OrbitClient(http, [new("https://user@one.local")]));
        Assert.Throws<ArgumentException>(() => new OrbitClient(http, [new("https://one.local/api")]));
    }
}
