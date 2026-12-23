namespace ProjectBeacon.Cli.Tests;

using System.Net;
using System.Text;
using ProjectBeacon.Cli.Mcp;

public sealed class BeaconApiClientTests
{
    [Fact]
    public async Task PipelineAuthorizationReads_CoalesceOnlyWhileRequestsOverlap()
    {
        var taskId = Guid.NewGuid();
        var handler = new BlockingPipelineHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://beacon.test/") };
        var client = new BeaconApiClient(
            http,
            McpEnvironment.Of(("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D"))));

        var first = client.GetPipelineForAuthorizationAsync(taskId);
        await handler.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var overlapping = client.GetPipelineForAuthorizationAsync(taskId);

        Assert.Equal(1, handler.RequestCount);
        handler.ReleaseFirstRequest();
        var results = await Task.WhenAll(first, overlapping);
        Assert.All(results, result => Assert.True(result.Ok));
        Assert.Equal(1, handler.RequestCount);

        var nextCall = await client.GetPipelineForAuthorizationAsync(taskId);
        Assert.True(nextCall.Ok);
        Assert.Equal(2, handler.RequestCount);
    }

    private sealed class BlockingPipelineHandler : HttpMessageHandler
    {
        private int _requestCount;
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int RequestCount => Volatile.Read(ref _requestCount);
        public TaskCompletionSource<bool> FirstRequestStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("/v1/tasks/", request.RequestUri!.AbsolutePath);
            FirstRequestStarted.TrySetResult(true);
            await _release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }

        public void ReleaseFirstRequest() => _release.TrySetResult(true);
    }
}
