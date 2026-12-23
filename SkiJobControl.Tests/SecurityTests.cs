using System.Net;
using System.Net.Http.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using SkiJobControl.Console.Auth;
using SkiJobControl.Console.Middleware;
using SkiJobControl.Console.Options;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

public class SecurityTests : IClassFixture<ConsoleApiFactory>
{
    private readonly ConsoleApiFactory _factory;

    public SecurityTests(ConsoleApiFactory factory) => _factory = factory;

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", ConsoleApiFactory.ApiKey);
        return client;
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/api/auth/check")]
    public async Task Responses_CarrySecurityHeaders(string path)
    {
        var response = await Client().GetAsync(path);

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal(SecurityHeadersMiddleware.ContentSecurityPolicy, response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.False(response.Headers.Contains("Server"));
    }

    [Fact]
    public async Task QueryStringToken_IsRejectedOutsideHubs()
    {
        var response = await _factory.CreateClient().GetAsync($"/api/auth/check?access_token={ConsoleApiFactory.ApiKey}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("{\"jobType\":\"noop\",\"jobId\":\"bad id!\"}")]
    [InlineData("{\"jobType\":\"<script>\"}")]
    [InlineData("{\"jobType\":\"noop\",\"payload\":\"not json\"}")]
    [InlineData("{\"jobType\":\"noop\",\"priority\":5000}")]
    [InlineData("{\"jobType\":\"noop\",\"maxRetries\":99}")]
    public async Task Enqueue_InvalidInput_Returns400ProblemDetails(string body)
    {
        var response = await Client().PostAsync("/api/jobs", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Retry_OnlyFailedJobs_AndResetsRetryBudget()
    {
        var client = Client();
        var id = $"RT_{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/jobs", new { jobId = id, jobType = "noop", maxRetries = 1, priority = 1000 })).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/jobs/{id}/retry", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/jobs/NO_SUCH_JOB/retry", null)).StatusCode);

        var repo = _factory.Services.GetRequiredService<IJobRepository>();
        var claimed = await repo.DequeueJobAsync("w1", TimeSpan.FromMinutes(1));
        Assert.Equal(id, claimed!.JobId);
        Assert.True(await repo.AbortJobAsync(id, claimed.ExecutionId!, "test"));

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/jobs/{id}/retry", null)).StatusCode);
        var job = await repo.GetJobByIdAsync(id);
        Assert.Equal(JobStatus.Pending, job!.Status);
        Assert.Equal(0, job.RetryCount);
        Assert.Null(job.WorkerId);
    }

    [Fact]
    public async Task Terminate_InvalidNodeId_Returns400()
    {
        var response = await Client().PostAsJsonAsync("/api/control/terminate", new { nodeId = "../etc", processId = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Grpc_InvalidNodeId_IsRejected()
    {
        using var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
        var grpc = new JobControlService.JobControlServiceClient(channel);

        using var call = grpc.OpenSession(new Metadata { { "x-api-key", ConsoleApiFactory.ApiKey } });
        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            await call.RequestStream.WriteAsync(new NodeStatus { NodeId = "<img src=x onerror=alert(1)>" });
            await call.ResponseStream.MoveNext(CancellationToken.None);
        });
        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }

    [Theory]
    [InlineData(null, false, true, true)]
    [InlineData(null, false, false, false)]
    [InlineData(null, true, false, true)]
    [InlineData("short", false, false, false)]
    [InlineData("0123456789abcdef", false, false, true)]
    public void StartupValidator_EnforcesProductionKey(string? key, bool allowAnonymous, bool isDevelopment, bool ok)
    {
        var result = SecurityStartupValidator.Validate(new SecurityOptions { ApiKey = key, AllowAnonymous = allowAnonymous }, isDevelopment);
        Assert.Equal(ok, result is null);
    }
}

public sealed class RateLimitedConsoleApiFactory : ConsoleApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        [new("Security:RateLimitPerMinute", "2")];
}

public class RateLimitTests : IClassFixture<RateLimitedConsoleApiFactory>
{
    private readonly RateLimitedConsoleApiFactory _factory;

    public RateLimitTests(RateLimitedConsoleApiFactory factory) => _factory = factory;

    [Fact]
    public async Task ApiRequests_BeyondLimit_Return429_ButHealthIsUnaffected()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", ConsoleApiFactory.ApiKey);

        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/api/auth/check")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/api/auth/check")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/auth/check")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }
}
