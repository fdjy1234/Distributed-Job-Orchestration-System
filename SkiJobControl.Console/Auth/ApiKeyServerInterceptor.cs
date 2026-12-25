using Grpc.Core;
using Grpc.Core.Interceptors;

namespace SkiJobControl.Console.Auth;

/// <summary>Rejects gRPC calls from Hosts that do not present an API key with the Host role.</summary>
public sealed class ApiKeyServerInterceptor : Interceptor
{
    public const string MetadataKey = "x-api-key";

    private readonly ApiKeys _keys;
    private readonly ILogger<ApiKeyServerInterceptor> _logger;

    public ApiKeyServerInterceptor(ApiKeys keys, ILogger<ApiKeyServerInterceptor> logger)
    {
        _keys = keys;
        _logger = logger;
    }

    public override async Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        var (key, caller) = Authenticate(context);
        using var _ = _keys.EndWhenRevoked(key, caller, context.GetHttpContext().Abort); // the Host then reconnects, with its key of that moment
        await continuation(requestStream, responseStream, context);
    }

    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        Authenticate(context);
        return continuation(request, context);
    }

    private (string? Key, ApiKeyIdentity Caller) Authenticate(ServerCallContext context)
    {
        var presented = context.RequestHeaders.GetValue(MetadataKey);
        if (_keys.Identify(presented) is not { } caller)
        {
            _logger.LogWarning("Rejected gRPC call from {Peer}: missing or invalid API key", context.Peer);
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Missing or invalid API key"));
        }
        if (!caller.Roles.Contains(ApiKeyRole.Host))
        {
            _logger.LogWarning("Rejected gRPC call from {Peer}: API key '{Name}' does not have the Host role", context.Peer, caller.Name);
            throw new RpcException(new Status(StatusCode.PermissionDenied, "The API key does not have the Host role"));
        }
        return (presented, caller);
    }
}
