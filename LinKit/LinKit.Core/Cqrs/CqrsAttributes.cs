using System;

namespace LinKit.Core.Cqrs;

/// <summary>
/// Explicitly marks a class as a CQRS request handler for discovery by the LinKit source generator.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class CqrsHandlerAttribute : Attribute { }

/// <summary>
/// Defines a "context" to register multiple handlers at once, useful for modular architectures.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class CqrsContextAttribute : Attribute
{
    /// <summary>
    /// Gets the types whose assemblies are scanned for handlers when this context is registered.
    /// </summary>
    public Type[] AssemblyMarkerTypes { get; }

    /// <summary>
    /// Initializes the attribute.
    /// </summary>
    /// <param name="assemblyMarkerTypes">
    /// One type per assembly to scan. A single marker per module is enough; the whole assembly is scanned.
    /// </param>
    public CqrsContextAttribute(params Type[] assemblyMarkerTypes) =>
        AssemblyMarkerTypes = assemblyMarkerTypes;
}

/// <summary>
/// Marks a class as a pipeline behavior, specifying the type it applies to and its execution order.
/// The behavior is generated into the pipeline of every request that matches the target: the request type
/// itself, an interface it implements (directly or through a base class), a base class it derives from,
/// <c>typeof(object)</c> or <c>typeof(IRequest&lt;&gt;)</c> for every request, and so on.
/// Multiple attributes target the union of their request families; if several targets match, the behavior is
/// included once using the lowest matching <see cref="Order"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class CqrsBehaviorAttribute : Attribute
{
    /// <summary>
    /// Gets the type the behavior is registered against. It may be an open generic contract interface such as
    /// <c>typeof(IPipelineBehavior&lt;,&gt;)</c>/<c>typeof(ICommand)</c>, a marker interface implemented by the
    /// requests, a base class shared by the requests, a closed generic contract such as
    /// <c>typeof(IRequest&lt;Guid&gt;)</c>, or <c>typeof(object)</c> to match them all. Open generic targets match
    /// every construction; closed generic targets match only the exact type arguments.
    /// </summary>
    public Type TargetInterface { get; }

    /// <summary>
    /// Gets or sets the position of the behavior in the pipeline. Lower values run first (outermost).
    /// </summary>
    public int Order { get; set; }

    /// <summary>
    /// Initializes the attribute.
    /// </summary>
    /// <param name="targetInterface">
    /// Contract interface, base class or request type the behavior applies to; <c>typeof(object)</c> matches every
    /// request.
    /// </param>
    /// <param name="order">Position in the pipeline; lower values run first.</param>
    public CqrsBehaviorAttribute(Type targetInterface, int order = 0)
    {
        TargetInterface = targetInterface;
        Order = order;
    }
}

/// <summary>
/// Applies specific, ad-hoc pipeline behaviors directly to a request class.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ApplyBehaviorAttribute : Attribute
{
    /// <summary>
    /// Gets the behavior types applied to the annotated request, in the order they were declared.
    /// </summary>
    public Type[] BehaviorTypes { get; }

    /// <summary>
    /// Initializes the attribute.
    /// </summary>
    /// <param name="behaviorTypes">Behavior types to run around this request.</param>
    public ApplyBehaviorAttribute(params Type[] behaviorTypes) => BehaviorTypes = behaviorTypes;
}
