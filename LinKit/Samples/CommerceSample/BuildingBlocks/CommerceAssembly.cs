using LinKit.Core.Cqrs;

namespace CommerceSample.BuildingBlocks;

/// <summary>
/// Single discovery marker for this assembly. Every handler, validator, behavior and saga step is found without an
/// attribute on each type; the marker only tells the generator which assembly to scan.
/// </summary>
[CqrsContext(typeof(CommerceAssembly))]
public sealed class CommerceAssembly;
