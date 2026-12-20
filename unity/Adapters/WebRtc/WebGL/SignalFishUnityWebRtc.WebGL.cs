#nullable enable
namespace SignalFish.Client.Adapters.WebRtc
{
    using System;
    using SignalFish.Client.V3;

    /// <summary>
    /// The WebGL stand-in for the Signal Fish WebRTC driver. com.unity.webrtc
    /// does not build for WebGL, so this assembly (WebGL players only) keeps
    /// game code compiling and reports the platform as unsupported: check
    /// <see cref="IsSupported"/> and keep the room on the server relay.
    /// </summary>
    public static class SignalFishUnityWebRtc
    {
        private const string Unsupported =
            "com.unity.webrtc does not build for WebGL, so the Signal Fish WebRTC driver is not available here. Check SignalFishUnityWebRtc.IsSupported and send through the server relay.";

        /// <summary>Gets <see langword="false"/>: WebGL has no driver.</summary>
        public static bool IsSupported => false;

        /// <summary>Throws: WebGL has no driver.</summary>
        /// <exception cref="PlatformNotSupportedException">Always.</exception>
        public static RtcSessionDriver CreateDriver() =>
            throw new PlatformNotSupportedException(Unsupported);

        /// <summary>Throws: WebGL has no driver.</summary>
        /// <exception cref="PlatformNotSupportedException">Always.</exception>
        public static RtcSessionDriver CreateDriver(TimeSpan connectTimeout) =>
            throw new PlatformNotSupportedException(Unsupported);
    }
}
