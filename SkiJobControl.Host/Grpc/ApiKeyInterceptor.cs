using Grpc.Core;
using Grpc.Core.Interceptors;

namespace SkiJobControl.Host.Grpc;

/// <summary>Adds the shared <c>x-api-key</c> header to every outgoing gRPC call.</summary>
public sealed class ApiKeyInterceptor : Interceptor
{
    public const string HeaderName = "x-api-key";

    private readonly string? _apiKey;

    public ApiKeyInterceptor(string? apiKey) => _apiKey = apiKey;

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncDuplexStreamingCallContinuation<TRequest, TResponse> continuation)
        => continuation(WithKey(context));

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        => continuation(request, WithKey(context));

    private ClientInterceptorContext<TRequest, TResponse> WithKey<TRequest, TResponse>(ClientInterceptorContext<TRequest, TResponse> context)
        where TRequest : class where TResponse : class
    {
        if (string.IsNullOrEmpty(_apiKey)) return context;

        var headers = context.Options.Headers ?? new Metadata();
        headers.Add(HeaderName, _apiKey);
        return new ClientInterceptorContext<TRequest, TResponse>(context.Method, context.Host, context.Options.WithHeaders(headers));
    }
}
