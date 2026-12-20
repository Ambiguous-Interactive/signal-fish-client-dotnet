#nullable enable
namespace SignalFish.Client.V3
{
    /// <summary>
    /// An asynchronous step of an <see cref="IRtcSession"/>, such as setting
    /// a description. <see cref="RtcSessionDriver"/> polls it.
    /// </summary>
    public interface IRtcOperation
    {
        /// <summary>Gets a value indicating whether the step is complete.</summary>
        bool IsDone { get; }

        /// <summary>
        /// Gets the error of a complete step that failed, or
        /// <see langword="null"/> when it succeeded or is not complete.
        /// </summary>
        string? ErrorMessage { get; }
    }
}
