using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;

namespace LinKit.Data.Generator;

/// <summary>
/// Structural equality for the generator's pipeline models. They are mutable classes built during the syntax
/// transform, so their default equality is reference equality: without a comparer Roslyn treats every run as changed
/// and re-emits every generated file on each keystroke.
/// </summary>
/// <remarks>
/// Comparison walks public properties (the models are plain property bags) and special-cases <see cref="Location"/>
/// because each compilation creates new location instances for the same source span. The public surface of the models
/// is exactly what the generator reads, so an equal model cannot produce different output.
/// </remarks>
/// <summary>Diagnostic hook used by the generator tests to explain a cache miss.</summary>
internal static class ModelComparerDiagnostics
{
    internal static string? LastDifference { get; set; }
}

internal sealed class ModelComparer<T> : IEqualityComparer<T>
    where T : class
{
    public static readonly ModelComparer<T> Instance = new();

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertyCache = new();



    public bool Equals(T? x, T? y) => DeepEquals(x, y);

    public int GetHashCode(T obj) => DeepHash(obj);

    private static int DeepHash(object? value)
    {
        if (value is null)
            return 0;

        Type type = value.GetType();
        unchecked
        {
            int hash = type.FullName?.GetHashCode() ?? type.Name.GetHashCode();

            if (value is string text)
                return Combine(hash, text.GetHashCode());

            if (value is Location location)
            {
                hash = Combine(hash, location.SourceTree?.FilePath?.GetHashCode() ?? 0);
                return Combine(hash, location.SourceSpan.GetHashCode());
            }

            if (
                type.IsPrimitive
                || type.IsEnum
                || value is decimal
                || value is DateTime
                || value is Guid
            )
                return Combine(hash, value.GetHashCode());

            if (value is IEnumerable enumerable)
            {
                int count = 0;
                foreach (object? item in enumerable)
                {
                    hash = Combine(hash, DeepHash(item));
                    count++;
                }
                return Combine(hash, count);
            }

            foreach (PropertyInfo property in GetProperties(type))
                hash = Combine(hash, DeepHash(property.GetValue(value)));

            return hash;
        }
    }

    private static int Combine(int left, int right) => unchecked((left * 31) + right);

    private static bool DeepEquals(object? x, object? y)
    {
        if (ReferenceEquals(x, y))
            return true;
        if (x is null || y is null)
            return false;

        Type type = x.GetType();
        if (type != y.GetType())
            return false;

        if (x is string text)
            return text == (string)y;

        if (x is Location leftLocation)
        {
            var rightLocation = (Location)y;
            return leftLocation.SourceTree?.FilePath == rightLocation.SourceTree?.FilePath
                && leftLocation.SourceSpan == rightLocation.SourceSpan;
        }

        if (type.IsPrimitive || type.IsEnum || x is decimal || x is DateTime || x is Guid)
            return x.Equals(y);

        if (x is IEnumerable left && y is IEnumerable right)
        {
            IEnumerator leftEnumerator = left.GetEnumerator();
            IEnumerator rightEnumerator = right.GetEnumerator();
            try
            {
                while (true)
                {
                    bool leftNext = leftEnumerator.MoveNext();
                    bool rightNext = rightEnumerator.MoveNext();
                    if (leftNext != rightNext)
                        return false;
                    if (!leftNext)
                        return true;
                    if (!DeepEquals(leftEnumerator.Current, rightEnumerator.Current))
                        return false;
                }
            }
            finally
            {
                (leftEnumerator as IDisposable)?.Dispose();
                (rightEnumerator as IDisposable)?.Dispose();
            }
        }

        foreach (PropertyInfo property in GetProperties(type))
        {
            if (property.GetIndexParameters().Length > 0)
                continue;

            if (!DeepEquals(property.GetValue(x), property.GetValue(y)))
            {
                ModelComparerDiagnostics.LastDifference = $"{type.Name}.{property.Name}";
                return false;
            }
        }

        return true;
    }

    private static PropertyInfo[] GetProperties(Type type) =>
        PropertyCache.GetOrAdd(
            type,
            static modelType =>
                modelType
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.GetIndexParameters().Length == 0)
                    .ToArray()
        );
}
