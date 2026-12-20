#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>The type of a session description given to an <see cref="IRtcSession"/>.</summary>
    public enum RtcDescriptionKind : byte
    {
        /// <summary>Sentinel for <c>default(RtcDescriptionKind)</c>; not a description type.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a description type. Compare against default(RtcDescriptionKind) instead."
        )]
        None = 0,

        /// <summary>An SDP offer.</summary>
        Offer = 1,

        /// <summary>An SDP answer.</summary>
        Answer = 2,
    }
}
