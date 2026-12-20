#nullable enable
namespace SignalFish.Client.V3
{
    /// <summary>An <see cref="IRtcOperation"/> that creates an offer or an answer.</summary>
    public interface IRtcDescriptionOperation : IRtcOperation
    {
        /// <summary>Gets the created SDP; meaningful only when the step is complete without an error.</summary>
        string Sdp { get; }
    }
}
