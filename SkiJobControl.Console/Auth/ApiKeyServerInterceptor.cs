using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Options;
using SkiJobControl.Console.Options;

namespace SkiJobControl.Console.Auth;

/// <summary>Rejects gRPC calls from Hosts that do not present an API key with the Host role.</summary>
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
        if (ApiKeyIdentity.Find(_security, presented) is not { } caller)
        {
            _logger.LogWarning("Rejected gRPC call from {Peer}: missing or invalid API key", context.Peer);
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Missing or invalid API key"));
        }
        if (!caller.Roles.Contains(ApiKeyRole.Host))
        {
            _logger.LogWarning("Rejected gRPC call from {Peer}: API key '{Name}' does not have the Host role", context.Peer, caller.Name);
            throw new RpcException(new Status(StatusCode.PermissionDenied, "The API key does not have the Host role"));
        }
    }
}
