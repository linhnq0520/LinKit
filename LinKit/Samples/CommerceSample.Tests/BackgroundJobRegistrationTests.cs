using System.Reflection;
using LinKit.Core.Cqrs;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CommerceSample.Tests;

/// <summary>
/// Runtime coverage for the generated <c>AddBackgroundJobs()</c> guard. A job-only application must still get the
/// unkeyed mediator and its handlers; an application that already registered CQRS must not get a duplicate; a keyed
/// mediator alone must not make the guard skip the unkeyed registration.
/// </summary>
public sealed class BackgroundJobRegistrationTests
{
    [Fact]
    public void JobOnlyApplicationRegistersUnkeyedCqrs()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();

        InvokeBackgroundJobs(builder);

        Assert.Contains(
            builder.Services,
            descriptor => descriptor.ServiceType == typeof(IMediator) && !descriptor.IsKeyedService
        );
        Assert.Contains(
            builder.Services,
            descriptor => descriptor.ServiceType == typeof(IMediator) && descriptor.IsKeyedService
        );
    }

    [Fact]
    public void CallingCqrsAndBackgroundJobsKeepsOneUnkeyedMediator()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        InvokeCqrs(builder.Services);

        InvokeBackgroundJobs(builder);

        Assert.Single(
            builder.Services,
            descriptor => descriptor.ServiceType == typeof(IMediator) && !descriptor.IsKeyedService
        );
    }

    [Fact]
    public void KeyedMediatorDoesNotMakeTheGuardSkipUnkeyedCqrs()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Services.Add(
            new ServiceDescriptor(
                typeof(IMediator),
                "jobs",
                typeof(object),
                ServiceLifetime.Singleton
            )
        );

        InvokeBackgroundJobs(builder);

        Assert.Contains(
            builder.Services,
            descriptor => descriptor.ServiceType == typeof(IMediator) && !descriptor.IsKeyedService
        );
        Assert.Contains(
            builder.Services,
            descriptor => descriptor.ServiceType == typeof(IMediator) && descriptor.IsKeyedService
        );
    }

    private static void InvokeBackgroundJobs(WebApplicationBuilder builder)
    {
        MethodInfo method = GeneratedType("BackgroundJobExtensions")
            .GetMethod("AddBackgroundJobs", BindingFlags.Public | BindingFlags.Static)!;
        method.Invoke(null, [builder, "BackgroundJobsConfig.json"]);
    }

    private static void InvokeCqrs(IServiceCollection services)
    {
        MethodInfo method = GeneratedType("ServicesExtensions")
            .GetMethod("AddLinKitCqrs", BindingFlags.Public | BindingFlags.Static)!;
        method.Invoke(null, [services, null]);
    }

    private static Type GeneratedType(string name) =>
        typeof(Program).Assembly.GetType($"CommerceSample.Generated.{name}", throwOnError: true)!;
}
