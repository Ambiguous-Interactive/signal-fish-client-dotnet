// The IRtcSession port of RtcSessionDriver, backed by RTCPeerConnection in
// headless Chromium, for the WebRTC driver conformance tests
// (tests/SignalFish.Client.E2E/WebRtcDriverConformanceTests.cs).
//
// Chromium and com.unity.webrtc run the same libwebrtc, so the driver meets
// the event order of the stack it ships on. One page holds every session.
// The test talks to it through JSON lines: commands on stdin, events on
// stdout. The test names sessions ("s1") and its own channels ("l1"); the
// page names the channels the remote side announces ("r1").
//
// Commands: {"op":"create","session","iceServers":[...],"policy":"all"|"relay"}
//           {"op":"createOffer"|"createAnswer","session","req"}
//           {"op":"setLocal"|"setRemote","session","req","type","sdp"}
//           {"op":"addCandidate","session","init":{...}}
//           {"op":"createChannel","session","channel","label","ordered","maxRetransmits"}
//           {"op":"send","channel","data":[bytes]}  {"op":"closeChannel","channel"}
//           {"op":"close","session"}  {"op":"quit"}
// Events:   {"ev":"ready"}  {"ev":"done","req","sdp"?,"error"?}
//           {"ev":"candidate","session","init"}
//           {"ev":"datachannel","session","channel","label","ordered",
//            "maxRetransmits","maxPacketLifeTime","readyState"}
//           {"ev":"open"|"closed","channel"}  {"ev":"message","channel","data"}
//           {"ev":"state","session","state"}  {"ev":"error","message"}
import { createInterface } from "node:readline";
import { chromium } from "playwright";

const emit = (message) => {
  process.stdout.write(`${JSON.stringify(message)}\n`);
};

function installPorts() {
  const emit = (message) => window.portEmit(message);
  const sessions = new Map();
  const channels = new Map();
  let remoteChannels = 0;

  const watch = (id, channel) => {
    channels.set(id, channel);
    channel.binaryType = "arraybuffer";
    channel.onopen = () => emit({ ev: "open", channel: id });
    channel.onclose = () => {
      channels.delete(id);
      emit({ ev: "closed", channel: id });
    };
    channel.onmessage = (event) => {
      const bytes =
        typeof event.data === "string"
          ? new TextEncoder().encode(event.data)
          : new Uint8Array(event.data);
      emit({ ev: "message", channel: id, data: Array.from(bytes) });
    };
  };

  const describe = (kind, session) => async (command) => {
    const connection = sessions.get(session);
    const description =
      kind === "offer" ? await connection.createOffer() : await connection.createAnswer();
    emit({ ev: "done", req: command.req, sdp: description.sdp });
  };

  const handlers = {
    create(command) {
      const connection = new RTCPeerConnection({
        iceServers: command.iceServers,
        iceTransportPolicy: command.policy ?? "all",
      });
      sessions.set(command.session, connection);
      connection.onicecandidate = (event) => {
        if (event.candidate) {
          emit({ ev: "candidate", session: command.session, init: event.candidate.toJSON() });
        }
      };
      connection.ondatachannel = (event) => {
        remoteChannels += 1;
        const id = `r${remoteChannels}`;
        const channel = event.channel;
        watch(id, channel);
        emit({
          ev: "datachannel",
          session: command.session,
          channel: id,
          label: channel.label,
          ordered: channel.ordered,
          maxRetransmits: channel.maxRetransmits,
          maxPacketLifeTime: channel.maxPacketLifeTime,
          readyState: channel.readyState,
        });
      };
      connection.onconnectionstatechange = () =>
        emit({ ev: "state", session: command.session, state: connection.connectionState });
    },
    createOffer: (command) => describe("offer", command.session)(command),
    createAnswer: (command) => describe("answer", command.session)(command),
    async setLocal(command) {
      await sessions.get(command.session).setLocalDescription({ type: command.type, sdp: command.sdp });
      emit({ ev: "done", req: command.req });
    },
    async setRemote(command) {
      await sessions.get(command.session).setRemoteDescription({ type: command.type, sdp: command.sdp });
      emit({ ev: "done", req: command.req });
    },
    async addCandidate(command) {
      await sessions.get(command.session)?.addIceCandidate(command.init);
    },
    createChannel(command) {
      const init = { ordered: command.ordered };
      if (command.maxRetransmits !== null && command.maxRetransmits !== undefined) {
        init.maxRetransmits = command.maxRetransmits;
      }
      watch(command.channel, sessions.get(command.session).createDataChannel(command.label, init));
    },
    send(command) {
      const channel = channels.get(command.channel);
      if (channel?.readyState === "open") {
        channel.send(new Uint8Array(command.data));
      }
    },
    closeChannel(command) {
      channels.get(command.channel)?.close();
    },
    close(command) {
      const connection = sessions.get(command.session);
      sessions.delete(command.session);
      connection?.close();
    },
  };

  window.portCommand = async (command) => {
    try {
      await handlers[command.op](command);
    } catch (error) {
      if (command.req !== undefined) {
        emit({ ev: "done", req: command.req, error: String(error) });
      } else {
        emit({ ev: "error", message: `${command.op}: ${error}` });
      }
    }
  };
}

const browser = await chromium.launch({ args: ["--disable-gpu"] });
const page = await browser.newPage();
await page.exposeFunction("portEmit", emit);
page.on("console", (message) => emit({ ev: "log", text: message.text() }));
page.on("pageerror", (error) => emit({ ev: "error", message: String(error) }));
await page.goto("about:blank");
await page.evaluate(installPorts);
emit({ ev: "ready" });

const lines = createInterface({ input: process.stdin });
for await (const line of lines) {
  if (line.trim() === "") {
    continue;
  }
  const command = JSON.parse(line);
  if (command.op === "quit") {
    break;
  }
  // Commands run in order: each waits for the page to take the previous one.
  await page.evaluate((next) => {
    void window.portCommand(next);
  }, command);
}
await browser.close();
