#nullable enable
namespace SignalFish.Client.Adapters.WebRtc.Editor
{
    using System;
    using System.Linq;
    using UnityEditor;
    using UnityEditor.Build;
    using UnityEditor.Compilation;

    /// <summary>
    /// Toggles the <c>SIGNALFISH_WEBRTC</c> scripting define across every
    /// build target while com.unity.webrtc is installed. The package
    /// depends on com.unity.webrtc, so the Package Manager installs it and
    /// the asmdef's <c>versionDefines</c> already gate the runtime
    /// assembly; the global define also reaches the WebGL fallback and
    /// game code (<c>#if SIGNALFISH_WEBRTC</c>), which no asmdef-scoped
    /// define can.
    ///
    /// The probe is the compiled <c>Unity.WebRTC</c> assembly or the UPM
    /// package marker, so a fresh install needs one editor compile before
    /// the define lands (the standard cost of define detectors).
    /// </summary>
    [InitializeOnLoad]
    internal static class SignalFishWebRtcDefineDetector
    {
        private const string Define = "SIGNALFISH_WEBRTC";

        /// <summary>The package pins com.unity.webrtc's runtime assembly name.</summary>
        private const string WebRtcAssemblyName = "Unity.WebRTC";

        /// <summary>The package pins com.unity.webrtc's UPM package name.</summary>
        private const string WebRtcPackageName = "com.unity.webrtc";

        private const double RescanIntervalSeconds = 5.0;

        private static double _nextRescanTime;

        static SignalFishWebRtcDefineDetector()
        {
            EditorApplication.update += Rescan;
        }

        private static void Rescan()
        {
            if (EditorApplication.timeSinceStartup < _nextRescanTime)
            {
                return;
            }

            _nextRescanTime = EditorApplication.timeSinceStartup + RescanIntervalSeconds;
            Apply(WebRtcIsPresent());
        }

        private static bool WebRtcIsPresent()
        {
            if (
                UnityEditor.PackageManager.PackageInfo.FindForAssetPath(
                    $"Packages/{WebRtcPackageName}"
                ) != null
            )
            {
                return true;
            }

            return CompilationPipeline
                .GetAssemblies()
                .Any(assembly =>
                    string.Equals(assembly.name, WebRtcAssemblyName, StringComparison.Ordinal)
                );
        }

        private static void Apply(bool webRtcPresent)
        {
            /*
                Valid build target groups vary by Unity version and license;
                an invalid one throws and is skipped rather than failing the
                whole pass.
            */
            foreach (BuildTargetGroup group in Enum.GetValues(typeof(BuildTargetGroup)))
            {
                if (group == BuildTargetGroup.Unknown)
                {
                    continue;
                }

                try
                {
                    NamedBuildTarget target = NamedBuildTarget.FromBuildTargetGroup(group);
                    string current = PlayerSettings.GetScriptingDefineSymbols(target);
                    string updated = Toggle(current, webRtcPresent);
                    if (updated != current)
                    {
                        PlayerSettings.SetScriptingDefineSymbols(target, updated);
                    }
                }
                catch (ArgumentException)
                {
                    // Not a valid scripting group on this Unity version.
                }
                catch (NotSupportedException)
                {
                    // Not a valid scripting group on this Unity version.
                }
            }
        }

        private static string Toggle(string defines, bool webRtcPresent)
        {
            string[] parts = defines
                .Split(';')
                .Select(part => part.Trim())
                .Where(part => part.Length > 0)
                .Where(part => part != Define)
                .ToArray();
            if (!webRtcPresent)
            {
                /*
                    The define without com.unity.webrtc would dangle the
                    package's Unity.WebRTC reference; removing it keeps the
                    assembly skipped.
                */
                return string.Join(";", parts);
            }

            return string.Join(";", parts.Concat(new[] { Define }));
        }
    }
}
