import test from "node:test";
import assert from "node:assert/strict";
import dgram from "node:dgram";
import { EventEmitter } from "node:events";
import { createServer } from "node:http";
import * as docs from "../tools/persona-chat-documents.mjs";
import {
  createMouth,
  createPoseClassifier,
  POSE_KEY,
  poseClassifierTimeoutFromEnv,
  poseClassifierUrlFromEnv,
  startChatEndpoint,
} from "../tools/persona-matrix-mouth.mjs";

const HS = "gamecult.test";
const ME = `@eureka:${HS}`;
const META = `@meta:${HS}`;
const ROOM_ALIAS = `#swarm:${HS}`;
const ROOM_ID = `!swarm:${HS}`;

function memoryState() {
  const box = { value: null };
  return { load: async () => box.value, save: async v => { box.value = v; } };
}

async function startFakeHomeserver({ dmPeople = [META] } = {}) {
  const rooms = new Map([[ROOM_ID, { events: [{ type: "m.room.create", state_key: "", origin_server_ts: 1, content: { creator: ME } }] }]]);
  const puts = [];
  const direct = { value: null };
  let dmCounter = 0;
  let eventCounter = 0;

  const setMember = (roomId, userId, membership) => {
    const events = rooms.get(roomId).events.filter(e => !(e.type === "m.room.member" && e.state_key === userId));
    events.push({ type: "m.room.member", state_key: userId, origin_server_ts: 10, content: { membership } });
    rooms.get(roomId).events = events;
  };
  setMember(ROOM_ID, ME, "join");

  const server = createServer((req, res) => {
    let raw = "";
    req.on("data", c => (raw += c));
    req.on("end", () => {
      const url = new URL(req.url, "http://127.0.0.1");
      const path = decodeURIComponent(url.pathname).replace("/_matrix/client/v3", "");
      const body = raw ? JSON.parse(raw) : null;
      const reply = (status, json) => {
        res.writeHead(status, { "content-type": "application/json" });
        res.end(JSON.stringify(json));
      };
      if (path === "/account/whoami") return reply(200, { user_id: ME });
      if (path === "/joined_rooms") return reply(200, { joined_rooms: [...rooms.keys()] });
      if (path.startsWith("/directory/room/")) {
        return path.slice("/directory/room/".length) === ROOM_ALIAS
          ? reply(200, { room_id: ROOM_ID })
          : reply(404, { errcode: "M_NOT_FOUND" });
      }
      if (path.includes("/account_data/m.direct")) {
        if (req.method === "PUT") { direct.value = body; return reply(200, {}); }
        return direct.value ? reply(200, direct.value) : reply(404, { errcode: "M_NOT_FOUND" });
      }
      if (path.startsWith("/profile/")) {
        return dmPeople.includes(path.slice("/profile/".length)) ? reply(200, { displayname: "Meta" }) : reply(404, { errcode: "M_NOT_FOUND" });
      }
      const stateMatch = path.match(/^\/rooms\/(.+)\/state$/);
      if (stateMatch) {
        return rooms.has(stateMatch[1]) ? reply(200, rooms.get(stateMatch[1]).events) : reply(403, {});
      }
      if (req.method === "POST" && path === "/createRoom") {
        const id = `!dm${++dmCounter}:${HS}`;
        rooms.set(id, { events: [{ type: "m.room.create", state_key: "", origin_server_ts: 100 + dmCounter, content: { creator: ME, ...body.creation_content } }] });
        setMember(id, ME, "join");
        return reply(200, { room_id: id });
      }
      const inviteMatch = path.match(/^\/rooms\/(.+)\/invite$/);
      if (inviteMatch && req.method === "POST") {
        setMember(inviteMatch[1], body.user_id, "invite");
        return reply(200, {});
      }
      const putMatch = path.match(/^\/rooms\/(.+)\/send\/m\.room\.message\/(.+)$/);
      if (putMatch && req.method === "PUT") {
        const eventId = `$ev-${++eventCounter}`;
        puts.push({ roomId: putMatch[1], txnId: putMatch[2], body, eventId });
        return reply(200, { event_id: eventId });
      }
      if (req.method === "PUT" && path.startsWith("/presence/")) return reply(200, {});
      return reply(404, { errcode: "M_NOT_FOUND" });
    });
  });
  await new Promise(ok => server.listen(0, "127.0.0.1", ok));
  return {
    url: `http://127.0.0.1:${server.address().port}`,
    puts,
    close: () => { server.closeAllConnections(); return new Promise(ok => server.close(ok)); },
  };
}

function makeMouth(hs, extra = {}) {
  return createMouth({
    persona: "eureka",
    homeserver: hs.url,
    serverName: HS,
    rooms: [ROOM_ALIAS],
    token: "tok-eureka",
    state: memoryState(),
    brake: async () => true,
    syncTimeoutMs: 1,
    ...extra,
  });
}

test("wire documents: SHARED_POSES, poseField, chat_send_request.v4 and chat_open_direct_request.v2 validation", () => {
  assert.deepEqual(docs.SHARED_POSES, ["neutral", "happy", "amused", "thinking", "annoyed", "surprised"]);
  assert.equal(Object.isFrozen(docs.SHARED_POSES), true);
  assert.equal(docs.kinds.sendRequestV4, "gamecult.persona.chat_send_request.v4");
  assert.equal(docs.kinds.openDirectRequestV2, "gamecult.persona.chat_open_direct_request.v2");

  const sendReq = {
    requestId: "r1",
    persona: "eureka",
    roomAlias: ROOM_ALIAS,
    text: "hello",
    basis: { seenEventId: "$e1", sinceUnixMs: 123 },
    resend: true,
    pose: "hood-smug",
  };
  const sendTuple = docs.sendRequestV4Tuple(sendReq);
  assert.equal(sendTuple.length, 7);
  assert.deepEqual(docs.parseSendRequestV4(sendTuple), sendReq);
  assert.deepEqual(docs.parseSendRequestV4(docs.sendRequestV4Tuple({ requestId: "r2", persona: "eureka", roomAlias: ROOM_ALIAS, text: "hi" })), {
    requestId: "r2",
    persona: "eureka",
    roomAlias: ROOM_ALIAS,
    text: "hi",
    basis: null,
    resend: false,
    pose: null,
  });

  const dmReq = { requestId: "d1", persona: "eureka", userId: META, text: "hey", pose: "happy" };
  const dmTuple = docs.openDirectRequestV2Tuple(dmReq);
  assert.equal(dmTuple.length, 5);
  assert.deepEqual(docs.parseOpenDirectRequestV2(dmTuple), dmReq);
  assert.deepEqual(docs.parseOpenDirectRequestV2(docs.openDirectRequestV2Tuple({ requestId: "d2", persona: "eureka", userId: META, text: "hey" })), {
    requestId: "d2",
    persona: "eureka",
    userId: META,
    text: "hey",
    pose: null,
  });

  // 32-char slug passes, 33-char slug fails
  const maxSlug = "a" + "0".repeat(31);
  assert.equal(docs.parseSendRequestV4(docs.sendRequestV4Tuple({ ...sendReq, pose: maxSlug })).pose, maxSlug);

  const badPoses = ["Happy", "happy ", " happy", "ha ppy", "", "1happy", "-happy", "a_b", "a".repeat(33), 42, true, {}];
  for (const bad of badPoses) {
    assert.throws(() => docs.sendRequestV4Tuple({ ...sendReq, pose: bad }), /pose/, `sendRequestV4Tuple should reject ${JSON.stringify(bad)}`);
    assert.throws(() => docs.parseSendRequestV4([...sendTuple.slice(0, 6), bad]), /pose/, `parseSendRequestV4 should reject ${JSON.stringify(bad)}`);
    assert.throws(() => docs.openDirectRequestV2Tuple({ ...dmReq, pose: bad }), /pose/, `openDirectRequestV2Tuple should reject ${JSON.stringify(bad)}`);
    assert.throws(() => docs.parseOpenDirectRequestV2([...dmTuple.slice(0, 4), bad]), /pose/, `parseOpenDirectRequestV2 should reject ${JSON.stringify(bad)}`);
  }

  // Wrong tuple arity
  assert.throws(() => docs.parseSendRequestV4(sendTuple.slice(0, 6)), /7-field/);
  assert.throws(() => docs.parseOpenDirectRequestV2(dmTuple.slice(0, 4)), /5-field/);
});

test("explicit pose (including signature pose) wins on send and openDirect without calling classifyPose", async () => {
  const hs = await startFakeHomeserver();
  try {
    let calls = 0;
    const mouth = makeMouth(hs, {
      classifyPose: async () => { calls++; return "happy"; },
    });

    const r1 = await mouth.send({ requestId: "s1", persona: "eureka", roomAlias: ROOM_ALIAS, text: "yay!", pose: "glitch" });
    assert.equal(r1.refusal, null);
    assert.equal(hs.puts.at(-1).body[POSE_KEY], "glitch");

    const r2 = await mouth.openDirect({ requestId: "d1", persona: "eureka", userId: META, text: "hello there", pose: "hood-smug" });
    assert.equal(r2.outcome, "Opened");
    assert.equal(hs.puts.at(-1).body[POSE_KEY], "hood-smug");
    assert.equal(calls, 0, "explicit pose must never invoke classifyPose");
  } finally {
    await hs.close();
  }
});

test("omitted pose classifies raw text (never NOT_E2EE prefix on openDirect) and stamps shared pose", async () => {
  const hs = await startFakeHomeserver();
  try {
    const seenTexts = [];
    const mouth = makeMouth(hs, {
      classifyPose: async text => {
        seenTexts.push(text);
        return text.includes("?") ? "thinking" : "amused";
      },
    });

    await mouth.send({ requestId: "s1", persona: "eureka", roomAlias: ROOM_ALIAS, text: "what is that?" });
    assert.equal(hs.puts.at(-1).body[POSE_KEY], "thinking");

    const dm = await mouth.openDirect({ requestId: "d1", persona: "eureka", userId: META, text: "hehe nice catch" });
    assert.equal(dm.outcome, "Opened");
    assert.match(hs.puts.at(-1).body.body, /^This room is not end-to-end encrypted/);
    assert.equal(hs.puts.at(-1).body[POSE_KEY], "amused");
    assert.deepEqual(seenTexts, ["what is that?", "hehe nice catch"]);
    assert.ok(!seenTexts[1].includes("not end-to-end encrypted"), "classifier must receive raw text, not NOT_E2EE prefix");
  } finally {
    await hs.close();
  }
});

test("classifier returning signature pose or unknown label is downgraded to neutral", async () => {
  const hs = await startFakeHomeserver();
  try {
    for (const returned of ["glitch", "hood-smug", "joy", "UNKNOWN", "", null, undefined, 123]) {
      const mouth = makeMouth(hs, { classifyPose: async () => returned });
      const res = await mouth.send({ requestId: `r-${String(returned)}`, persona: "eureka", roomAlias: ROOM_ALIAS, text: "test" });
      assert.equal(res.refusal, null);
      assert.equal(hs.puts.at(-1).body[POSE_KEY], "neutral", `expected downgrade for ${String(returned)}`);
    }

    // Also through createPoseClassifier HTTP client
    const srv = createServer((req, res) => {
      res.writeHead(200, { "content-type": "application/json" });
      res.end(JSON.stringify({ pose: "glitch", emotion: "amusement", score: 0.9 }));
    });
    await new Promise(ok => srv.listen(0, "127.0.0.1", ok));
    try {
      const classify = createPoseClassifier({ url: `http://127.0.0.1:${srv.address().port}/classify` });
      assert.equal(await classify("hi"), "neutral");
    } finally {
      srv.closeAllConnections();
      await new Promise(ok => srv.close(ok));
    }
  } finally {
    await hs.close();
  }
});

test("createPoseClassifier fails open on timeout, HTTP 500, ECONNREFUSED, and bad JSON, logging once and still completing send", async () => {
  const hs = await startFakeHomeserver();
  try {
    // 1. Timeout
    const slowSrv = createServer(() => {}); // never replies
    await new Promise(ok => slowSrv.listen(0, "127.0.0.1", ok));
    // 2. HTTP 500
    const errSrv = createServer((req, res) => { res.writeHead(500); res.end("boom"); });
    await new Promise(ok => errSrv.listen(0, "127.0.0.1", ok));
    // 3. Bad JSON
    const badJsonSrv = createServer((req, res) => { res.writeHead(200, { "content-type": "application/json" }); res.end("{not-json"); });
    await new Promise(ok => badJsonSrv.listen(0, "127.0.0.1", ok));
    // 4. Closed loopback port for ECONNREFUSED
    const deadSrv = createServer(() => {});
    await new Promise(ok => deadSrv.listen(0, "127.0.0.1", ok));
    const deadPort = deadSrv.address().port;
    await new Promise(ok => deadSrv.close(ok));

    try {
      const cases = [
        { name: "timeout", url: `http://127.0.0.1:${slowSrv.address().port}/classify`, timeoutMs: 40 },
        { name: "http500", url: `http://127.0.0.1:${errSrv.address().port}/classify`, timeoutMs: 250 },
        { name: "badjson", url: `http://127.0.0.1:${badJsonSrv.address().port}/classify`, timeoutMs: 250 },
        { name: "econnrefused", url: `http://127.0.0.1:${deadPort}/classify`, timeoutMs: 250 },
      ];
      for (const c of cases) {
        const logs = [];
        const classifyPose = createPoseClassifier({ url: c.url, timeoutMs: c.timeoutMs, log: msg => logs.push(msg) });
        const mouth = makeMouth(hs, { classifyPose });
        const receipt = await mouth.send({ requestId: `fail-${c.name}`, persona: "eureka", roomAlias: ROOM_ALIAS, text: "hello" });
        assert.equal(receipt.refusal, null, `${c.name} must still succeed`);
        assert.match(receipt.eventId, /^\$ev-/);
        assert.equal(hs.puts.at(-1).body[POSE_KEY], "neutral");
        assert.equal(logs.length, 1, `${c.name} should log once`);
        assert.match(logs[0], /^pose classifier unavailable: .+; using neutral$/);
      }

      // Unconfigured URL returns neutral without calling fetch
      let fetchCalled = false;
      const noop = createPoseClassifier({ url: null, fetch: () => { fetchCalled = true; } });
      assert.equal(await noop("hi"), "neutral");
      assert.equal(fetchCalled, false);
    } finally {
      slowSrv.closeAllConnections();
      errSrv.closeAllConnections();
      badJsonSrv.closeAllConnections();
      await Promise.all([
        new Promise(ok => slowSrv.close(ok)),
        new Promise(ok => errSrv.close(ok)),
        new Promise(ok => badJsonSrv.close(ok)),
      ]);
    }
  } finally {
    await hs.close();
  }
});

test("slow classifier does not hold gate.run(roomId): concurrent send with explicit pose finishes first", async () => {
  const hs = await startFakeHomeserver();
  try {
    let releaseSlow;
    let slowEntered;
    const slowStarted = new Promise(ok => { slowEntered = ok; });
    const mouth = makeMouth(hs, {
      classifyPose: () => {
        slowEntered();
        return new Promise(ok => { releaseSlow = ok; });
      },
    });
    // Warm up start() so both sends have roomId resolved immediately.
    await mouth.send({ requestId: "warm", persona: "eureka", roomAlias: ROOM_ALIAS, text: "warm", pose: "neutral" });

    const order = [];
    const slowPromise = mouth.send({ requestId: "slow-1", persona: "eureka", roomAlias: ROOM_ALIAS, text: "slow message" })
      .then(r => { order.push("slow"); return r; });
    await slowStarted;

    const fastPromise = mouth.send({ requestId: "fast-2", persona: "eureka", roomAlias: ROOM_ALIAS, text: "fast message", pose: "glitch" })
      .then(r => { order.push("fast"); return r; });
    const fastReceipt = await fastPromise;
    assert.equal(fastReceipt.refusal, null);
    assert.deepEqual(order, ["fast"], "explicit-pose send must enter gate.run and finish before slow classifier resolves");

    releaseSlow("amused");
    const slowReceipt = await slowPromise;
    assert.equal(slowReceipt.refusal, null);
    assert.deepEqual(order, ["fast", "slow"]);
    assert.equal(hs.puts[1].body[POSE_KEY], "glitch");
    assert.equal(hs.puts[2].body[POSE_KEY], "amused");
  } finally {
    await hs.close();
  }
});

test("poseClassifierUrlFromEnv and poseClassifierTimeoutFromEnv validate loopback URLs and clamp timeouts", () => {
  assert.equal(poseClassifierUrlFromEnv({}), null);
  assert.equal(poseClassifierUrlFromEnv({ POSE_CLASSIFIER_URL: "  " }), null);
  assert.equal(poseClassifierUrlFromEnv({ POSE_CLASSIFIER_URL: "http://127.0.0.1:17885/classify" }), "http://127.0.0.1:17885/classify");
  assert.equal(poseClassifierUrlFromEnv({ POSE_CLASSIFIER_URL: "http://[::1]:17885/classify" }), "http://[::1]:17885/classify");
  assert.equal(poseClassifierUrlFromEnv({ POSE_CLASSIFIER_URL: "http://localhost:17885/classify" }), "http://localhost:17885/classify");

  for (const bad of ["http://10.0.0.2:17885/classify", "http://example.com/classify", "https://127.0.0.1:17885/classify", "not-a-url"]) {
    assert.throws(() => poseClassifierUrlFromEnv({ POSE_CLASSIFIER_URL: bad }), /loopback|invalid/);
  }
  for (const cred of ["http://user:s3cret@127.0.0.1:17885/classify", "http://alice@localhost:17885/classify"]) {
    assert.throws(
      () => poseClassifierUrlFromEnv({ POSE_CLASSIFIER_URL: cred }),
      err => /must not contain credentials/.test(err.message) && !err.message.includes("s3cret") && !err.message.includes("alice"),
    );
  }

  assert.equal(poseClassifierTimeoutFromEnv({}), 1000);
  assert.equal(poseClassifierTimeoutFromEnv({ POSE_CLASSIFIER_TIMEOUT_MS: "10" }), 50);
  assert.equal(poseClassifierTimeoutFromEnv({ POSE_CLASSIFIER_TIMEOUT_MS: "9999" }), 5000);
  assert.equal(poseClassifierTimeoutFromEnv({ POSE_CLASSIFIER_TIMEOUT_MS: "2500" }), 2500);
  assert.equal(poseClassifierTimeoutFromEnv({ POSE_CLASSIFIER_TIMEOUT_MS: "400" }), 400);
  assert.equal(poseClassifierTimeoutFromEnv({ POSE_CLASSIFIER_TIMEOUT_MS: "abc" }), 1000);
});

test("createPoseClassifier blocks redirects, cancels non-200 bodies, logs outage once until recovery, and logs unexpected labels once", async () => {
  // 1. Outage transition logs once, resets on HTTP 200 recovery, then logs once on next outage
  let mode = "down";
  const logs = [];
  let cancelled = 0;
  const fetchStub = async (url, init) => {
    assert.equal(init.redirect, "error");
    if (mode === "down") throw new Error("connect ECONNREFUSED");
    if (mode === "http500") return { ok: false, status: 500, body: { cancel: async () => { cancelled++; } } };
    if (mode === "glitch") return new Response(JSON.stringify({ pose: "glitch" }), { status: 200, headers: { "content-type": "application/json" } });
    return new Response(JSON.stringify({ pose: "happy" }), { status: 200, headers: { "content-type": "application/json" } });
  };
  const classify = createPoseClassifier({ url: "http://127.0.0.1:17885/classify", fetch: fetchStub, log: msg => logs.push(msg) });

  assert.equal(await classify("a"), "neutral");
  assert.equal(await classify("b"), "neutral");
  assert.equal(logs.length, 1, "consecutive failures log only once");

  mode = "ok";
  assert.equal(await classify("c"), "happy");

  mode = "http500";
  assert.equal(await classify("d"), "neutral");
  assert.equal(await classify("e"), "neutral");
  assert.equal(cancelled, 2, "unread !response.ok body must be cancelled");
  assert.equal(logs.length, 2, "outage state resets after a successful response");

  mode = "glitch";
  assert.equal(await classify("f"), "neutral");
  assert.equal(await classify("g"), "neutral");
  assert.equal(logs.length, 3, "unexpected non-shared label logs once per label");
  assert.match(logs[2], /unexpected pose "glitch"/);

  // 2. Real HTTP 302 redirect is refused by redirect: "error" and fails open
  const redirectSrv = createServer((req, res) => {
    res.writeHead(302, { location: "http://example.com/classify" });
    res.end();
  });
  await new Promise(ok => redirectSrv.listen(0, "127.0.0.1", ok));
  try {
    const rLogs = [];
    const rClassify = createPoseClassifier({ url: `http://127.0.0.1:${redirectSrv.address().port}/classify`, log: m => rLogs.push(m) });
    assert.equal(await rClassify("hi"), "neutral");
    assert.equal(rLogs.length, 1);
  } finally {
    redirectSrv.closeAllConnections();
    await new Promise(ok => redirectSrv.close(ok));
  }
});

test("held brake, UnknownRoom, PersonaMismatch, and EmptyText never call classifyPose", async () => {
  const hs = await startFakeHomeserver();
  try {
    let calls = 0;
    const classifyPose = async () => { calls++; return "happy"; };

    const brakedMouth = makeMouth(hs, { brake: async () => false, classifyPose });
    assert.equal((await brakedMouth.send({ requestId: "b1", persona: "eureka", roomAlias: ROOM_ALIAS, text: "hi" })).refusal, "Brake");
    assert.equal((await brakedMouth.openDirect({ requestId: "b2", persona: "eureka", userId: META, text: "hi" })).outcome, "Brake");

    const mouth = makeMouth(hs, { classifyPose });
    assert.equal((await mouth.send({ requestId: "u1", persona: "eureka", roomAlias: `#unknown:${HS}`, text: "hi" })).refusal, "UnknownRoom");
    assert.equal((await mouth.send({ requestId: "m1", persona: "other", roomAlias: ROOM_ALIAS, text: "hi" })).refusal, "PersonaMismatch");
    assert.equal((await mouth.send({ requestId: "e1", persona: "eureka", roomAlias: ROOM_ALIAS, text: "   " })).refusal, "EmptyText");
    assert.equal((await mouth.openDirect({ requestId: "dm-m", persona: "other", userId: META, text: "hi" })).outcome, "PersonaMismatch");
    assert.equal((await mouth.openDirect({ requestId: "dm-e", persona: "eureka", userId: META, text: "   " })).outcome, "EmptyText");

    assert.equal(calls, 0, "refused requests must not invoke classifyPose");
  } finally {
    await hs.close();
  }
});

test("end-to-end RUDP startChatEndpoint handles sendRequestV4 and openDirectRequestV2", async () => {
  const hs = await startFakeHomeserver();
  const poseServer = createServer((req, res) => {
    let raw = "";
    req.on("data", c => (raw += c));
    req.on("end", () => {
      const { text } = JSON.parse(raw);
      res.writeHead(200, { "content-type": "application/json" });
      res.end(JSON.stringify({ pose: text.includes("!") ? "happy" : "thinking", emotion: "joy", score: 0.85 }));
    });
  });
  await new Promise(ok => poseServer.listen(0, "127.0.0.1", ok));

  // Lightweight loopback UDP runtime shim matching CultNetRudpSocketTransportServer's surface
  const msgpack = {
    encode: v => Buffer.from(JSON.stringify(v, (_, x) => (x instanceof Uint8Array || x?.type === "Buffer" && Array.isArray(x?.data)) ? { __b64: Buffer.from(x.data ?? x).toString("base64") } : x), "utf8"),
    decode: b => JSON.parse(Buffer.from(b).toString("utf8"), (_, x) => x && typeof x === "object" && typeof x.__b64 === "string" ? Buffer.from(x.__b64, "base64") : x),
  };
  class UdpServerStub extends EventEmitter {
    constructor({ socket }) {
      super();
      this.socket = socket;
      this.peers = new Map();
      socket.on("message", (buf, rinfo) => {
        const key = `${rinfo.address}:${rinfo.port}`;
        let peer = this.peers.get(key);
        if (!peer) {
          peer = { address: rinfo.address, port: rinfo.port };
          this.peers.set(key, peer);
        }
        const packet = JSON.parse(buf.toString("utf8"));
        this.emit("frame", { peer, channelId: packet.channelId, payload: Buffer.from(packet.payload, "base64") });
      });
    }
    send(peer, channelId, payload) {
      this.socket.send(Buffer.from(JSON.stringify({ channelId, payload: Buffer.from(payload).toString("base64") })), peer.port, peer.address);
    }
    close() {
      try { this.socket.close(); } catch { /* already closed */ }
    }
  }
  const runtime = {
    msgpack,
    cultnet: {
      CultNetRudpSocketTransportServer: UdpServerStub,
      encodeCultNetMessageForWire: (message, schema) => ({ schema, message }),
      parseCultNetMessage: (wire, schema) => {
        assert.equal(wire.schema, schema);
        return wire.message;
      },
    },
  };

  const classifyPose = createPoseClassifier({ url: `http://127.0.0.1:${poseServer.address().port}/classify` });
  const mouth = makeMouth(hs, { classifyPose });
  const logs = [];
  let server;
  let client;
  try {
    server = await startChatEndpoint({ mouths: new Map([["eureka", mouth]]), runtime, port: 0, connectionKey: "k", runtimeId: "mouth-pose-test", log: l => logs.push(l) });

    client = dgram.createSocket("udp4");
    await new Promise(ok => client.bind(0, "127.0.0.1", ok));
    const replies = [];
    const waiters = [];
    client.on("message", buf => {
      const packet = JSON.parse(buf.toString("utf8"));
      const message = runtime.cultnet.parseCultNetMessage(msgpack.decode(Buffer.from(packet.payload, "base64")), "cultnet.schema.v0");
      replies.push(message.document);
      waiters.splice(0).forEach(w => w());
    });
    const nextReply = () => new Promise((ok, fail) => {
      const t = setTimeout(() => fail(new Error(`timed out waiting for RUDP reply; logs=${JSON.stringify(logs)}`)), 3000);
      waiters.push(() => { clearTimeout(t); ok(replies.at(-1)); });
    });
    const sendFrame = (kind, recordKey, tuple, agent = "eureka") => {
      const wire = msgpack.encode(runtime.cultnet.encodeCultNetMessageForWire(
        docs.envelope({ kind, recordKey, payload: msgpack.encode(tuple), sourceRuntimeId: "huginn", sourceAgentId: agent, sourceRole: "persona" }),
        "cultnet.schema.v0",
      ));
      client.send(Buffer.from(JSON.stringify({ channelId: "schema", payload: wire.toString("base64") })), server.address.port, "127.0.0.1");
    };

    // 1. sendRequestV4 with explicit signature pose
    let p = nextReply();
    sendFrame(docs.kinds.sendRequestV4, "sv4-1", docs.sendRequestV4Tuple({ requestId: "sv4-1", persona: "eureka", roomAlias: ROOM_ALIAS, text: "hi", pose: "glitch" }));
    let doc = await p;
    assert.equal(doc.schemaId, docs.kinds.sendReceiptV2);
    assert.equal(docs.parseSendReceiptV2(msgpack.decode(doc.payload)).refusal, null);
    assert.equal(hs.puts.at(-1).body[POSE_KEY], "glitch");

    // 2. sendRequestV4 with null pose -> classified
    p = nextReply();
    sendFrame(docs.kinds.sendRequestV4, "sv4-2", docs.sendRequestV4Tuple({ requestId: "sv4-2", persona: "eureka", roomAlias: ROOM_ALIAS, text: "great news!", pose: null }));
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.sendReceiptV2);
    assert.equal(hs.puts.at(-1).body[POSE_KEY], "happy");

    // 3. openDirectRequestV2 with null pose -> classified on raw text (no NOT_E2EE)
    p = nextReply();
    sendFrame(docs.kinds.openDirectRequestV2, "dmv2-1", docs.openDirectRequestV2Tuple({ requestId: "dmv2-1", persona: "eureka", userId: META, text: "quick question", pose: null }));
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.openDirectReceipt);
    assert.equal(docs.parseOpenDirectReceipt(msgpack.decode(doc.payload)).outcome, "Opened");
    assert.equal(hs.puts.at(-1).body[POSE_KEY], "thinking");

    // 4. openDirectRequestV2 with explicit pose
    p = nextReply();
    sendFrame(docs.kinds.openDirectRequestV2, "dmv2-2", docs.openDirectRequestV2Tuple({ requestId: "dmv2-2", persona: "eureka", userId: META, text: "second dm", pose: "hood-smug" }));
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.openDirectReceipt);
    assert.equal(docs.parseOpenDirectReceipt(msgpack.decode(doc.payload)).outcome, "InvitePending");

    // 5. UnknownPersona on sendRequestV4 and openDirectRequestV2
    p = nextReply();
    sendFrame(docs.kinds.sendRequestV4, "sv4-ghost", docs.sendRequestV4Tuple({ requestId: "sv4-ghost", persona: "ghost", roomAlias: ROOM_ALIAS, text: "hi", pose: "happy" }), "ghost");
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.sendReceiptV2);
    assert.equal(docs.parseSendReceiptV2(msgpack.decode(doc.payload)).refusal, "UnknownPersona");

    p = nextReply();
    sendFrame(docs.kinds.openDirectRequestV2, "dmv2-ghost", docs.openDirectRequestV2Tuple({ requestId: "dmv2-ghost", persona: "ghost", userId: META, text: "hi", pose: "happy" }), "ghost");
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.openDirectReceipt);
    assert.equal(docs.parseOpenDirectReceipt(msgpack.decode(doc.payload)).outcome, "UnknownPersona");
  } finally {
    server?.close();
    try { client?.close(); } catch { /* already closed */ }
    poseServer.closeAllConnections();
    await new Promise(ok => poseServer.close(ok));
    await hs.close();
  }
});
