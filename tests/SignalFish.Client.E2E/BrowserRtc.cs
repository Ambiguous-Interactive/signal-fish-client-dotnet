namespace SignalFish.Client.E2E
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Diagnostics.CodeAnalysis;
    using System.IO;
    using System.Text.Json.Nodes;
    using System.Threading;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;

    /// <summary>
    /// The <see cref="IRtcSession"/> port of <see cref="RtcSessionDriver"/>
    /// backed by <c>RTCPeerConnection</c> in headless Chromium
    /// (<c>Browser/rtc-port-peer.mjs</c>, through Playwright). Chromium runs
    /// the libwebrtc that com.unity.webrtc wraps, so the driver meets the
    /// event order of the stack it ships on. The port copies the Unity
    /// bridge's mapping: a failed or closed connection is
    /// <see cref="IRtcSessionEvents.OnFailed"/>, a candidate before the
    /// remote description is refused, a disposed session reports nothing.
    /// </summary>
    /// <remarks>
    /// Events wait in a queue until <see cref="Dispatch"/> runs them on the
    /// caller's thread, as Unity runs WebRTC callbacks on its main thread.
    /// </remarks>
    internal sealed class BrowserRtcHost : IDisposable
    {
        /// <summary>The path of <c>rtc-port-peer.mjs</c>; relative paths are relative to the repository root.</summary>
        internal const string PeerVariable = "SIGNALFISH_E2E_BROWSER_PEER";

        /// <summary>Set to <c>1</c> to fail, not skip, when <see cref="PeerVariable"/> is missing.</summary>
        internal const string RequireVariable = "SIGNALFISH_E2E_REQUIRE_BROWSER";

        private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

        /// <summary>Gets whether a browser peer script was provided.</summary>
        internal static bool IsConfigured =>
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PeerVariable));

        /// <summary>Gets whether the run requires the browser scenarios.</summary>
        internal static bool IsRequired =>
            Environment.GetEnvironmentVariable(RequireVariable) == "1";

        /// <summary>Gets the errors the page reported for commands without a result.</summary>
        internal IReadOnlyList<string> Errors => _errors;

        private readonly Process _process;
        private readonly ConcurrentQueue<string> _lines = new ConcurrentQueue<string>();
        private readonly Dictionary<string, BrowserRtcSession> _sessions =
            new Dictionary<string, BrowserRtcSession>();
        private readonly Dictionary<string, BrowserRtcChannel> _channels =
            new Dictionary<string, BrowserRtcChannel>();
        private readonly Dictionary<int, BrowserRtcOperation> _operations =
            new Dictionary<int, BrowserRtcOperation>();
        private readonly List<string> _errors = new List<string>();
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim();
        private int _nextSession;
        private int _nextChannel;
        private int _nextRequest;
        private bool _disposed;

        /// <summary>Starts the browser and waits for its page.</summary>
        internal BrowserRtcHost()
        {
            string root = RepositoryRoot();
            string script = Environment.GetEnvironmentVariable(PeerVariable)!;
            ProcessStartInfo start = new ProcessStartInfo("node")
            {
                WorkingDirectory = root,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add(Path.GetFullPath(script, root));
            _process = Process.Start(start)
                ?? throw new InvalidOperationException("node did not start the browser peer.");
            _process.ErrorDataReceived += (_, line) =>
            {
                if (line.Data is not null)
                {
                    TestContext.Progress.WriteLine("[browser] " + line.Data);
                }
            };
            _process.BeginErrorReadLine();
            Thread reader = new Thread(Read) { IsBackground = true, Name = "browser peer" };
            reader.Start();
            if (!_ready.Wait(StartTimeout))
            {
                Dispose();
                throw new TimeoutException(
                    $"The browser peer was not ready within {StartTimeout.TotalSeconds:F0}s."
                );
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                Send(new JsonObject { ["op"] = "quit" });
                if (!_process.WaitForExit(10_000))
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (IOException)
            {
                // The process already ended.
            }
            catch (InvalidOperationException)
            {
                // The process already ended.
            }

            _process.Dispose();
            _ready.Dispose();
        }

        /// <summary>A factory whose sessions use every candidate.</summary>
        internal BrowserRtcFactory Factory() => new BrowserRtcFactory(this, "all");

        /// <summary>
        /// A factory whose sessions use relay candidates only. With no TURN
        /// server in the plan they gather none, so their ICE never connects.
        /// </summary>
        internal BrowserRtcFactory RelayOnlyFactory() => new BrowserRtcFactory(this, "relay");

        /// <summary>Runs the queued browser events on this thread.</summary>
        internal void Dispatch()
        {
            while (_lines.TryDequeue(out string? line))
            {
                Apply(JsonNode.Parse(line)!.AsObject());
            }
        }

        internal IRtcSession Create(
            IReadOnlyList<IceServerInfo> iceServers,
            IRtcSessionEvents events,
            string policy
        )
        {
            _nextSession++;
            string id = "s" + _nextSession;
            JsonArray servers = new JsonArray();
            foreach (IceServerInfo server in iceServers)
            {
                JsonArray urls = new JsonArray();
                foreach (string url in server.Urls)
                {
                    urls.Add(url);
                }

                JsonObject entry = new JsonObject { ["urls"] = urls };
                if (server.Username is not null)
                {
                    entry["username"] = server.Username;
                }

                if (server.Credential is not null)
                {
                    entry["credential"] = server.Credential;
                }

                servers.Add(entry);
            }

            BrowserRtcSession session = new BrowserRtcSession(this, id, events);
            _sessions[id] = session;
            Send(
                new JsonObject
                {
                    ["op"] = "create",
                    ["session"] = id,
                    ["iceServers"] = servers,
                    ["policy"] = policy,
                }
            );
            return session;
        }

        internal BrowserRtcOperation Request(
            string op,
            BrowserRtcSession session,
            JsonObject command,
            bool setsRemote
        )
        {
            _nextRequest++;
            BrowserRtcOperation operation = new BrowserRtcOperation(session, setsRemote);
            _operations[_nextRequest] = operation;
            command["op"] = op;
            command["session"] = session.Id;
            command["req"] = _nextRequest;
            Send(command);
            return operation;
        }

        internal BrowserRtcChannel CreateChannel(
            BrowserRtcSession session,
            string label,
            bool ordered,
            int? maxRetransmits
        )
        {
            _nextChannel++;
            string id = "l" + _nextChannel;
            BrowserRtcChannel channel = new BrowserRtcChannel(
                this,
                session,
                id,
                label,
                ordered,
                maxRetransmits,
                null
            );
            _channels[id] = channel;
            Send(
                new JsonObject
                {
                    ["op"] = "createChannel",
                    ["session"] = session.Id,
                    ["channel"] = id,
                    ["label"] = label,
                    ["ordered"] = ordered,
                    ["maxRetransmits"] = maxRetransmits,
                }
            );
            return channel;
        }

        internal void Send(JsonObject command)
        {
            _process.StandardInput.WriteLine(command.ToJsonString());
            _process.StandardInput.Flush();
        }

        private static string RepositoryRoot()
        {
            DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SignalFish.slnx")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException("No SignalFish.slnx above the test binaries.");
        }

        private static int? Limit(JsonNode? value) => value is null ? null : (int?)(int)value;

        private void Read()
        {
            string? line;
            while ((line = _process.StandardOutput.ReadLine()) is not null)
            {
                if (line.Contains("\"ev\":\"ready\"", StringComparison.Ordinal))
                {
                    _ready.Set();
                    continue;
                }

                _lines.Enqueue(line);
            }
        }

        private void Apply(JsonObject message)
        {
            string kind = (string)message["ev"]!;
            switch (kind)
            {
                case "done":
                    Complete(message);
                    break;
                case "candidate":
                    if (Live(message, out BrowserRtcSession? candidateSession))
                    {
                        JsonObject init = message["init"]!.AsObject();
                        candidateSession.Events.OnIceCandidate(
                            new IceCandidateInit(
                                (string?)init["candidate"] ?? string.Empty,
                                (string?)init["sdpMid"],
                                Limit(init["sdpMLineIndex"]),
                                (string?)init["usernameFragment"]
                            )
                        );
                    }

                    break;
                case "datachannel":
                    if (Live(message, out BrowserRtcSession? channelSession))
                    {
                        Announce(channelSession, message);
                    }

                    break;
                case "open":
                    if (LiveChannel(message, out BrowserRtcChannel? opened))
                    {
                        opened.IsOpen = true;
                        opened.Session.Events.OnChannelOpen(opened);
                    }

                    break;
                case "closed":
                    if (LiveChannel(message, out BrowserRtcChannel? closed))
                    {
                        closed.IsOpen = false;
                        _channels.Remove(closed.Id);
                        closed.Session.Events.OnChannelClosed(closed);
                    }

                    break;
                case "message":
                    if (LiveChannel(message, out BrowserRtcChannel? receiving))
                    {
                        JsonArray data = message["data"]!.AsArray();
                        byte[] bytes = new byte[data.Count];
                        for (int i = 0; i < bytes.Length; i++)
                        {
                            bytes[i] = (byte)data[i]!;
                        }

                        receiving.Session.Events.OnMessage(receiving, bytes);
                    }

                    break;
                case "state":
                    string state = (string)message["state"]!;
                    if (
                        (state == "failed" || state == "closed")
                        && Live(message, out BrowserRtcSession? failed)
                    )
                    {
                        failed.Events.OnFailed();
                    }

                    break;
                case "error":
                    _errors.Add((string?)message["message"] ?? "error");
                    break;
                default:
                    break;
            }
        }

        private void Complete(JsonObject message)
        {
            int request = (int)message["req"]!;
            if (!_operations.Remove(request, out BrowserRtcOperation? operation))
            {
                return;
            }

            operation.ErrorMessage = (string?)message["error"];
            operation.Sdp = (string?)message["sdp"] ?? string.Empty;
            operation.IsDone = true;
            if (operation.SetsRemote && operation.ErrorMessage is null)
            {
                operation.Session.RemoteDescriptionSet = true;
            }
        }

        private void Announce(BrowserRtcSession session, JsonObject message)
        {
            BrowserRtcChannel channel = new BrowserRtcChannel(
                this,
                session,
                (string)message["channel"]!,
                (string)message["label"]!,
                (bool)message["ordered"]!,
                Limit(message["maxRetransmits"]),
                Limit(message["maxPacketLifeTime"])
            );
            _channels[channel.Id] = channel;
            session.Track(channel);
            session.Events.OnDataChannel(channel);

            // A channel the remote side announced can already be open; then no open event follows.
            if ((string?)message["readyState"] == "open")
            {
                channel.IsOpen = true;
                session.Events.OnChannelOpen(channel);
            }
        }

        private bool Live(JsonObject message, [NotNullWhen(true)] out BrowserRtcSession? session)
        {
            if (
                _sessions.TryGetValue((string)message["session"]!, out session) && !session.Disposed
            )
            {
                return true;
            }

            session = null;
            return false;
        }

        private bool LiveChannel(
            JsonObject message,
            [NotNullWhen(true)] out BrowserRtcChannel? channel
        )
        {
            if (
                _channels.TryGetValue((string)message["channel"]!, out channel)
                && !channel.Session.Disposed
            )
            {
                return true;
            }

            channel = null;
            return false;
        }
    }

    /// <summary>One player's sessions on the shared page.</summary>
    internal sealed class BrowserRtcFactory : IRtcSessionFactory
    {
        /// <summary>Gets the sessions this factory created, in order.</summary>
        internal IReadOnlyList<BrowserRtcSession> Sessions => _sessions;

        private readonly BrowserRtcHost _host;
        private readonly string _policy;
        private readonly List<BrowserRtcSession> _sessions = new List<BrowserRtcSession>();

        internal BrowserRtcFactory(BrowserRtcHost host, string policy)
        {
            _host = host;
            _policy = policy;
        }

        public IRtcSession Create(IReadOnlyList<IceServerInfo> iceServers, IRtcSessionEvents events)
        {
            BrowserRtcSession session = (BrowserRtcSession)
                _host.Create(iceServers, events, _policy);
            _sessions.Add(session);
            return session;
        }
    }

    /// <summary>One <c>RTCPeerConnection</c> of the page behind the <see cref="IRtcSession"/> port.</summary>
    internal sealed class BrowserRtcSession : IRtcSession
    {
        internal string Id { get; }

        internal IRtcSessionEvents Events { get; }

        internal bool Disposed { get; private set; }

        internal bool RemoteDescriptionSet { get; set; }

        internal IReadOnlyList<BrowserRtcChannel> Channels => _channels;

        private readonly BrowserRtcHost _host;
        private readonly List<BrowserRtcChannel> _channels = new List<BrowserRtcChannel>();

        internal BrowserRtcSession(BrowserRtcHost host, string id, IRtcSessionEvents events)
        {
            _host = host;
            Id = id;
            Events = events;
        }

        public IRtcDescriptionOperation CreateOffer() =>
            _host.Request("createOffer", this, new JsonObject(), false);

        public IRtcDescriptionOperation CreateAnswer() =>
            _host.Request("createAnswer", this, new JsonObject(), false);

        public IRtcOperation SetLocalDescription(RtcDescriptionKind kind, string sdp) =>
            _host.Request("setLocal", this, Describe(kind, sdp), false);

        public IRtcOperation SetRemoteDescription(RtcDescriptionKind kind, string sdp) =>
            _host.Request("setRemote", this, Describe(kind, sdp), true);

        public bool AddIceCandidate(in IceCandidateInit candidate)
        {
            // libwebrtc refuses a candidate before the remote description, as com.unity.webrtc reports.
            if (Disposed || !RemoteDescriptionSet)
            {
                return false;
            }

            JsonObject init = new JsonObject
            {
                ["candidate"] = candidate.Candidate,
                ["sdpMid"] = candidate.SdpMid,
                ["sdpMLineIndex"] =
                    candidate.SdpMid is null && candidate.SdpMLineIndex is null
                        ? 0
                        : candidate.SdpMLineIndex,
            };
            if (candidate.UsernameFragment is not null)
            {
                init["usernameFragment"] = candidate.UsernameFragment;
            }

            _host.Send(
                new JsonObject
                {
                    ["op"] = "addCandidate",
                    ["session"] = Id,
                    ["init"] = init,
                }
            );
            return true;
        }

        public IRtcDataChannel CreateDataChannel(string label, bool ordered, int? maxRetransmits)
        {
            BrowserRtcChannel channel = _host.CreateChannel(this, label, ordered, maxRetransmits);
            Track(channel);
            return channel;
        }

        public void Close()
        {
            if (!Disposed)
            {
                _host.Send(new JsonObject { ["op"] = "close", ["session"] = Id });
            }
        }

        public void Dispose()
        {
            if (Disposed)
            {
                return;
            }

            Close();
            Disposed = true;
            _channels.Clear();
        }

        internal void Track(BrowserRtcChannel channel) => _channels.Add(channel);

        private static JsonObject Describe(RtcDescriptionKind kind, string sdp) =>
            new JsonObject
            {
                ["type"] = kind == RtcDescriptionKind.Answer ? "answer" : "offer",
                ["sdp"] = sdp,
            };
    }

    /// <summary>One <c>RTCDataChannel</c> of the page behind the <see cref="IRtcDataChannel"/> port.</summary>
    internal sealed class BrowserRtcChannel : IRtcDataChannel
    {
        public string Label { get; }

        public bool Ordered { get; }

        public int? MaxRetransmits { get; }

        public int? MaxPacketLifeTime { get; }

        internal string Id { get; }

        internal BrowserRtcSession Session { get; }

        internal bool IsOpen { get; set; }

        private readonly BrowserRtcHost _host;

        internal BrowserRtcChannel(
            BrowserRtcHost host,
            BrowserRtcSession session,
            string id,
            string label,
            bool ordered,
            int? maxRetransmits,
            int? maxPacketLifeTime
        )
        {
            _host = host;
            Session = session;
            Id = id;
            Label = label;
            Ordered = ordered;
            MaxRetransmits = maxRetransmits;
            MaxPacketLifeTime = maxPacketLifeTime;
        }

        public bool Send(ReadOnlyMemory<byte> data)
        {
            if (!IsOpen || Session.Disposed)
            {
                return false;
            }

            JsonArray bytes = new JsonArray();
            foreach (byte value in data.Span)
            {
                bytes.Add(value);
            }

            _host.Send(
                new JsonObject
                {
                    ["op"] = "send",
                    ["channel"] = Id,
                    ["data"] = bytes,
                }
            );
            return true;
        }

        public void Close()
        {
            // As in libwebrtc, a closing channel takes no more sends.
            IsOpen = false;
            _host.Send(new JsonObject { ["op"] = "closeChannel", ["channel"] = Id });
        }
    }

    /// <summary>One asynchronous page step behind the operation ports.</summary>
    internal sealed class BrowserRtcOperation : IRtcDescriptionOperation
    {
        public bool IsDone { get; set; }

        public string? ErrorMessage { get; set; }

        public string Sdp { get; set; } = string.Empty;

        internal BrowserRtcSession Session { get; }

        internal bool SetsRemote { get; }

        internal BrowserRtcOperation(BrowserRtcSession session, bool setsRemote)
        {
            Session = session;
            SetsRemote = setsRemote;
        }
    }
}
