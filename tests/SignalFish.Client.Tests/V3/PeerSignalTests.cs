namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Text;
    using NUnit.Framework;
    using SignalFish.Client.V3;

    /// <summary>
    /// The typed WebRTC signal: each kind writes the shape the server relays
    /// and the other SDKs send (<c>{"Offer": "..."}</c>), reads back to an
    /// equal value, and any other shape is refused.
    /// </summary>
    [TestFixture]
    public sealed class PeerSignalTests
    {
        [TestCase(PeerSignalKind.Offer, "{\"Offer\": \"v=0\\r\\no=- 0 0 IN IP4 0.0.0.0\\r\\n\"}")]
        [TestCase(PeerSignalKind.Answer, "{\"Answer\": \"v=0\\r\\n\"}")]
        [TestCase(
            PeerSignalKind.IceCandidate,
            "{\"IceCandidate\": \"{\\\"candidate\\\":\\\"candidate:1 1 udp 1 10.0.0.5 5 typ host\\\"}\"}"
        )]
        public void EachKindRoundTripsThroughTheWireShape(PeerSignalKind kind, string json)
        {
            Assert.That(
                PeerSignal.TryParse(Encoding.UTF8.GetBytes(json), out PeerSignal parsed),
                Is.True
            );

            Assert.That(parsed.Kind, Is.EqualTo(kind));
            Assert.That(Encoding.UTF8.GetString(parsed.ToJson()), Is.EqualTo(json));
        }

        [Test]
        public void FactoriesKeepTheValueVerbatim()
        {
            const string sdp = "v=0\r\na=ice-pwd:\"quoted\" \u00e9";

            PeerSignal offer = PeerSignal.Offer(sdp);

            Assert.That(PeerSignal.TryParse(offer.ToJson(), out PeerSignal back), Is.True);
            Assert.That(back, Is.EqualTo(offer));
            Assert.That(back.Value, Is.EqualTo(sdp));
            Assert.That(PeerSignal.Answer("a").Kind, Is.EqualTo(PeerSignalKind.Answer));
            Assert.That(PeerSignal.IceCandidate("c").Kind, Is.EqualTo(PeerSignalKind.IceCandidate));
            Assert.That(PeerSignal.Offer("a"), Is.Not.EqualTo(PeerSignal.Answer("a")));
        }

        [TestCase("")]
        [TestCase("\"Offer\"")]
        [TestCase("[]")]
        [TestCase("{}")]
        [TestCase("{\"Offer\": 1}")]
        [TestCase("{\"Offer\": null}")]
        [TestCase("{\"Offer\": \"a\", \"Answer\": \"b\"}")]
        [TestCase("{\"offer\": \"a\"}")]
        [TestCase("{\"Renegotiate\": \"a\"}")]
        [TestCase("{\"Offer\": \"a\"")]
        [TestCase("{\"Offer\": \"a\"} true")]
        [TestCase("{\"Offer\": \"a\"}x")]
        public void OtherShapesAreRefused(string json)
        {
            Assert.That(
                PeerSignal.TryParse(Encoding.UTF8.GetBytes(json), out PeerSignal parsed),
                Is.False
            );
            Assert.That(parsed, Is.EqualTo(default(PeerSignal)));
        }

        [Test]
        public void DefaultHasNoWireForm()
        {
            PeerSignal empty = default;

            Assert.That(empty.Value, Is.Empty);
            Assert.Throws<InvalidOperationException>(() => empty.ToJson());
        }

        [Test]
        public void NullValuesAreRejected()
        {
            Assert.Throws<ArgumentNullException>(() => PeerSignal.Offer(null!));
            Assert.Throws<ArgumentNullException>(() => PeerSignal.Answer(null!));
            Assert.Throws<ArgumentNullException>(() => PeerSignal.IceCandidate(null!));
        }

        [Test]
        public void ToStringHidesTheValue()
        {
            // An SDP carries the ICE password.
            Assert.That(PeerSignal.Offer("a=ice-pwd:secret").ToString(), Is.EqualTo("Offer"));
        }
    }
}
