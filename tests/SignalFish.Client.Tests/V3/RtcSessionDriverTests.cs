namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Collections.Generic;
    using NUnit.Framework;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;

    /// <summary>
    /// The W3C-style session driver over scripted ports: the offer and
    /// answer steps, candidates held until each description is set, both
    /// channels and their close and reopen, the offerer's channel winning
    /// a simultaneous open, the connect timeout, failures, and two drivers
    /// connected back to back.
    /// </summary>
    [TestFixture]
    public sealed class RtcSessionDriverTests
    {
        private const string Generation = "00000000-0000-0000-0000-000000000001";
        private const string OtherGeneration = "00000000-0000-0000-0000-000000000002";

        private static readonly Guid A = new Guid("0000000a-0000-0000-0000-000000000000");
        private static readonly Guid B = new Guid("0000000b-0000-0000-0000-000000000000");
        private static readonly IceCandidateInit FirstCandidate = new IceCandidateInit(
            "candidate:1 1 udp 2122260223 192.0.2.1 50000 typ host",
            "0",
            0,
            null
        );
        private static readonly IceCandidateInit SecondCandidate = new IceCandidateInit(
            "candidate:2 1 udp 1686052607 198.51.100.7 50001 typ srflx",
            "0",
            0,
            null
        );

        [Test]
        public void TheOffererCreatesBothChannelsAndSendsTheOfferAfterItsLocalDescription()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(false);

            driver.Connect(B, Generation, true);
            FakeRtcSession session = factory.Last;

            Assert.That(
                session.Calls,
                Is.EqualTo(
                    Expected(
                        "CreateDataChannel(reliable, True, null)",
                        "CreateDataChannel(unreliable, False, 0)",
                        "CreateOffer"
                    )
                )
            );
            Assert.That(driver.TryPoll(out WebRtcDriverEvent _), Is.False);
            session.LastOperation.IsDone = true;
            Assert.That(driver.TryPoll(out WebRtcDriverEvent _), Is.False);
            Assert.That(
                session.Calls[session.Calls.Count - 1],
                Is.EqualTo("SetLocal(Offer, offer-sdp)")
            );
            session.LastOperation.IsDone = true;

            Assert.That(driver.TryPoll(out WebRtcDriverEvent offer), Is.True);
            Assert.That(offer.Kind, Is.EqualTo(WebRtcDriverEventKind.Signal));
            Assert.That(offer.Peer, Is.EqualTo(B));
            Assert.That(offer.Generation, Is.EqualTo(Generation));
            Assert.That(offer.Signal, Is.EqualTo(PeerSignal.Offer("offer-sdp")));
        }

        [Test]
        public void TheAnswererSetsTheOfferThenSendsItsAnswer()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);

            driver.Connect(B, Generation, false);
            Assert.That(factory.Last.Calls, Is.Empty);
            Assert.That(driver.TryPoll(out WebRtcDriverEvent _), Is.False);
            driver.OnSignal(B, Generation, PeerSignal.Offer("remote-offer"));

            Assert.That(Drain(driver), Is.EqualTo(Expected("Answer(answer-sdp)")));
            Assert.That(
                factory.Last.Calls,
                Is.EqualTo(
                    Expected(
                        "SetRemote(Offer, remote-offer)",
                        "CreateAnswer",
                        "SetLocal(Answer, answer-sdp)"
                    )
                )
            );
        }

        [Test]
        public void LocalCandidatesWaitForTheDescriptionSignal()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            driver.Connect(B, Generation, true);

            factory.Last.Events.OnIceCandidate(FirstCandidate);
            factory.Last.Events.OnIceCandidate(new IceCandidateInit(string.Empty, "0", 0, null));

            Assert.That(
                Drain(driver),
                Is.EqualTo(
                    Expected("Offer(offer-sdp)", "IceCandidate(" + FirstCandidate.ToJson() + ")")
                )
            );
            factory.Last.Events.OnIceCandidate(SecondCandidate);
            Assert.That(
                Drain(driver),
                Is.EqualTo(Expected("IceCandidate(" + SecondCandidate.ToJson() + ")"))
            );
        }

        [Test]
        public void RemoteCandidatesWaitForTheRemoteDescription()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(false);
            driver.Connect(B, Generation, false);
            FakeRtcSession session = factory.Last;

            driver.OnSignal(B, Generation, PeerSignal.IceCandidate(FirstCandidate.ToJson()));
            driver.OnSignal(B, Generation, PeerSignal.IceCandidate("{\"candidate\": \"\"}"));
            driver.OnSignal(B, Generation, PeerSignal.IceCandidate("not json"));
            driver.OnSignal(B, Generation, PeerSignal.Offer("remote-offer"));
            Assert.That(session.Candidates, Is.Empty);
            session.LastOperation.IsDone = true;
            driver.TryPoll(out WebRtcDriverEvent _);

            Assert.That(session.Candidates, Is.EqualTo(Expected(FirstCandidate)));
            driver.OnSignal(B, Generation, PeerSignal.IceCandidate(SecondCandidate.ToJson()));
            Assert.That(session.Candidates, Is.EqualTo(Expected(FirstCandidate, SecondCandidate)));
        }

        [Test]
        public void APeerConnectsWhenBothChannelsFirstOpen()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = Negotiate(driver, factory, true);

            session.Channel(RtcSessionDriver.ReliableLabel).Open();
            Assert.That(Drain(driver), Is.Empty);
            session.Channel(RtcSessionDriver.UnreliableLabel).Open();

            Assert.That(Drain(driver), Is.EqualTo(Expected("Connected")));
            Assert.That(driver.IsOpen(B, WebRtcChannel.Reliable), Is.True);
            Assert.That(factory.Sessions.Count, Is.EqualTo(1));
        }

        [Test]
        public void TheAnswererUsesTheChannelsTheOffererAnnounced()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = Negotiate(driver, factory, false);

            FakeRtcChannel reliable = session.Announce(RtcSessionDriver.ReliableLabel);
            FakeRtcChannel unreliable = session.Announce(RtcSessionDriver.UnreliableLabel);
            reliable.Open();
            unreliable.Open();

            Assert.That(Drain(driver), Is.EqualTo(Expected("Connected")));
            Assert.That(driver.Send(B, new byte[] { 1 }), Is.True);
            Assert.That(driver.Send(B, WebRtcChannel.Unreliable, new byte[] { 2 }), Is.True);
            Assert.That(reliable.Sent, Is.EqualTo(new List<byte[]> { new byte[] { 1 } }));
            Assert.That(unreliable.Sent, Is.EqualTo(new List<byte[]> { new byte[] { 2 } }));
        }

        [Test]
        public void SendRefusesAChannelThatIsNotOpen()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = Negotiate(driver, factory, true);
            session.Channel(RtcSessionDriver.ReliableLabel).Open();

            Assert.That(driver.Send(B, WebRtcChannel.Unreliable, new byte[] { 1 }), Is.False);
            Assert.That(driver.Send(A, new byte[] { 1 }), Is.False);
            Assert.That(driver.Send(B, default, new byte[] { 1 }), Is.False);
            Assert.That(session.Channel(RtcSessionDriver.UnreliableLabel).Sent, Is.Empty);
            Assert.That(factory.Sessions.Count, Is.EqualTo(1));
        }

        [Test]
        public void TheReliableChannelClosingReportsDownAndItsReopeningReportsUp()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, true);

            session.Channel(RtcSessionDriver.UnreliableLabel).RemoteClose();
            Assert.That(
                Drain(driver),
                Is.Empty,
                "the unreliable channel does not carry the connection"
            );
            session.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();
            Assert.That(Drain(driver), Is.EqualTo(Expected("Disconnected")));
            Assert.That(driver.Send(B, new byte[] { 1 }), Is.False);

            Assert.That(driver.OpenChannel(B, WebRtcChannel.Reliable), Is.True);
            Assert.That(
                driver.OpenChannel(B, WebRtcChannel.Reliable),
                Is.False,
                "the new channel is there"
            );
            session.Channel(RtcSessionDriver.ReliableLabel).Open();

            Assert.That(
                Drain(driver),
                Is.EqualTo(Expected("Connected")),
                "after a reopen the reliable channel is enough"
            );
            Assert.That(driver.IsOpen(B, WebRtcChannel.Unreliable), Is.False);
        }

        [Test]
        public void SendWaitsUntilTheDownEdgeIsPolled()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, false);

            // The remote side closes and reopens the reliable channel before the game polls.
            session.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();
            session.Announce(RtcSessionDriver.ReliableLabel).Open();

            Assert.That(driver.IsOpen(B, WebRtcChannel.Reliable), Is.True);
            Assert.That(
                driver.Send(B, new byte[] { 1 }),
                Is.False,
                "the down edge is still queued"
            );
            Assert.That(driver.TryPoll(out WebRtcDriverEvent down), Is.True);
            Assert.That(down.Kind, Is.EqualTo(WebRtcDriverEventKind.Disconnected));
            Assert.That(driver.Send(B, new byte[] { 2 }), Is.True);
            Assert.That(Drain(driver), Is.EqualTo(Expected("Connected")));
            Assert.That(
                session.Channel(RtcSessionDriver.ReliableLabel).Sent,
                Is.EqualTo(new List<byte[]> { new byte[] { 2 } })
            );
        }

        [TestCase(false, null, null)]
        [TestCase(true, 0, null)]
        [TestCase(true, null, 500)]
        public void ARemoteReliableChannelThatCanLoseMessagesIsRefused(
            bool ordered,
            int? maxRetransmits,
            int? maxPacketLifeTime
        )
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = Negotiate(driver, factory, false);

            FakeRtcChannel lossy = session.Announce(
                RtcSessionDriver.ReliableLabel,
                ordered,
                maxRetransmits,
                maxPacketLifeTime
            );
            session.Announce(RtcSessionDriver.UnreliableLabel, false, 0).Open();
            lossy.Open();
            lossy.Receive(1);

            Assert.That(lossy.Closed, Is.True);
            Assert.That(Drain(driver), Is.Empty, "no up edge and no data from the refused channel");
            Assert.That(driver.IsOpen(B, WebRtcChannel.Reliable), Is.False);

            session.Announce(RtcSessionDriver.ReliableLabel).Open();
            Assert.That(
                Drain(driver),
                Is.EqualTo(Expected("Connected")),
                "an ordered, reliable channel counts"
            );
        }

        [Test]
        public void CloseChannelReportsTheDownEdgeOnce()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, true);
            FakeRtcChannel reliable = session.Channel(RtcSessionDriver.ReliableLabel);

            Assert.That(driver.CloseChannel(B, WebRtcChannel.Reliable), Is.True);
            session.Events.OnChannelClosed(reliable);

            Assert.That(reliable.Closed, Is.True);
            Assert.That(Drain(driver), Is.EqualTo(Expected("Disconnected")));
            Assert.That(driver.CloseChannel(B, WebRtcChannel.Reliable), Is.False);
        }

        [Test]
        public void AChannelCannotOpenAgainBeforeThePeerFirstConnects()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = Negotiate(driver, factory, true);
            session.Channel(RtcSessionDriver.UnreliableLabel).RemoteClose();

            Assert.That(driver.OpenChannel(B, WebRtcChannel.Unreliable), Is.False);
            Assert.That(driver.OpenChannel(A, WebRtcChannel.Unreliable), Is.False);
        }

        [Test]
        public void TheOffererKeepsItsChannelWhenBothSidesReopenAtOnce()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, true);
            session.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();
            Drain(driver);
            driver.OpenChannel(B, WebRtcChannel.Reliable);
            FakeRtcChannel own = session.Channel(RtcSessionDriver.ReliableLabel);

            FakeRtcChannel theirs = session.Announce(RtcSessionDriver.ReliableLabel);
            Assert.That(theirs.Closed, Is.True, "the answerer's channel loses");
            theirs.Receive(7);
            session.Events.OnChannelClosed(theirs);
            own.Open();

            Assert.That(Drain(driver), Is.EqualTo(Expected("Data(7)", "Connected")));
            Assert.That(own.Closed, Is.False);
            Assert.That(driver.Send(B, new byte[] { 1 }), Is.True);
            Assert.That(own.Sent.Count, Is.EqualTo(1));
        }

        [Test]
        public void TheAnswererTakesTheOfferersChannelWhenBothSidesReopenAtOnce()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, false);
            session.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();
            Drain(driver);
            driver.OpenChannel(B, WebRtcChannel.Reliable);
            FakeRtcChannel own = session.Channel(RtcSessionDriver.ReliableLabel);

            FakeRtcChannel theirs = session.Announce(RtcSessionDriver.ReliableLabel);
            Assert.That(own.Closed, Is.True, "the answerer's own channel loses");
            session.Events.OnChannelClosed(own);
            theirs.Open();

            Assert.That(Drain(driver), Is.EqualTo(Expected("Connected")));
            Assert.That(driver.Send(B, new byte[] { 1 }), Is.True);
            Assert.That(theirs.Sent.Count, Is.EqualTo(1));
        }

        [Test]
        public void TheOffererKeepsItsReopenedChannelWhenItOpensBeforeTheirs()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, true);
            session.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();
            Drain(driver);
            driver.OpenChannel(B, WebRtcChannel.Reliable);
            FakeRtcChannel own = session.Channel(RtcSessionDriver.ReliableLabel);
            own.Open();
            Assert.That(Drain(driver), Is.EqualTo(Expected("Connected")));

            FakeRtcChannel theirs = session.Announce(RtcSessionDriver.ReliableLabel);

            Assert.That(theirs.Closed, Is.True, "the answerer's channel loses");
            Assert.That(own.Closed, Is.False);
            Assert.That(driver.Send(B, new byte[] { 1 }), Is.True);
            Assert.That(own.Sent.Count, Is.EqualTo(1));
        }

        [Test]
        public void TheAnswererTakesTheOfferersChannelWhenItsReopenedChannelOpensFirst()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, false);
            session.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();
            Drain(driver);
            driver.OpenChannel(B, WebRtcChannel.Reliable);
            FakeRtcChannel own = session.Channel(RtcSessionDriver.ReliableLabel);
            own.Open();
            Assert.That(Drain(driver), Is.EqualTo(Expected("Connected")));

            FakeRtcChannel theirs = session.Announce(RtcSessionDriver.ReliableLabel);
            Assert.That(own.Closed, Is.True, "the answerer's own channel loses");
            session.Events.OnChannelClosed(own);
            theirs.Open();

            Assert.That(Drain(driver), Is.Empty, "the peer stays connected");
            Assert.That(driver.Send(B, new byte[] { 1 }), Is.True);
            Assert.That(theirs.Sent.Count, Is.EqualTo(1));
        }

        [Test]
        public void ARemoteReopenReplacesTheOfferersChannelWhoseCloseIsLate()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, true);
            FakeRtcChannel old = session.Channel(RtcSessionDriver.ReliableLabel);

            FakeRtcChannel replacement = session.Announce(RtcSessionDriver.ReliableLabel);
            Assert.That(replacement.Closed, Is.False, "the remote side closed the old channel");
            old.Receive(5);
            session.Events.OnChannelClosed(old);
            replacement.Open();

            Assert.That(Drain(driver), Is.EqualTo(Expected("Data(5)")));
            Assert.That(driver.Send(B, new byte[] { 1 }), Is.True);
            Assert.That(replacement.Sent.Count, Is.EqualTo(1));
        }

        [Test]
        public void AReopenedChannelTheRemoteSideUsedIsReplacedByItsNextReopen()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, true);
            session.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();
            Drain(driver);
            driver.OpenChannel(B, WebRtcChannel.Reliable);
            FakeRtcChannel own = session.Channel(RtcSessionDriver.ReliableLabel);
            own.Open();
            own.Receive(1);
            Assert.That(Drain(driver), Is.EqualTo(Expected("Connected", "Data(1)")));

            FakeRtcChannel replacement = session.Announce(RtcSessionDriver.ReliableLabel);
            Assert.That(replacement.Closed, Is.False, "the remote side used the reopened channel");
            session.Events.OnChannelClosed(own);
            replacement.Open();

            Assert.That(driver.Send(B, new byte[] { 2 }), Is.True);
            Assert.That(replacement.Sent.Count, Is.EqualTo(1));
        }

        [Test]
        public void ANewRemoteChannelReplacesOneWhoseCloseIsLate()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, false);
            FakeRtcChannel old = session.Channel(RtcSessionDriver.UnreliableLabel);

            FakeRtcChannel replacement = session.Announce(RtcSessionDriver.UnreliableLabel);
            old.Receive(5);
            session.Events.OnChannelClosed(old);
            old.Receive(6);
            replacement.Open();

            Assert.That(
                Drain(driver),
                Is.EqualTo(Expected("Data(5)")),
                "late data counts until the close"
            );
            Assert.That(driver.Send(B, WebRtcChannel.Unreliable, new byte[] { 1 }), Is.True);
            Assert.That(replacement.Sent.Count, Is.EqualTo(1));
        }

        [Test]
        public void EachPollAdvancesHandshakesWhileAnotherPeersDataIsQueued()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcChannel busy = ConnectedPeer(driver, factory, true)
                .Channel(RtcSessionDriver.ReliableLabel);
            busy.Receive(0);
            driver.Connect(A, Generation, true);

            // The game takes one event a frame while B keeps sending, so the queue is never empty.
            List<string> taken = new List<string>();
            for (byte frame = 1; frame <= 4; frame++)
            {
                busy.Receive(frame);
                Assert.That(driver.TryPoll(out WebRtcDriverEvent driverEvent), Is.True);
                taken.Add(Describe(driverEvent));
            }

            Assert.That(taken, Does.Contain("Offer(offer-sdp)"));
        }

        [Test]
        public void AnOfferHeldDuringGlareIsAnsweredAfterAFlipToAnswerer()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            driver.Connect(B, Generation, true);
            Assert.That(Drain(driver), Is.EqualTo(Expected("Offer(offer-sdp)")));

            // B got its offerer assignment first and sent its own offer.
            driver.OnSignal(B, Generation, PeerSignal.Offer("flipped-offer"));
            Assert.That(Drain(driver), Is.Empty);
            driver.Connect(B, Generation, false);

            Assert.That(Drain(driver), Is.EqualTo(Expected("Answer(answer-sdp)")));
            Assert.That(factory.Last.Calls[0], Is.EqualTo("SetRemote(Offer, flipped-offer)"));
        }

        [Test]
        public void AHeldOfferIsDroppedByAnAnswerOrAnotherGeneration()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            driver.Connect(B, Generation, true);
            Drain(driver);
            driver.OnSignal(B, Generation, PeerSignal.Offer("stale-offer"));
            driver.OnSignal(B, Generation, PeerSignal.Answer("remote-answer"));
            Drain(driver);
            driver.Connect(B, Generation, false);
            Assert.That(factory.Last.Calls, Is.Empty, "the answer made the held offer obsolete");

            driver.Connect(A, Generation, true);
            driver.OnSignal(A, Generation, PeerSignal.Offer("old-generation-offer"));
            driver.Connect(A, OtherGeneration, false);
            Assert.That(factory.Last.Calls, Is.Empty, "a new generation waits for its own offer");
            Assert.That(Drain(driver), Is.Empty, "nothing answers either held offer");
        }

        [Test]
        public void ANewOfferKeepsADownEdgeThatIsStillQueued()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            ConnectedPeer(driver, factory, false);
            factory.Last.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();

            driver.OnSignal(B, Generation, PeerSignal.Offer("second-offer"));

            Assert.That(Drain(driver), Is.EqualTo(Expected("Disconnected", "Answer(answer-sdp)")));
        }

        [Test]
        public void APeerThatDoesNotConnectInTimeIsReportedDisconnected()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock clock) = Build(true);
            driver.Connect(B, Generation, true);
            Drain(driver);

            clock.Now = RtcSessionDriver.DefaultConnectTimeout - TimeSpan.FromMilliseconds(1);
            Assert.That(Drain(driver), Is.Empty);
            clock.Now = RtcSessionDriver.DefaultConnectTimeout;

            Assert.That(Drain(driver), Is.EqualTo(Expected("Disconnected")));
            Assert.That(factory.Last.Closed, Is.True);
            Assert.That(factory.Last.Disposed, Is.True);
        }

        [Test]
        public void AConnectedPeerHasNoDeadline()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock clock) = Build(true);
            ConnectedPeer(driver, factory, true);

            clock.Now = TimeSpan.FromMinutes(5);

            Assert.That(Drain(driver), Is.Empty);
            Assert.That(factory.Last.Closed, Is.False);
        }

        [Test]
        public void AFailedStepReportsThePeerDisconnected()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(false);
            driver.Connect(B, Generation, true);
            factory.Last.LastOperation.ErrorMessage = "no offer";
            factory.Last.LastOperation.IsDone = true;

            Assert.That(Drain(driver), Is.EqualTo(Expected("Disconnected")));
            Assert.That(factory.Last.Closed, Is.True);
        }

        [Test]
        public void AFailedConnectionReportsOneDownEdge()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            ConnectedPeer(driver, factory, true);
            factory.Last.Events.OnFailed();
            factory.Last.Events.OnFailed();
            Assert.That(Drain(driver), Is.EqualTo(Expected("Disconnected")));

            FakeRtcSession second = ConnectedPeer(driver, factory, true);
            second.Channel(RtcSessionDriver.ReliableLabel).RemoteClose();
            second.Events.OnFailed();
            Assert.That(
                Drain(driver),
                Is.EqualTo(Expected("Disconnected")),
                "the reliable close already reported it"
            );
        }

        [Test]
        public void DisconnectDropsQueuedOutputAndLateCallbacks()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = ConnectedPeer(driver, factory, true);
            session.Channel(RtcSessionDriver.ReliableLabel).Receive(1);

            driver.Disconnect(B);
            session.Channel(RtcSessionDriver.ReliableLabel).Receive(2);
            session.Events.OnIceCandidate(FirstCandidate);
            session.Events.OnFailed();

            Assert.That(Drain(driver), Is.Empty);
            Assert.That(session.Closed, Is.True);
            Assert.That(driver.IsOpen(B, WebRtcChannel.Reliable), Is.False);
            Assert.That(factory.Sessions.Count, Is.EqualTo(1));
        }

        [Test]
        public void DisconnectDropsTheDownEdgeOfAFailedConnection()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            ConnectedPeer(driver, factory, true);
            factory.Last.Events.OnFailed();

            driver.Disconnect(B);
            Assert.That(Drain(driver), Is.Empty);

            ConnectedPeer(driver, factory, true);
            factory.Last.Events.OnFailed();
            driver.Connect(B, Generation, false);
            Assert.That(Drain(driver), Is.Empty, "a new handshake drops the old down edge too");
        }

        [Test]
        public void ConnectingAgainRestartsTheConnectionWithoutAnEvent()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            ConnectedPeer(driver, factory, true);
            factory.Last.Channel(RtcSessionDriver.ReliableLabel).Receive(1);

            driver.Connect(B, OtherGeneration, false);

            Assert.That(factory.Sessions[0].Closed, Is.True);
            Assert.That(Drain(driver), Is.Empty);
            driver.OnSignal(B, OtherGeneration, PeerSignal.Offer("remote-offer"));
            Assert.That(Drain(driver), Is.EqualTo(Expected("Answer(answer-sdp)")));
        }

        [Test]
        public void SignalsForAnotherGenerationOrPeerAreIgnored()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            driver.Connect(B, Generation, false);

            driver.OnSignal(B, OtherGeneration, PeerSignal.Offer("stale"));
            driver.OnSignal(A, Generation, PeerSignal.Offer("unknown"));
            driver.OnSignal(B, Generation, default);

            Assert.That(factory.Last.Calls, Is.Empty);
            Assert.That(Drain(driver), Is.Empty);
        }

        [Test]
        public void TheOffererIgnoresAnOfferAndTheAnswererAnAnswer()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            driver.Connect(A, Generation, true);
            driver.Connect(B, Generation, false);
            Drain(driver);

            driver.OnSignal(A, Generation, PeerSignal.Offer("glare"));
            driver.OnSignal(B, Generation, PeerSignal.Answer("stray"));

            Assert.That(factory.Sessions[0].Calls.Count, Is.EqualTo(4));
            Assert.That(factory.Sessions[1].Calls, Is.Empty);
            Assert.That(Drain(driver), Is.Empty);
        }

        [Test]
        public void ANewOfferAfterNegotiationReportsTheDownEdgeThenAnswersOnANewConnection()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            ConnectedPeer(driver, factory, false);

            factory.Last.Channel(RtcSessionDriver.ReliableLabel).Receive(1);
            factory.Last.Events.OnIceCandidate(FirstCandidate);

            driver.OnSignal(B, Generation, PeerSignal.Offer("second-offer"));

            Assert.That(
                Drain(driver),
                Is.EqualTo(Expected("Disconnected", "Answer(answer-sdp)")),
                "the old connection's queued data and candidates are dropped"
            );
            Assert.That(factory.Sessions.Count, Is.EqualTo(2));
            Assert.That(factory.Sessions[0].Closed, Is.True);
            Assert.That(factory.Sessions[1].Calls[0], Is.EqualTo("SetRemote(Offer, second-offer)"));
        }

        [Test]
        public void EachNewConnectionUsesTheCurrentIceServers()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            IceServerInfo stun = new IceServerInfo(Expected("stun:stun.example.org"), null, null);
            List<IceServerInfo> servers = new List<IceServerInfo> { stun, stun };

            driver.SetIceServers(servers);
            servers.Clear();
            driver.Connect(A, Generation, false);
            driver.SetIceServers(Array.Empty<IceServerInfo>());
            driver.Connect(B, Generation, false);

            Assert.That(factory.Sessions[0].IceServerCount, Is.EqualTo(2));
            Assert.That(factory.Sessions[1].IceServerCount, Is.EqualTo(0));
            Assert.That(() => driver.SetIceServers(null!), Throws.ArgumentNullException);
        }

        [Test]
        public void ChannelsWithOtherLabelsAreIgnored()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            FakeRtcSession session = Negotiate(driver, factory, false);

            FakeRtcChannel chat = session.Announce("chat");
            chat.Open();
            chat.Receive(1);
            session.Events.OnChannelClosed(chat);

            Assert.That(Drain(driver), Is.Empty);
        }

        [Test]
        public void DisposeClosesEveryConnectionAndTheDriverGoesInert()
        {
            (RtcSessionDriver driver, FakeRtcFactory factory, FakeClock _) = Build(true);
            ConnectedPeer(driver, factory, true);
            factory.Last.Channel(RtcSessionDriver.ReliableLabel).Receive(1);

            driver.Dispose();
            driver.Dispose();
            driver.Connect(A, Generation, true);

            Assert.That(factory.Sessions.Count, Is.EqualTo(1));
            Assert.That(factory.Last.Closed, Is.True);
            Assert.That(Drain(driver), Is.Empty);
            Assert.That(driver.Send(B, new byte[] { 1 }), Is.False);
            Assert.That(driver.IsOpen(B, WebRtcChannel.Reliable), Is.False);
        }

        [Test]
        public void TheConstructorRefusesBadArguments()
        {
            Assert.That(() => new RtcSessionDriver(null!), Throws.ArgumentNullException);
            Assert.That(
                () => new RtcSessionDriver(new FakeRtcFactory(), TimeSpan.Zero, null),
                Throws.InstanceOf<ArgumentOutOfRangeException>()
            );
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TwoDriversConnectAndCarryBothChannelsBothWays(bool aOffers)
        {
            FakeClock clock = new FakeClock();
            FakeRtcFactory aFactory = new FakeRtcFactory();
            FakeRtcFactory bFactory = new FakeRtcFactory();
            using RtcSessionDriver a = new RtcSessionDriver(
                aFactory,
                TimeSpan.FromSeconds(10),
                clock.Read
            );
            using RtcSessionDriver b = new RtcSessionDriver(
                bFactory,
                TimeSpan.FromSeconds(10),
                clock.Read
            );
            a.Connect(B, Generation, aOffers);
            b.Connect(A, Generation, !aOffers);
            aFactory.Last.Events.OnIceCandidate(FirstCandidate);
            bFactory.Last.Events.OnIceCandidate(SecondCandidate);
            List<string> aEvents = new List<string>();
            List<string> bEvents = new List<string>();

            Relay(a, b, aEvents, bEvents);
            Link(aOffers ? aFactory.Last : bFactory.Last, aOffers ? bFactory.Last : aFactory.Last);
            Relay(a, b, aEvents, bEvents);
            a.Send(B, new byte[] { 1 });
            a.Send(B, WebRtcChannel.Unreliable, new byte[] { 2 });
            b.Send(A, new byte[] { 3 });
            Relay(a, b, aEvents, bEvents);

            Assert.That(bFactory.Last.Candidates, Is.EqualTo(Expected(FirstCandidate)));
            Assert.That(aFactory.Last.Candidates, Is.EqualTo(Expected(SecondCandidate)));
            Assert.That(aEvents, Is.EqualTo(Expected("Connected", "Data(3)")));
            Assert.That(bEvents, Is.EqualTo(Expected("Connected", "Data(1)", "Data(2)")));
        }

        private static T[] Expected<T>(params T[] items)
        {
            return items;
        }

        private static (RtcSessionDriver Driver, FakeRtcFactory Factory, FakeClock Clock) Build(
            bool autoComplete
        )
        {
            FakeClock clock = new FakeClock();
            FakeRtcFactory factory = new FakeRtcFactory { AutoComplete = autoComplete };
            RtcSessionDriver driver = new RtcSessionDriver(
                factory,
                RtcSessionDriver.DefaultConnectTimeout,
                clock.Read
            );
            return (driver, factory, clock);
        }

        // Runs the offer or answer steps with B and returns the session, with no channel open yet.
        private static FakeRtcSession Negotiate(
            RtcSessionDriver driver,
            FakeRtcFactory factory,
            bool initiate
        )
        {
            driver.Connect(B, Generation, initiate);
            if (initiate)
            {
                Assert.That(Drain(driver), Is.EqualTo(Expected("Offer(offer-sdp)")));
                driver.OnSignal(B, Generation, PeerSignal.Answer("remote-answer"));
                Assert.That(Drain(driver), Is.Empty);
            }
            else
            {
                driver.OnSignal(B, Generation, PeerSignal.Offer("remote-offer"));
                Assert.That(Drain(driver), Is.EqualTo(Expected("Answer(answer-sdp)")));
            }

            return factory.Last;
        }

        private static FakeRtcSession ConnectedPeer(
            RtcSessionDriver driver,
            FakeRtcFactory factory,
            bool initiate
        )
        {
            FakeRtcSession session = Negotiate(driver, factory, initiate);
            if (!initiate)
            {
                session.Announce(RtcSessionDriver.ReliableLabel);
                session.Announce(RtcSessionDriver.UnreliableLabel);
            }

            session.Channel(RtcSessionDriver.ReliableLabel).Open();
            session.Channel(RtcSessionDriver.UnreliableLabel).Open();
            Assert.That(Drain(driver), Is.EqualTo(Expected("Connected")));
            return session;
        }

        private static List<string> Drain(RtcSessionDriver driver)
        {
            List<string> events = new List<string>();
            while (driver.TryPoll(out WebRtcDriverEvent driverEvent))
            {
                events.Add(Describe(driverEvent));
            }

            return events;
        }

        private static string Describe(in WebRtcDriverEvent driverEvent) =>
            driverEvent.Kind switch
            {
                WebRtcDriverEventKind.Signal => driverEvent.Signal.Kind
                    + "("
                    + driverEvent.Signal.Value
                    + ")",
                WebRtcDriverEventKind.Data => "Data("
                    + string.Join(",", driverEvent.Data.ToArray())
                    + ")",
                _ => driverEvent.Kind.ToString(),
            };

        // Moves signals between two drivers until both are quiet, and records their other events.
        private static void Relay(
            RtcSessionDriver a,
            RtcSessionDriver b,
            List<string> aEvents,
            List<string> bEvents
        )
        {
            bool moved = true;
            while (moved)
            {
                moved = false;
                while (a.TryPoll(out WebRtcDriverEvent fromA))
                {
                    moved = true;
                    Deliver(fromA, b, A, aEvents);
                }

                while (b.TryPoll(out WebRtcDriverEvent fromB))
                {
                    moved = true;
                    Deliver(fromB, a, B, bEvents);
                }
            }
        }

        private static void Deliver(
            in WebRtcDriverEvent driverEvent,
            RtcSessionDriver other,
            Guid from,
            List<string> events
        )
        {
            if (driverEvent.Kind == WebRtcDriverEventKind.Signal)
            {
                other.OnSignal(from, driverEvent.Generation, driverEvent.Signal);
            }
            else
            {
                events.Add(Describe(driverEvent));
            }
        }

        // Announces the offerer's channels to the answerer and opens both ends of each pair.
        private static void Link(FakeRtcSession offerer, FakeRtcSession answerer)
        {
            foreach (
                string label in Expected(
                    RtcSessionDriver.ReliableLabel,
                    RtcSessionDriver.UnreliableLabel
                )
            )
            {
                FakeRtcChannel local = offerer.Channel(label);
                FakeRtcChannel remote = answerer.Announce(
                    label,
                    local.Ordered,
                    local.MaxRetransmits,
                    local.MaxPacketLifeTime
                );
                local.Partner = remote;
                remote.Partner = local;
                local.Open();
                remote.Open();
            }
        }
    }
}
