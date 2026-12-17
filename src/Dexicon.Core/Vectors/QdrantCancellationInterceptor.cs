using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Dexicon.Core.Vectors;

/// <summary>
/// Makes a call the caller cancelled throw <see cref="OperationCanceledException"/>. Without it the gRPC
/// client throws an <see cref="RpcException"/> with <see cref="StatusCode.Cancelled"/>, which the
/// <c>is not OperationCanceledException</c> filters around the vector store catch as a failure.
///
/// <c>GrpcChannelOptions.ThrowOperationCanceledOnCancellation</c> is not used: <c>QdrantChannel</c> takes no
/// channel options, and the option also turns a server's DEADLINE_EXCEEDED into a cancellation. Here a
/// status is converted only when the call's own token is cancelled. Only asynchronous unary
/// calls are converted, which is what the store makes.
/// </summary>
internal sealed class QdrantCancellationInterceptor : Interceptor
{
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        var call = continuation(request, context);
        return new AsyncUnaryCall<TResponse>(
            ResponseAsync(call.ResponseAsync, context.Options.CancellationToken),
            call.ResponseHeadersAsync, call.GetStatus, call.GetTrailers, call.Dispose);
    }

    private static async Task<TResponse> ResponseAsync<TResponse>(Task<TResponse> response, CancellationToken ct)
    {
        try
        {
            return await response.ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, ct);
        }
    }
}
