namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Text;
    using NUnit.Framework;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;

    /// <summary>
    /// Server #1658/#1663 compatibility: a Direct session plan must not
    /// install an unspecified, multicast, limited-broadcast, or numeric alias
    /// endpoint. Relay reset and valid Direct successors keep their existing
    /// plan-replacement behavior.
    /// </summary>
    [TestFixture]
    public sealed class DirectEndpointAliasTests
    {
        [Test]
        public void DecodeRejectsEveryServerExcludedDirectHostSpelling()
        {
            for (int components = 1; components <= 4; components++)
            {
                foreach (string zero in new[] { "0", "00", "000", "0x0", "0X000" })
                {
                    string host = string.Join(".", Repeat(zero, components));
                    AssertRejected(host);
                    AssertRejected(host + ".");
                }
            }

            string[] rejected =
            {
                "0x0.00.0.0X0",
                "0.0x0",
                "0x0.0.0.0",
                "::",
                "::0000",
                "::ffff:0.0.0.0",
                "::ffff:0:0",
                "0:0:0:0:0:ffff:0:0",
                "::0.0.0.0",
                "224.0.0.1",
                "239.255.255.255",
                "255.255.255.255",
                "ff02::1",
                "ff0e::1",
                "::ffff:224.0.0.1",
                "::ffff:255.255.255.255",
                "fe80::1%eth0",
                "fe80::1%1",
                "::1%0",
                "::1.",
                "2001:db8::1.",
                "224.1",
                "239.65535",
                "4009754625",
                "4294967295",
                "0xef000001",
                "0XFFFFFFFF",
                "0357.0.0.1",
                "037777777777",
                "0xef.0.1",
                "255.0xffffff",
                "239.1.",
                new string('a', 63)
                    + "."
                    + new string('b', 63)
                    + "."
                    + new string('c', 63)
                    + "."
                    + new string('d', 62),
            };
            foreach (string host in rejected)
            {
                AssertRejected(host);
            }
        }

        [Test]
        public void DecodeKeepsValidDnsAndUnicastDirectTargets()
        {
            string[] accepted =
            {
                "223.255.255.255",
                "240.0.0.1",
                "4026531841",
                "192.0.2.255",
                "192.0.2.1.",
                "127.1",
                "127.1.",
                "0x7f000001",
                "0x7f000001.",
                "2130706433",
                "::1",
                "2001:db8::1",
                "::ffff:192.0.2.1",
                "::ffff:c000:20a",
                "::192.0.2.10",
                new string('a', 63)
                    + "."
                    + new string('b', 63)
                    + "."
                    + new string('c', 63)
                    + "."
                    + new string('d', 61),
                new string('a', 63)
                    + "."
                    + new string('b', 63)
                    + "."
                    + new string('c', 63)
                    + "."
                    + new string('d', 61)
                    + ".",
                "host.example",
                "host.example.",
                "0.example",
                "host.0",
                "0x0.example",
                "0.0.0.0.example",
                "0.0.0.0.0",
                "0x",
                "0X",
                "0x.0",
                "0XHost",
                "123abc",
            };
            foreach (string host in accepted)
            {
                Assert.That(
                    SessionPlanMessage.TryDecode(PlanData(host), out SessionPlanMessage plan),
                    Is.True,
                    host
                );
                Assert.That(plan.DirectEndpoint, Is.Not.Null, host);
                Assert.That(plan.DirectEndpoint.GetValueOrDefault().Host, Is.EqualTo(host), host);
            }
        }

        [Test]
        public void RelayResetRetiresTheDirectTargetAndAUsableSuccessorAppliesExactly()
        {
            Guid hostA = Uuid(1);
            Guid hostB = Uuid(2);
            MeshSession session = new MeshSession();

            session.Apply(
                Plan(
                    "gen-a",
                    SessionTopology.Host,
                    SessionTransport.Direct,
                    hostA,
                    new DirectEndpointInfo("192.0.2.10", 7777u),
                    new[] { Peer(1, true) }
                )
            );
            Assert.That(session.IsP2p, Is.True);
            Assert.That(session.Host, Is.EqualTo(hostA));
            Assert.That(
                session.DirectEndpoint,
                Is.EqualTo(new DirectEndpointInfo("192.0.2.10", 7777u))
            );

            session.Apply(
                Plan(
                    "gen-b",
                    SessionTopology.Relay,
                    SessionTransport.Relay,
                    null,
                    null,
                    Array.Empty<SessionPeerInfo>()
                )
            );
            Assert.That(session.Generation, Is.EqualTo("gen-b"));
            Assert.That(session.Topology, Is.EqualTo(SessionTopology.Relay));
            Assert.That(session.Transport, Is.EqualTo(SessionTransport.Relay));
            Assert.That(session.Host, Is.Null);
            Assert.That(session.DirectEndpoint, Is.Null);
            Assert.That(session.Peers, Is.Empty);
            Assert.That(session.IsP2p, Is.False);

            session.Apply(
                Plan(
                    "gen-c",
                    SessionTopology.Host,
                    SessionTransport.Direct,
                    hostB,
                    new DirectEndpointInfo("198.51.100.7", 9001u),
                    new[] { Peer(2, true) }
                )
            );
            Assert.That(session.Generation, Is.EqualTo("gen-c"));
            Assert.That(session.Host, Is.EqualTo(hostB));
            Assert.That(
                session.DirectEndpoint,
                Is.EqualTo(new DirectEndpointInfo("198.51.100.7", 9001u))
            );
            Assert.That(session.Peers, Has.Count.EqualTo(1));
            Assert.That(session.Peers[0].PlayerId, Is.EqualTo(hostB));
            Assert.That(session.IsP2p, Is.True);
        }

        private static void AssertRejected(string host)
        {
            Assert.That(
                DirectEndpointInfo.TryDecode(EndpointData(host), out _),
                Is.False,
                "endpoint host must be rejected: " + host
            );
            Assert.That(
                SessionPlanMessage.TryDecode(PlanData(host), out _),
                Is.False,
                "plan with host must be rejected: " + host
            );
        }

        private static string[] Repeat(string value, int count)
        {
            string[] values = new string[count];
            for (int index = 0; index < count; index++)
            {
                values[index] = value;
            }

            return values;
        }

        private static byte[] EndpointData(string host)
        {
            return Encoding.UTF8.GetBytes("{\"host\":\"" + host + "\",\"port\":7777}");
        }

        private static byte[] PlanData(string host)
        {
            return Encoding.UTF8.GetBytes(
                "{\"generation\":\"gen-a\",\"topology\":\"host\",\"transport\":\"direct\","
                    + "\"host\":\"00000000-0000-0000-0000-000000000001\","
                    + "\"direct_endpoint\":{\"host\":\""
                    + host
                    + "\",\"port\":7777},"
                    + "\"peers\":[{\"player_id\":\"00000000-0000-0000-0000-000000000001\","
                    + "\"player_name\":\"Alice\",\"is_authority\":true,\"initiate\":true}],"
                    + "\"fallback\":\"relay\"}"
            );
        }

        private static Guid Uuid(long value)
        {
            return new Guid((int)value, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        private static SessionPeerInfo Peer(long value, bool initiate)
        {
            return new SessionPeerInfo(Uuid(value), "P" + value, false, initiate);
        }

        private static PollEvent Plan(
            string generation,
            SessionTopology topology,
            SessionTransport transport,
            Guid? host,
            DirectEndpointInfo? directEndpoint,
            SessionPeerInfo[] peers
        )
        {
            return PollEvent.FromSessionPlan(
                new SessionPlanMessage(
                    generation,
                    topology,
                    transport,
                    host,
                    directEndpoint,
                    peers,
                    Array.Empty<IceServerInfo>(),
                    SessionTransport.Relay
                ),
                ReadOnlyMemory<byte>.Empty
            );
        }
    }
}
