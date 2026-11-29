using LinKit.Core.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LinKit.Messaging.Tests;

public sealed class MessageConsumeInterceptorTests
{
    [Fact]
    public void Dispose_ContinuesAfterFailureAndIsIdempotent()
    {
        var disposed = new List<string>();
        using var provider = new ServiceCollection()
            .AddSingleton<IMessageConsumeInterceptor>(
                new RecordingInterceptor("first", disposed)
            )
            .AddSingleton<IMessageConsumeInterceptor>(
                new RecordingInterceptor("second", disposed, throwOnDispose: true)
            )
            .BuildServiceProvider();

        IDisposable scope = MessageConsumeInterceptors.Enter(
            provider,
            new Dictionary<string, object>()
        );

        var exception = Assert.Throws<InvalidOperationException>(scope.Dispose);
        Assert.Equal("second", exception.Message);
        Assert.Equal(new[] { "second", "first" }, disposed);

        scope.Dispose();
        Assert.Equal(new[] { "second", "first" }, disposed);
    }

    private sealed class RecordingInterceptor(
        string name,
        List<string> disposed,
        bool throwOnDispose = false
    ) : IMessageConsumeInterceptor
    {
        public IDisposable Enter(
            IServiceProvider scopedServices,
            IReadOnlyDictionary<string, object> headers
        ) => new RecordingScope(name, disposed, throwOnDispose);
    }

    private sealed class RecordingScope(string name, List<string> disposed, bool throwOnDispose)
        : IDisposable
    {
        public void Dispose()
        {
            disposed.Add(name);
            if (throwOnDispose)
                throw new InvalidOperationException(name);
        }
    }
}
