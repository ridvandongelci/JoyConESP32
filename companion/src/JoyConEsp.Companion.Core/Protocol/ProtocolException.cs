namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>A payload couldn't be decoded (too short, invalid value).</summary>
public sealed class ProtocolException : FormatException
{
    /// <summary>Creates the exception.</summary>
    public ProtocolException(string message)
        : base(message)
    {
    }
}
