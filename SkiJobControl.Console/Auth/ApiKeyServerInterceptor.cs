using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Options;
using SkiJobControl.Console.Options;

namespace SkiJobControl.Console.Auth;

/// <summary>Rejects gRPC calls from Hosts that do not present the shared API key.</summary>
public sealed class ApiKeyServerInterceptor : Interceptor
{
    public const string MetadataKey = "x-api-key";

    private readonly SecurityOptions _security;
    private readonly ILogger<ApiKeyServerInterceptor> _logger;

    public ApiKeyServerInterceptor(IOptions<SecurityOptions> security, ILogger<ApiKeyServerInterceptor> logger)
    {
        _security = security.Value;
        _logger = logger;
    }

    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authenticate(context);
        return continuation(requestStream, responseStream, context);
    }

    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        Authenticate(context);
        return continuation(request, context);
    }

    private void Authenticate(ServerCallContext context)
    {
        if (!_security.IsEnabled) return;

        var presented = context.RequestHeaders.GetValue(MetadataKey);
        if (!ApiKeyDefaults.Matches(presented, _security.ApiKey!))
        {
            _logger.LogWarning("Rejected gRPC call from {Peer}: missing or invalid API key", context.Peer);
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Missing or invalid API key"));
        }
    }
}
