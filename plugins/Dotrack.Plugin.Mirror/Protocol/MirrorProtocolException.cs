namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// Exception raised when encoding, decoding, or validating a <c>mirror-v1</c> wire frame fails.
/// </summary>
public sealed class MirrorProtocolException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorProtocolException"/> class.
    /// </summary>
    public MirrorProtocolException(string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
    }

    /// <summary>
    /// Gets the canonical <c>mirror-v1</c> error code describing the protocol failure.
    /// </summary>
    public string ErrorCode { get; }
}
