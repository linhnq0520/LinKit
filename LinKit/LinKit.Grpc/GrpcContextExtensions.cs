using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grpc.Core;

namespace LinKit.Grpc;

/// <summary>
/// Reads incoming gRPC headers from a <see cref="ServerCallContext"/>.
/// </summary>
/// <remarks>
/// Header lookup is case-insensitive. Prefer the overload that takes a <see cref="JsonSerializerContext"/>: the
/// parameterless generic overload falls back to reflection-based JSON and is therefore flagged as trimming- and
/// AOT-unsafe.
/// </remarks>
public static class GrpcContextExtensions
{
    /// <summary>Returns the raw incoming metadata, or <see langword="null"/> when the call carried none.</summary>
    /// <param name="context">Server call context for the current request.</param>
    public static Metadata? GetHeaders(this ServerCallContext context)
    {
        Metadata? headers = context.RequestHeaders;
        return headers;
    }

    /// <summary>Returns the first header value matching <paramref name="key"/>, or <see langword="null"/> when absent.</summary>
    /// <param name="context">Server call context for the current request.</param>
    /// <param name="key">Header name; matched case-insensitively.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or whitespace.</exception>
    public static string? GetHeaderValue(this ServerCallContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Header key must be provided", nameof(key));
        }

        return context
            .RequestHeaders.FirstOrDefault(h =>
                string.Equals(h.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            ?.Value;
    }

    /// <summary>
    /// Reads a header and converts it to <typeparamref name="T"/> using source-generated serialization metadata, which
    /// keeps the read trim- and AOT-safe.
    /// </summary>
    /// <typeparam name="T">Target type; value types are converted with <see cref="Convert.ChangeType(object, Type)"/>, other
    /// types are deserialized from JSON.</typeparam>
    /// <param name="context">Server call context for the current request.</param>
    /// <param name="key">Header name; matched case-insensitively.</param>
    /// <param name="serializerContext">Serialization metadata used for reference types.</param>
    /// <returns>The converted value, or <see langword="default"/> when the header is absent or empty.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or whitespace.</exception>
    /// <exception cref="InvalidCastException">The header value cannot be converted or deserialized to <typeparamref name="T"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="serializerContext"/> is <see langword="null"/> and a
    /// reference type needs deserialization.</exception>
    public static T? GetHeaderValue<T>(
        this ServerCallContext context,
        string key,
        JsonSerializerContext serializerContext
    )
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Header key must be provided", nameof(key));
        }

        var value = context
            .RequestHeaders.FirstOrDefault(h =>
                string.Equals(h.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            ?.Value;

        if (string.IsNullOrEmpty(value))
        {
            return default;
        }

        var targetType = typeof(T);
        if (targetType == typeof(string))
        {
            return (T)(object)value;
        }

        if (targetType.IsValueType)
        {
            if (TryConvertScalar<T>(value, out var converted))
                return converted;

            throw new InvalidCastException(
                $"Cannot convert header '{key}' with value '{value}' to type {targetType.Name}."
            );
        }

        if (serializerContext is null)
        {
            throw new InvalidOperationException(
                $"A JsonSerializerContext is required to deserialize header '{key}' to {targetType.Name} in AOT mode."
            );
        }

        try
        {
            return (T?)JsonSerializer.Deserialize(value, targetType, serializerContext);
        }
        catch (JsonException ex)
        {
            throw new InvalidCastException(
                $"Cannot deserialize header '{key}' with value '{value}' to type {targetType.Name}.",
                ex
            );
        }
    }

    /// <summary>
    /// Reads a header and converts it to <typeparamref name="T"/> without requiring a
    /// <see cref="JsonSerializerContext"/>. Reference types fall back to reflection-based JSON, so this
    /// overload is flagged as trimming- and AOT-unsafe; prefer the overload that takes a
    /// <see cref="JsonSerializerContext"/> in Native AOT deployments.
    /// </summary>
    [RequiresUnreferencedCode(
        "Reference-type headers are deserialized with reflection-based System.Text.Json. Use the JsonSerializerContext overload instead."
    )]
    [RequiresDynamicCode(
        "Reference-type headers are deserialized with reflection-based System.Text.Json. Use the JsonSerializerContext overload instead."
    )]
    public static T? GetHeaderValue<T>(this ServerCallContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Header key must be provided", nameof(key));
        }

        var value = context
            .RequestHeaders.FirstOrDefault(h =>
                string.Equals(h.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            ?.Value;

        if (string.IsNullOrEmpty(value))
        {
            return default;
        }

        var targetType = typeof(T);
        if (targetType == typeof(string))
        {
            return (T)(object)value;
        }

        if (targetType.IsValueType)
        {
            if (TryConvertScalar<T>(value, out var converted))
                return converted;

            throw new InvalidCastException(
                $"Cannot convert header '{key}' with value '{value}' to type {targetType.Name}."
            );
        }

        try
        {
            return (T?)JsonSerializer.Deserialize(value, targetType);
        }
        catch (JsonException ex)
        {
            throw new InvalidCastException(
                $"Cannot deserialize header '{key}' with value '{value}' to type {targetType.Name}.",
                ex
            );
        }
    }

    /// <summary>
    /// Converts a header string to a scalar type. Parsing is culture invariant (a header contract must not depend on
    /// the server locale), unwraps <see cref="Nullable{T}"/> (which <c>Convert.ChangeType</c> cannot handle) and
    /// supports enums, GUIDs, dates and time spans that <c>Convert.ChangeType</c> also rejects.
    /// </summary>
    private static bool TryConvertScalar<T>(string value, out T result)
    {
        var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        try
        {
            object converted;
            if (type == typeof(string))
                converted = value;
            else if (type == typeof(bool))
                converted = bool.Parse(value);
            else if (type.IsEnum)
                converted = Enum.Parse(type, value, ignoreCase: true);
            else if (type == typeof(Guid))
                converted = Guid.Parse(value);
            else if (type == typeof(DateOnly))
                converted = DateOnly.Parse(value, CultureInfo.InvariantCulture);
            else if (type == typeof(TimeOnly))
                converted = TimeOnly.Parse(value, CultureInfo.InvariantCulture);
            else if (type == typeof(DateTime))
                converted = DateTime.Parse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind
                );
            else if (type == typeof(DateTimeOffset))
                converted = DateTimeOffset.Parse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind
                );
            else if (type == typeof(TimeSpan))
                converted = TimeSpan.Parse(value, CultureInfo.InvariantCulture);
            else
                converted = Convert.ChangeType(value, type, CultureInfo.InvariantCulture);

            result = (T)converted;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            result = default!;
            return false;
        }
    }
}
