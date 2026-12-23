namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>One decoded frame: <c>type seq payload</c> with a valid CRC.</summary>
/// <param name="Type">The message type.</param>
/// <param name="Seq">The sequence number.</param>
/// <param name="Payload">The payload bytes (0..1200). Treat as read-only.</param>
public sealed record Frame(MessageType Type, byte Seq, byte[] Payload)
{
    /// <inheritdoc />
    public override string ToString() => $"{Type} seq={Seq} len={Payload.Length}";
}
