namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Text;
    using NUnit.Framework;
    using SignalFish.Client.V3;

    /// <summary>
    /// The <c>RTCIceCandidateInit</c> codec of the ICE candidate signal:
    /// the browser form reads and writes back, unknown members are skipped,
    /// and every other shape is refused.
    /// </summary>
    [TestFixture]
    public sealed class IceCandidateInitTests
    {
        private const string Line =
            "candidate:842163049 1 udp 1677729535 198.51.100.7 51472 typ srflx";

        [Test]
        public void TheBrowserFormReadsAndWritesBack()
        {
            string browser =
                "{\"candidate\":\""
                + Line
                + "\",\"sdpMid\":\"0\",\"sdpMLineIndex\":0,\"usernameFragment\":\"abcd\"}";

            Assert.That(
                IceCandidateInit.TryParse(browser, out IceCandidateInit candidate),
                Is.True
            );

            Assert.That(candidate.Candidate, Is.EqualTo(Line));
            Assert.That(candidate.SdpMid, Is.EqualTo("0"));
            Assert.That(candidate.SdpMLineIndex, Is.EqualTo(0));
            Assert.That(candidate.UsernameFragment, Is.EqualTo("abcd"));
            Assert.That(candidate.IsEndOfCandidates, Is.False);
            Assert.That(
                candidate.ToJson(),
                Is.EqualTo(
                    "{\"candidate\": \""
                        + Line
                        + "\", \"sdpMid\": \"0\", \"sdpMLineIndex\": 0, \"usernameFragment\": \"abcd\"}"
                ),
                "the SDK writes its own spacing; the members and values are the browser's"
            );
        }

        [Test]
        public void UnknownMembersAreSkippedAndMissingOnesStayUnknown()
        {
            string json =
                "{ \"foundation\": \"1\", \"candidate\": \""
                + Line
                + "\", \"extra\": {\"a\": [1, 2]} }";

            Assert.That(
                IceCandidateInit.TryParse(
                    Encoding.UTF8.GetBytes(json),
                    out IceCandidateInit candidate
                ),
                Is.True
            );

            Assert.That(candidate, Is.EqualTo(new IceCandidateInit(Line, null, null, null)));
            Assert.That(candidate.ToJson(), Is.EqualTo("{\"candidate\": \"" + Line + "\"}"));
        }

        [Test]
        public void NullMembersAreUnknown()
        {
            string json =
                "{\"candidate\":\""
                + Line
                + "\",\"sdpMid\":null,\"sdpMLineIndex\":null,\"usernameFragment\":null}";

            Assert.That(IceCandidateInit.TryParse(json, out IceCandidateInit candidate), Is.True);

            Assert.That(candidate, Is.EqualTo(new IceCandidateInit(Line, null, null, null)));
        }

        [Test]
        public void AnEmptyCandidateIsTheEndOfCandidates()
        {
            Assert.That(
                IceCandidateInit.TryParse(
                    "{\"candidate\":\"\",\"sdpMid\":\"0\"}",
                    out IceCandidateInit candidate
                ),
                Is.True
            );

            Assert.That(candidate.IsEndOfCandidates, Is.True);
            Assert.That(default(IceCandidateInit).IsEndOfCandidates, Is.True);
            Assert.That(default(IceCandidateInit).Candidate, Is.Empty);
        }

        [TestCase("")]
        [TestCase("[]")]
        [TestCase("{}")]
        [TestCase("{\"sdpMid\": \"0\"}")]
        [TestCase("{\"candidate\": 1}")]
        [TestCase("{\"candidate\": null}")]
        [TestCase("{\"candidate\": \"a\", \"sdpMid\": 0}")]
        [TestCase("{\"candidate\": \"a\", \"sdpMLineIndex\": -1}")]
        [TestCase("{\"candidate\": \"a\", \"sdpMLineIndex\": 65536}")]
        [TestCase("{\"candidate\": \"a\", \"sdpMLineIndex\": \"0\"}")]
        [TestCase("{\"candidate\": \"a\", \"usernameFragment\": true}")]
        [TestCase("{\"candidate\": \"a\"")]
        [TestCase("{\"candidate\": \"a\"} x")]
        [TestCase("{\"candidate\": \"a\"}{}")]
        public void OtherShapesAreRefused(string json)
        {
            Assert.That(IceCandidateInit.TryParse(json, out IceCandidateInit candidate), Is.False);
            Assert.That(candidate, Is.EqualTo(default(IceCandidateInit)));
        }

        [Test]
        public void TheLargestLineIndexReads()
        {
            Assert.That(
                IceCandidateInit.TryParse(
                    "{\"candidate\": \"a\", \"sdpMLineIndex\": 65535}",
                    out IceCandidateInit candidate
                ),
                Is.True
            );
            Assert.That(candidate.SdpMLineIndex, Is.EqualTo(65535));
        }

        [Test]
        public void TextWithEscapesRoundTrips()
        {
            IceCandidateInit candidate = new IceCandidateInit(
                "a \"quoted\" \\ line",
                "mid\u00e9",
                3,
                "u"
            );

            Assert.That(
                IceCandidateInit.TryParse(candidate.ToJson(), out IceCandidateInit read),
                Is.True
            );

            Assert.That(read, Is.EqualTo(candidate));
            Assert.That(read == candidate, Is.True);
            Assert.That(read != new IceCandidateInit("other", "mid\u00e9", 3, "u"), Is.True);
            Assert.That(read.GetHashCode(), Is.EqualTo(candidate.GetHashCode()));
        }

        [Test]
        public void ToStringLeavesOutTheAddresses()
        {
            IceCandidateInit candidate = new IceCandidateInit(Line, "0", 0, null);

            Assert.That(candidate.ToString(), Does.Not.Contain("198.51.100.7"));
            Assert.That(candidate.ToString(), Does.Contain("0"));
        }

        [Test]
        public void TheConstructorAndParserRefuseBadArguments()
        {
            Assert.That(
                () => new IceCandidateInit(null!, null, null, null),
                Throws.ArgumentNullException
            );
            Assert.That(
                () => new IceCandidateInit("a", null, -1, null),
                Throws.InstanceOf<ArgumentOutOfRangeException>()
            );
            Assert.That(
                () => new IceCandidateInit("a", null, 65536, null),
                Throws.InstanceOf<ArgumentOutOfRangeException>()
            );
            Assert.That(
                () => IceCandidateInit.TryParse((string)null!, out IceCandidateInit _),
                Throws.ArgumentNullException
            );
        }
    }
}
