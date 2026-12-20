#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>The kind of a <see cref="MeshPeerEvent"/>.</summary>
    public enum MeshPeerEventKind : byte
    {
        /// <summary>Sentinel for <c>default(MeshPeerEventKind)</c>; not an event kind.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not an event kind. Compare against default(MeshPeerEventKind) instead."
        )]
        None = 0,

        /// <summary>The direct data path to the peer opened.</summary>
        Connected = 1,

        /// <summary>
        /// The direct data path to the peer closed or failed. Send to the
        /// peer through the server relay until it connects again.
        /// </summary>
        Disconnected = 2,

        /// <summary>A message arrived from the peer on the direct data path.</summary>
        Data = 3,
    }
}
