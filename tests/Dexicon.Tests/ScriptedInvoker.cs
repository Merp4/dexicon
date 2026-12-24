using Google.Protobuf;
using Grpc.Core;
using Qdrant.Client.Grpc;

namespace Dexicon.Tests;

/// <summary>A channel that answers calls from a script and keeps every request.</summary>
internal sealed class ScriptedInvoker : CallInvoker
{
    public List<IMessage> Requests { get; } = [];

    /// <summary>The answer to a request, or null for an empty one.</summary>
    public Func<IMessage, IMessage?> Respond { get; set; } = _ => null;

    public Func<CreateFieldIndexCollection, Exception?> FailIndex { get; set; } = _ => null;

    public Func<UpdateBatchPoints, Exception?> FailUpdate { get; set; } = _ => null;

    public Func<GetPoints, Exception?> FailGet { get; set; } = _ => null;

    public IEnumerable<T> Of<T>() where T : IMessage => Requests.OfType<T>();

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
        Requests.Add((IMessage)request);

        var failure = request switch
        {
            CreateFieldIndexCollection index => FailIndex(index),
            UpdateBatchPoints update => FailUpdate(update),
            GetPoints get => FailGet(get),
            _ => null,
        };
        if (failure is not null)
        {
            return new AsyncUnaryCall<TResponse>(
                Task.FromException<TResponse>(failure), Task.FromResult(new Metadata()),
                () => new Status(StatusCode.Unavailable, "down"), () => new Metadata(), () => { });
        }

        var response = Respond((IMessage)request) is TResponse scripted ? scripted : Activator.CreateInstance<TResponse>();
        return new AsyncUnaryCall<TResponse>(
            Task.FromResult(response), Task.FromResult(new Metadata()), () => Status.DefaultSuccess,
            () => new Metadata(), () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
        throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
        throw new NotSupportedException();

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options) =>
        throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options) =>
        throw new NotSupportedException();
}
