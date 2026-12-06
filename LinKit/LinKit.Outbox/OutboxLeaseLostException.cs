using System;

namespace LinKit.Outbox;

/// <summary>
/// Thrown when a publisher tries to record the outcome of a message whose lease has already been taken over by
/// another publisher instance. The outcome of the abandoned attempt is unknown; the message is owned by the new
/// lease holder, so the caller must drop its update instead of overwriting the new owner's state.
/// </summary>
public sealed class OutboxLeaseLostException : Exception
{
    /// <summary>Creates the exception for a message whose lease was lost.</summary>
    /// <param name="messageId">Identifier of the outbox message.</param>
    public OutboxLeaseLostException(Guid messageId)
        : base(
            $"The lease for outbox message '{messageId}' was lost; another publisher instance owns the message."
        )
    {
        MessageId = messageId;
    }

    /// <summary>Identifier of the outbox message whose lease was lost.</summary>
    public Guid MessageId { get; }
}
