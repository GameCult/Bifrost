import test from "node:test";
import assert from "node:assert/strict";
import dgram from "node:dgram";
import { EventEmitter } from "node:events";
import { createServer } from "node:http";
import * as docs from "../tools/persona-chat-documents.mjs";
import {
  bodyText,
  createMouth,
  createRoomGate,
  modMouthConfigsFromEnv,
  startChatEndpoint,
} from "../tools/persona-matrix-mouth.mjs";

const HS = "gamecult.test";
const VOID = `@void:${HS}`;
const EUREKA = `@eureka:${HS}`;
const META = `@meta:${HS}`;
const MOD_USER = `@humanmod:${HS}`;
const TROLL = `@troll:${HS}`;
const GUARDED = `@guarded:${HS}`;

const MEMES_ALIAS = `#memes:${HS}`;
const MEMES_ID = `!memes:${HS}`;
const OPERATOR_ALIAS = `#operator:${HS}`;
const OPERATOR_ID = `!operator:${HS}`;
const GENERAL_ALIAS = `#general:${HS}`;
const GENERAL_ID = `!general:${HS}`;
const DM_ID = `!dm1:${HS}`;

function memoryState() {
  const box = { value: null };
  return {
    box,
    load: async () => box.value,
    save: async v => { box.value = v; },
  };
}

async function startFakeHomeserver({
  selfId = VOID,
  joined = [MEMES_ID, OPERATOR_ID, GENERAL_ID, DM_ID],
  creator = META,
  additionalCreators = [],
  createAsFullEvent = false,
  powerLevels = { users: { [META]: 100, [MOD_USER]: 50, [VOID]: 50 }, users_default: 0 },
  failCreate = false,
  failPowerLevels = false,
  failAuditNotice = false,
  events = {},
  members = { [TROLL]: { membership: "join" }, [META]: { membership: "join" }, [MOD_USER]: { membership: "join" } },
  syncHandler = null,
} = {}) {
  const calls = [];
  const redactions = [];
  const kicks = [];
  const notices = [];
  const messages = [];
  const invitesAnswered = [];
  const presencePuts = [];
  let direct = { [TROLL]: [DM_ID] };
  let eventSeq = 0;

  const aliases = new Map([
    [MEMES_ALIAS, MEMES_ID],
    [OPERATOR_ALIAS, OPERATOR_ID],
    [GENERAL_ALIAS, GENERAL_ID],
  ]);

  const rooms = new Map([
    [MEMES_ID, {
      creator,
      create: createAsFullEvent
        ? { room_version: "12", ...(additionalCreators.length ? { additional_creators: additionalCreators } : {}) }
        : { creator, ...(additionalCreators.length ? { additional_creators: additionalCreators } : {}) },
      powerLevels,
      events: new Map(Object.entries(events)),
      members: new Map(Object.entries(members)),
    }],
    [OPERATOR_ID, {
      creator: META,
      create: { creator: META },
      powerLevels: { users: { [META]: 100 }, users_default: 0 },
      events: new Map(),
      members: new Map([[VOID, { membership: "join" }], [META, { membership: "join" }]]),
    }],
    [GENERAL_ID, {
      creator: META,
      create: { creator: META },
      powerLevels: { users: { [META]: 100 }, users_default: 0 },
      events: new Map(),
      members: new Map([[VOID, { membership: "join" }], [TROLL, { membership: "join" }]]),
    }],
    [DM_ID, {
      creator: VOID,
      create: { creator: VOID },
      powerLevels: { users: { [VOID]: 100 }, users_default: 0 },
      events: new Map(),
      members: new Map([[VOID, { membership: "join" }], [TROLL, { membership: "join" }]]),
    }],
  ]);

  const config = {
    failCreate,
    failPowerLevels,
    failAuditNotice,
    forceContentOnlyCreate: false,
    joined: [...joined],
    eventStatusOverride: null,
    redactStatusOverride: null,
    kickStatusOverride: null,
    memberStatusOverride: null,
  };

  const server = createServer((req, res) => {
    let raw = "";
    req.on("data", c => (raw += c));
    req.on("end", () => {
      const url = new URL(req.url, "http://127.0.0.1");
      const path = decodeURIComponent(url.pathname).replace("/_matrix/client/v3", "");
      const body = raw ? JSON.parse(raw) : null;
      calls.push({ method: req.method, path, search: url.search, body });
      const reply = (status, json) => {
        res.writeHead(status, { "content-type": "application/json" });
        res.end(JSON.stringify(json));
      };

      if (path === "/account/whoami") return reply(200, { user_id: selfId });
      if (path === "/joined_rooms") return reply(200, { joined_rooms: config.joined });
      if (path.startsWith("/directory/room/")) {
        const alias = path.slice("/directory/room/".length);
        const roomId = aliases.get(alias);
        return roomId ? reply(200, { room_id: roomId }) : reply(404, { errcode: "M_NOT_FOUND" });
      }
      if (path.includes("/account_data/m.direct")) {
        if (req.method === "PUT") { direct = body; return reply(200, {}); }
        return reply(200, direct);
      }
      if (req.method === "PUT" && path.startsWith("/presence/")) {
        presencePuts.push({ path, body });
        return reply(200, {});
      }
      if (req.method === "GET" && path === "/sync") {
        const since = url.searchParams.get("since");
        const setPresence = url.searchParams.get("set_presence");
        if (syncHandler) return reply(200, syncHandler({ since, setPresence }));
        return reply(200, { next_batch: since === null ? "b0" : "b1", rooms: { join: {}, invite: {} } });
      }
      if (path.startsWith("/profile/")) {
        return reply(200, { displayname: path.slice("/profile/".length) });
      }
      if (req.method === "POST" && path === "/createRoom") {
        const id = `!dm-new-${++eventSeq}:${HS}`;
        rooms.set(id, {
          create: { creator: selfId, ...body?.creation_content },
          powerLevels: { users: { [selfId]: 100 }, users_default: 0 },
          events: new Map(),
          members: new Map([[selfId, { membership: "join" }]]),
        });
        config.joined.push(id);
        return reply(200, { room_id: id });
      }

      const inviteMatch = path.match(/^\/rooms\/([^/]+)\/invite$/);
      if (inviteMatch && req.method === "POST") {
        const r = rooms.get(inviteMatch[1]);
        r?.members.set(body.user_id, { membership: "invite" });
        return reply(200, {});
      }
      const joinLeaveMatch = path.match(/^\/(join|rooms\/[^/]+\/leave)(?:\/(.+))?$/);
      if (joinLeaveMatch && req.method === "POST") {
        invitesAnswered.push(path);
        return reply(200, {});
      }

      const createStateMatch = path.match(/^\/rooms\/([^/]+)\/state\/m\.room\.create\/?$/);
      if (createStateMatch && req.method === "GET") {
        if (config.failCreate) return reply(typeof config.failCreate === "number" ? config.failCreate : 500, { errcode: "M_UNKNOWN" });
        const r = rooms.get(createStateMatch[1]);
        if (!r) return reply(404, { errcode: "M_NOT_FOUND" });
        if (url.searchParams.get("format") === "event" && !config.forceContentOnlyCreate) {
          return reply(200, { type: "m.room.create", state_key: "", sender: r.creator, content: r.create });
        }
        return reply(200, r.create);
      }
      const plStateMatch = path.match(/^\/rooms\/([^/]+)\/state\/m\.room\.power_levels$/);
      if (plStateMatch && req.method === "GET") {
        if (config.failPowerLevels) return reply(typeof config.failPowerLevels === "number" ? config.failPowerLevels : 500, { errcode: "M_UNKNOWN" });
        const r = rooms.get(plStateMatch[1]);
        return r ? reply(200, r.powerLevels) : reply(404, { errcode: "M_NOT_FOUND" });
      }
      const memberStateMatch = path.match(/^\/rooms\/([^/]+)\/state\/m\.room\.member\/(.+)$/);
      if (memberStateMatch && req.method === "GET") {
        if (config.memberStatusOverride) return reply(config.memberStatusOverride, { errcode: "M_FORBIDDEN" });
        const r = rooms.get(memberStateMatch[1]);
        const m = r?.members.get(memberStateMatch[2]);
        return m ? reply(200, m) : reply(404, { errcode: "M_NOT_FOUND" });
      }
      const fullStateMatch = path.match(/^\/rooms\/([^/]+)\/state$/);
      if (fullStateMatch && req.method === "GET") {
        const r = rooms.get(fullStateMatch[1]);
        if (!r) return reply(404, { errcode: "M_NOT_FOUND" });
        const out = [{ type: "m.room.create", state_key: "", content: r.create }];
        for (const [uid, m] of r.members) out.push({ type: "m.room.member", state_key: uid, content: m });
        return reply(200, out);
      }

      const eventMatch = path.match(/^\/rooms\/([^/]+)\/event\/(.+)$/);
      if (eventMatch && req.method === "GET") {
        if (config.eventStatusOverride) return reply(config.eventStatusOverride, { errcode: "M_ERR" });
        const r = rooms.get(eventMatch[1]);
        const ev = r?.events.get(eventMatch[2]);
        return ev ? reply(200, ev) : reply(404, { errcode: "M_NOT_FOUND" });
      }
      const redactMatch = path.match(/^\/rooms\/([^/]+)\/redact\/([^/]+)\/(.+)$/);
      if (redactMatch && req.method === "PUT") {
        if (config.redactStatusOverride) return reply(config.redactStatusOverride, { errcode: "M_FORBIDDEN" });
        const redactionEventId = `$red-${++eventSeq}`;
        redactions.push({ roomId: redactMatch[1], eventId: redactMatch[2], txnId: redactMatch[3], body, redactionEventId });
        return reply(200, { event_id: redactionEventId });
      }
      const kickMatch = path.match(/^\/rooms\/([^/]+)\/kick$/);
      if (kickMatch && req.method === "POST") {
        if (config.kickStatusOverride) return reply(config.kickStatusOverride, { errcode: "M_FORBIDDEN" });
        kicks.push({ roomId: kickMatch[1], body });
        return reply(200, {});
      }
      const sendMatch = path.match(/^\/rooms\/([^/]+)\/send\/m\.room\.message\/(.+)$/);
      if (sendMatch && req.method === "PUT") {
        const roomId = sendMatch[1];
        const txnId = sendMatch[2];
        if (roomId === OPERATOR_ID && body?.msgtype === "m.notice" && config.failAuditNotice) {
          return reply(500, { errcode: "M_UNKNOWN" });
        }
        const eventId = `$sent-${++eventSeq}`;
        if (body?.msgtype === "m.notice") notices.push({ roomId, txnId, body, eventId });
        else messages.push({ roomId, txnId, body, eventId });
        return reply(200, { event_id: eventId });
      }
      const msgMatch = path.match(/^\/rooms\/([^/]+)\/messages$/);
      if (msgMatch && req.method === "GET") {
        const r = rooms.get(msgMatch[1]);
        return reply(200, { chunk: [...(r?.events.values() ?? [])].reverse() });
      }
      return reply(404, { errcode: "M_NOT_FOUND" });
    });
  });

  await new Promise(ok => server.listen(0, "127.0.0.1", ok));
  return {
    url: `http://127.0.0.1:${server.address().port}`,
    calls,
    redactions,
    kicks,
    notices,
    messages,
    invitesAnswered,
    presencePuts,
    rooms,
    config,
    close: () => { server.closeAllConnections(); return new Promise(ok => server.close(ok)); },
  };
}

function makeModMouth(hs, extra = {}) {
  return createMouth({
    persona: "void-mod",
    homeserver: hs.url,
    serverName: HS,
    rooms: [MEMES_ALIAS],
    token: "tok-void",
    state: memoryState(),
    brake: async () => true,
    syncTimeoutMs: 1,
    managePresence: false,
    acceptInvites: false,
    listenDirect: false,
    auditRoom: OPERATOR_ALIAS,
    modAllowedRooms: [MEMES_ALIAS],
    protectedUsers: [GUARDED],
    isServed: async id => id === VOID || id === EUREKA,
    ...extra,
  });
}

test("wire documents: redact & kick requests/receipts round-trip and enforce invariants", () => {
  assert.equal(docs.kinds.redactRequest, "gamecult.persona.chat_redact_request.v1");
  assert.equal(docs.kinds.redactReceipt, "gamecult.persona.chat_redact_receipt.v1");
  assert.equal(docs.kinds.kickRequest, "gamecult.persona.chat_kick_request.v1");
  assert.equal(docs.kinds.kickReceipt, "gamecult.persona.chat_kick_receipt.v1");
  assert.equal(docs.maxReasonBytes, 500);
  assert.ok(Object.isFrozen(docs.redactOutcomes));
  assert.ok(Object.isFrozen(docs.kickOutcomes));

  const rReq = { requestId: "rr1", persona: "void-mod", room: MEMES_ALIAS, eventId: "$ev1", reason: "phishing link" };
  const rTuple = docs.redactRequestTuple(rReq);
  assert.equal(rTuple.length, 5);
  assert.deepEqual(docs.parseRedactRequest(rTuple), rReq);

  const rOk = { requestId: "rr1", outcome: "Redacted", roomId: MEMES_ID, eventId: "$ev1", auditEventId: "$aud1" };
  assert.deepEqual(docs.parseRedactReceipt(docs.redactReceiptTuple(rOk)), rOk);
  const rNoAudit = { requestId: "rr1", outcome: "Redacted", roomId: MEMES_ID, eventId: "$ev1", auditEventId: null };
  assert.deepEqual(docs.parseRedactReceipt(docs.redactReceiptTuple(rNoAudit)), rNoAudit);
  const rAlready = { requestId: "rr1", outcome: "AlreadyRedacted", roomId: MEMES_ID, eventId: "$ev1", auditEventId: null };
  assert.deepEqual(docs.parseRedactReceipt(docs.redactReceiptTuple(rAlready)), rAlready);
  const rRefused = { requestId: "rr1", outcome: "Brake", roomId: null, eventId: null, auditEventId: null };
  assert.deepEqual(docs.parseRedactReceipt(docs.redactReceiptTuple(rRefused)), rRefused);

  assert.throws(() => docs.redactReceiptTuple({ requestId: "rr1", outcome: "Redacted", roomId: null, eventId: "$ev1", auditEventId: null }));
  assert.throws(() => docs.redactReceiptTuple({ requestId: "rr1", outcome: "Redacted", roomId: MEMES_ID, eventId: null, auditEventId: null }));
  assert.throws(() => docs.redactReceiptTuple({ requestId: "rr1", outcome: "AlreadyRedacted", roomId: null, eventId: "$ev1", auditEventId: null }));
  assert.throws(() => docs.redactReceiptTuple({ requestId: "rr1", outcome: "AlreadyRedacted", roomId: MEMES_ID, eventId: "$ev1", auditEventId: "$aud1" }));
  assert.throws(() => docs.redactReceiptTuple({ requestId: "rr1", outcome: "Brake", roomId: MEMES_ID, eventId: null, auditEventId: null }));
  assert.throws(() => docs.redactReceiptTuple({ requestId: "rr1", outcome: "Brake", roomId: null, eventId: null, auditEventId: "$aud1" }));
  assert.throws(() => docs.parseRedactReceipt(["rr1", "Unknown", null, null, null]));

  const kReq = { requestId: "kr1", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "spamming" };
  const kTuple = docs.kickRequestTuple(kReq);
  assert.equal(kTuple.length, 5);
  assert.deepEqual(docs.parseKickRequest(kTuple), kReq);

  const kOk = { requestId: "kr1", outcome: "Kicked", roomId: MEMES_ID, auditEventId: "$aud2" };
  assert.deepEqual(docs.parseKickReceipt(docs.kickReceiptTuple(kOk)), kOk);
  const kNoAudit = { requestId: "kr1", outcome: "Kicked", roomId: MEMES_ID, auditEventId: null };
  assert.deepEqual(docs.parseKickReceipt(docs.kickReceiptTuple(kNoAudit)), kNoAudit);
  const kRefused = { requestId: "kr1", outcome: "NotInRoom", roomId: null, auditEventId: null };
  assert.deepEqual(docs.parseKickReceipt(docs.kickReceiptTuple(kRefused)), kRefused);

  assert.throws(() => docs.kickReceiptTuple({ requestId: "kr1", outcome: "Kicked", roomId: null, auditEventId: null }));
  assert.throws(() => docs.kickReceiptTuple({ requestId: "kr1", outcome: "NotInRoom", roomId: MEMES_ID, auditEventId: null }));
  assert.throws(() => docs.kickReceiptTuple({ requestId: "kr1", outcome: "NotInRoom", roomId: null, auditEventId: "$aud2" }));
  assert.throws(() => docs.parseKickReceipt(["kr1", "Unknown", null, null]));

  // Bounds on room, eventId, userId, reason (empty reason & malformed userId stay parseable for RUDP EmptyReason/NotInRoom receipts)
  assert.throws(() => docs.redactRequestTuple({ ...rReq, room: "x".repeat(256) }));
  assert.throws(() => docs.redactRequestTuple({ ...rReq, eventId: "x".repeat(256) }));
  assert.throws(() => docs.redactRequestTuple({ ...rReq, reason: "x".repeat(501) }));
  assert.throws(() => docs.redactRequestTuple({ ...rReq, reason: "é".repeat(251) }));
  assert.throws(() => docs.redactRequestTuple({ ...rReq, reason: 123 }));
  assert.deepEqual(docs.parseRedactRequest(docs.redactRequestTuple({ ...rReq, reason: "   " })).reason, "   ");
  assert.deepEqual(docs.parseKickRequest(docs.kickRequestTuple({ ...kReq, userId: "not-a-user", reason: "" })), { ...kReq, userId: "not-a-user", reason: "" });
  assert.throws(() => docs.kickRequestTuple({ ...kReq, userId: "x".repeat(256) }));
  assert.throws(() => docs.kickRequestTuple({ ...kReq, reason: "x".repeat(501) }));
});

test("bodyText extracts hidden non-matrix.to http(s) links from formatted_body with all bypass defenses", () => {
  const hidden = bodyText({
    body: "totally normal meme",
    formatted_body: '<mx-reply><blockquote><a href="https://quoted.example/ignore">quote</a></blockquote></mx-reply>totally <a href="https://evil.example/phish">normal</a> <a href="https://matrix.to/#/@meta:gamecult.test">meta</a> meme',
    "m.relates_to": { "m.in_reply_to": { event_id: "$parent" } },
  }, 4000);
  assert.equal(hidden, "totally normal meme [links: https://evil.example/phish]");

  const verbatim = bodyText({
    body: "check https://safe.example/ok",
    formatted_body: '<a href="https://safe.example/ok">link</a> and <a href="http://hidden.example/two">two</a>',
  }, 4000);
  assert.equal(verbatim, "check https://safe.example/ok [links: http://hidden.example/two]");

  const none = bodyText({
    body: "just text https://already.example/1",
    formatted_body: '<a href="https://already.example/1">here</a> <a href="https://matrix.to/#/@void:gamecult.test">void</a> <a href="javascript:alert(1)">js</a>',
  }, 4000);
  assert.equal(none, "just text https://already.example/1");

  // Long body still surfaces hidden link within maxBytes
  const bounded = bodyText({
    body: "a".repeat(200),
    formatted_body: '<a href="https://evil.example/cut">x</a>',
  }, 80);
  assert.ok(Buffer.byteLength(bounded, "utf8") <= 80);
  assert.ok(bounded.includes("[links: https://evil.example/cut]"));

  // (1) data-href must not swallow href; (2) HTML entities decoded before URL/matrix.to/body checks;
  // (3) unquoted href; (4) quoted > inside preceding attribute
  const bypassed = bodyText({
    body: "look https://already.example/?a=1&b=2",
    formatted_body: [
      '<a data-href="javascript:x" href="https://evil.example/data-attr">1</a>',
      '<a href="https&#x3a;//evil.example/ent?a=1&amp;b=2">2</a>',
      '<a href="https://already.example/?a=1&amp;b=2">3</a>',
      '<a href="https://matrix.to&#x2f;#/@meta:gamecult.test">4</a>',
      '<a href=https://evil.example/unquoted class=x>5</a>',
      '<a title="a>b" href="https://evil.example/quoted-gt">6</a>',
    ].join(" "),
  }, 4000);
  assert.equal(
    bypassed,
    "look https://already.example/?a=1&b=2 [links: https://evil.example/data-attr, https://evil.example/ent?a=1&b=2, https://evil.example/unquoted, https://evil.example/quoted-gt]",
  );

  // (5) suffixBytes >= maxBytes preserves [links: ...] prefix instead of dropping it
  const tight = bodyText({
    body: "innocent looking prefix text",
    formatted_body: '<a href="https://evil.example/very/long/phishing/path/payload">click</a>',
  }, 42);
  assert.ok(Buffer.byteLength(tight, "utf8") <= 42);
  assert.ok(tight.startsWith("[links: https://evil.example/"), `expected [links: prefix, got: ${tight}`);

  // (6) <mx-reply> only stripped when m.relates_to.m.in_reply_to is present, and nested <mx-reply> stripped completely
  const fakeReply = bodyText({
    body: "not actually a reply",
    formatted_body: '<mx-reply><a href="https://evil.example/in-fake-reply">trap</a></mx-reply>not actually a reply',
  }, 4000);
  assert.equal(fakeReply, "not actually a reply [links: https://evil.example/in-fake-reply]");

  const nestedReply = bodyText({
    body: "my real reply",
    formatted_body: '<mx-reply><mx-reply><a href="https://quoted.example/inner">inner</a></mx-reply><a href="https://quoted.example/outer">outer</a></mx-reply>my real reply <a href="https://evil.example/real-link">x</a>',
    "m.relates_to": { "m.in_reply_to": { event_id: "$parent" } },
  }, 4000);
  assert.equal(nestedReply, "my real reply [links: https://evil.example/real-link]");

  // Unclosed <mx-reply> on a real reply must not swallow trailing HTML links
  const unclosedReply = bodyText({
    body: "reply with unclosed tag",
    formatted_body: '<mx-reply><a href="https://quoted.example/q">q</a></mx-reply><mx-reply><a href="https://evil.example/unclosed">click</a>',
    "m.relates_to": { "m.in_reply_to": { event_id: "$parent" } },
  }, 4000);
  assert.equal(unclosedReply, "reply with unclosed tag [links: https://evil.example/unclosed]");

  // HTML5 slash attribute separator <a/href="...">
  const slashAttr = bodyText({
    body: "slash separator",
    formatted_body: '<a/href="https://evil.example/slash">click</a> <aside href="https://ignored.example/aside">ok</aside>',
  }, 4000);
  assert.equal(slashAttr, "slash separator [links: https://evil.example/slash]");
});

test("redact happy paths (message, reaction, sticker) + #operator m.notice audit receipts + zero /ban calls", async () => {
  const hs = await startFakeHomeserver({
    events: {
      "$m1": { type: "m.room.message", event_id: "$m1", room_id: MEMES_ID, sender: TROLL, content: { msgtype: "m.text", body: "spam" } },
      "$r1": { type: "m.reaction", event_id: "$r1", room_id: MEMES_ID, sender: TROLL, content: {} },
      "$s1": { type: "m.sticker", event_id: "$s1", room_id: MEMES_ID, sender: TROLL, content: {} },
    },
  });
  try {
    const mouth = makeModMouth(hs);
    const res1 = await mouth.redact({ requestId: "req-1", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m1", reason: "line 1\nline 2" });
    assert.equal(res1.outcome, "Redacted");
    assert.equal(res1.roomId, MEMES_ID);
    assert.equal(res1.eventId, "$m1");
    assert.ok(res1.auditEventId);
    assert.equal(hs.redactions[0].body.reason, "line 1\nline 2");
    assert.equal(hs.notices.length, 1);
    assert.equal(hs.notices[0].roomId, OPERATOR_ID);
    assert.equal(hs.notices[0].txnId, "audit-req-1");
    assert.equal(hs.notices[0].body.msgtype, "m.notice");
    assert.ok(!hs.notices[0].body.body.includes("\n"), "audit notice must be single-line");
    assert.equal(hs.notices[0].body.body, `[mod] redact in ${MEMES_ALIAS} event=$m1 author=${TROLL} redaction=${hs.redactions[0].redactionEventId} reason="line 1 line 2"`);

    const res2 = await mouth.redact({ requestId: "req-2", persona: "void-mod", room: MEMES_ID, eventId: "$r1", reason: "bad reaction" });
    assert.equal(res2.outcome, "Redacted");
    const res3 = await mouth.redact({ requestId: "req-3", persona: "void-mod", room: MEMES_ALIAS, eventId: "$s1", reason: "bad sticker" });
    assert.equal(res3.outcome, "Redacted");

    // Scrubs U+2028, U+2029, U+0085, and U+202E bidi override from #operator audit notices
    const dirtyReason = "spam\u2028next\u2029para\u0085ctrl\u202Ebypass";
    const res4 = await mouth.redact({ requestId: "req-4", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m1", reason: dirtyReason });
    assert.equal(res4.outcome, "Redacted");
    assert.equal(hs.notices.at(-1).body.body, `[mod] redact in ${MEMES_ALIAS} event=$m1 author=${TROLL} redaction=${hs.redactions.at(-1).redactionEventId} reason="spam next paractrlbypass"`);

    assert.ok(hs.calls.every(c => !c.path.includes("/ban")), "zero /ban calls anywhere");
  } finally { await hs.close(); }
});

test("kick happy paths (joined and invited) + audit scrubbing + audit notice failure + unconfigured auditRoom log", async () => {
  const hs = await startFakeHomeserver({
    events: {
      "$m1": { type: "m.room.message", event_id: "$m1", room_id: MEMES_ID, sender: TROLL, content: { body: "spam" } },
    },
    members: {
      [TROLL]: { membership: "join" },
      [`@invited:${HS}`]: { membership: "invite" },
    },
  });
  try {
    const logs = [];
    const mouth = makeModMouth(hs, { log: l => logs.push(l) });

    const k1 = await mouth.kick({ requestId: "k-1", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "  repeated\u2028spam\u202E!  " });
    assert.equal(k1.outcome, "Kicked");
    assert.equal(k1.roomId, MEMES_ID);
    assert.ok(k1.auditEventId);
    assert.deepEqual(hs.kicks[0], { roomId: MEMES_ID, body: { user_id: TROLL, reason: "repeated\u2028spam\u202E!" } });
    assert.equal(hs.notices[0].txnId, "audit-k-1");
    assert.equal(hs.notices[0].body.body, `[mod] kick ${TROLL} in ${MEMES_ALIAS} reason="repeated spam!"`);

    const k2 = await mouth.kick({ requestId: "k-2", persona: "void-mod", room: MEMES_ID, userId: `@invited:${HS}`, reason: "revoke invite" });
    assert.equal(k2.outcome, "Kicked");

    // Audit notice failure still returns Redacted / Kicked with auditEventId: null
    hs.config.failAuditNotice = true;
    const rFail = await mouth.redact({ requestId: "r-aud-fail", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m1", reason: "bad" });
    assert.equal(rFail.outcome, "Redacted");
    assert.equal(rFail.auditEventId, null);
    const kFail = await mouth.kick({ requestId: "k-aud-fail", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "bad" });
    assert.equal(kFail.outcome, "Kicked");
    assert.equal(kFail.auditEventId, null);
    assert.ok(logs.some(l => l.includes("mod audit notice failed")));
    assert.ok(logs.every(l => !l.includes("tok-void")));

    // Unconfigured auditRoom logs explicitly
    const noAuditLogs = [];
    const noAuditMouth = makeModMouth(hs, { auditRoom: null, log: l => noAuditLogs.push(l) });
    const kNoAud = await noAuditMouth.kick({ requestId: "k-no-aud", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "clean" });
    assert.equal(kNoAud.outcome, "Kicked");
    assert.equal(kNoAud.auditEventId, null);
    assert.ok(noAuditLogs.some(l => l.includes("mod audit skipped: auditRoom not configured")));

    assert.ok(hs.calls.every(c => !c.path.includes("/ban")), "zero /ban calls anywhere");
  } finally { await hs.close(); }
});

test("redact outcomes: AlreadyRedacted (with roomId/eventId), ProtectedEvent, EventNotFound (incl. missing room_id), Forbidden, RedactFailed, EmptyReason, PersonaMismatch", async () => {
  const hs = await startFakeHomeserver({
    events: {
      "$already": { type: "m.room.message", event_id: "$already", room_id: MEMES_ID, sender: TROLL, content: {}, unsigned: { redacted_because: { event_id: "$x" } } },
      "$state": { type: "m.room.name", state_key: "", event_id: "$state", room_id: MEMES_ID, sender: TROLL, content: { name: "x" } },
      "$topic": { type: "m.room.topic", event_id: "$topic", room_id: MEMES_ID, sender: TROLL, content: { topic: "x" } },
      "$wrongRoom": { type: "m.room.message", event_id: "$wrongRoom", room_id: GENERAL_ID, sender: TROLL, content: { body: "x" } },
      "$missingRoom": { type: "m.room.message", event_id: "$missingRoom", sender: TROLL, content: { body: "x" } },
      "$ok": { type: "m.room.message", event_id: "$ok", room_id: MEMES_ID, sender: TROLL, content: { body: "x" } },
    },
  });
  try {
    const mouth = makeModMouth(hs);
    assert.equal((await mouth.redact({ requestId: "1", persona: "other", room: MEMES_ALIAS, eventId: "$ok", reason: "r" })).outcome, "PersonaMismatch");
    assert.equal((await mouth.redact({ requestId: "2", persona: "void-mod", room: MEMES_ALIAS, eventId: "$ok", reason: "  " })).outcome, "EmptyReason");
    assert.equal((await mouth.redact({ requestId: "3", persona: "void-mod", room: MEMES_ALIAS, eventId: "bad-id", reason: "r" })).outcome, "EventNotFound");
    assert.equal((await mouth.redact({ requestId: "4", persona: "void-mod", room: MEMES_ALIAS, eventId: "$missing", reason: "r" })).outcome, "EventNotFound");
    assert.equal((await mouth.redact({ requestId: "5", persona: "void-mod", room: MEMES_ALIAS, eventId: "$wrongRoom", reason: "r" })).outcome, "EventNotFound");
    assert.equal((await mouth.redact({ requestId: "5b", persona: "void-mod", room: MEMES_ALIAS, eventId: "$missingRoom", reason: "r" })).outcome, "EventNotFound");
    assert.deepEqual(
      await mouth.redact({ requestId: "6", persona: "void-mod", room: MEMES_ALIAS, eventId: "$already", reason: "r" }),
      { requestId: "6", outcome: "AlreadyRedacted", roomId: MEMES_ID, eventId: "$already", auditEventId: null },
    );
    assert.equal((await mouth.redact({ requestId: "7", persona: "void-mod", room: MEMES_ALIAS, eventId: "$state", reason: "r" })).outcome, "ProtectedEvent");
    assert.equal((await mouth.redact({ requestId: "8", persona: "void-mod", room: MEMES_ALIAS, eventId: "$topic", reason: "r" })).outcome, "ProtectedEvent");

    hs.config.eventStatusOverride = 403;
    assert.equal((await mouth.redact({ requestId: "9", persona: "void-mod", room: MEMES_ALIAS, eventId: "$ok", reason: "r" })).outcome, "Forbidden");
    hs.config.eventStatusOverride = 500;
    assert.equal((await mouth.redact({ requestId: "10", persona: "void-mod", room: MEMES_ALIAS, eventId: "$ok", reason: "r" })).outcome, "RedactFailed");
    hs.config.eventStatusOverride = null;

    hs.config.redactStatusOverride = 403;
    assert.equal((await mouth.redact({ requestId: "11", persona: "void-mod", room: MEMES_ALIAS, eventId: "$ok", reason: "r" })).outcome, "Forbidden");
    hs.config.redactStatusOverride = 500;
    assert.equal((await mouth.redact({ requestId: "12", persona: "void-mod", room: MEMES_ALIAS, eventId: "$ok", reason: "r" })).outcome, "RedactFailed");
    assert.equal(hs.redactions.length, 0);
  } finally { await hs.close(); }
});

test("ProtectedUser guard: protected list, self, peer Minds, PL >= 50, room creators, and fail-closed on state read failures", async () => {
  const CREATOR = `@creator:${HS}`;
  const CO_CREATOR = `@cocreator:${HS}`;
  const SENDER_CREATOR = `@v12creator:${HS}`;
  const PL50 = `@mod50:${HS}`;
  const DEFAULT_HIGH = `@anyone:${HS}`;

  const hs = await startFakeHomeserver({
    creator: CREATOR,
    additionalCreators: [CO_CREATOR],
    powerLevels: { users: { [PL50]: 50 }, users_default: 0 },
    events: {
      "$self": { type: "m.room.message", event_id: "$self", room_id: MEMES_ID, sender: VOID, content: { body: "x" } },
      "$peer": { type: "m.room.message", event_id: "$peer", room_id: MEMES_ID, sender: EUREKA, content: { body: "x" } },
      "$guarded": { type: "m.room.message", event_id: "$guarded", room_id: MEMES_ID, sender: GUARDED, content: { body: "x" } },
      "$creator": { type: "m.room.message", event_id: "$creator", room_id: MEMES_ID, sender: CREATOR, content: { body: "x" } },
      "$cocreator": { type: "m.room.message", event_id: "$cocreator", room_id: MEMES_ID, sender: CO_CREATOR, content: { body: "x" } },
      "$pl50": { type: "m.room.message", event_id: "$pl50", room_id: MEMES_ID, sender: PL50, content: { body: "x" } },
      "$troll": { type: "m.room.message", event_id: "$troll", room_id: MEMES_ID, sender: TROLL, content: { body: "x" } },
    },
    members: {
      [VOID]: { membership: "join" },
      [EUREKA]: { membership: "join" },
      [GUARDED]: { membership: "join" },
      [CREATOR]: { membership: "join" },
      [CO_CREATOR]: { membership: "join" },
      [PL50]: { membership: "join" },
      [TROLL]: { membership: "join" },
      [DEFAULT_HIGH]: { membership: "join" },
    },
  });
  try {
    const mouth = makeModMouth(hs);
    for (const [evId, uid] of [
      ["$self", VOID],
      ["$peer", EUREKA],
      ["$guarded", GUARDED],
      ["$creator", CREATOR],
      ["$cocreator", CO_CREATOR],
      ["$pl50", PL50],
    ]) {
      assert.equal((await mouth.redact({ requestId: `r-${evId}`, persona: "void-mod", room: MEMES_ALIAS, eventId: evId, reason: "test" })).outcome, "ProtectedUser");
      assert.equal((await mouth.kick({ requestId: `k-${uid}`, persona: "void-mod", room: MEMES_ALIAS, userId: uid, reason: "test" })).outcome, "ProtectedUser");
    }

    // Fail-closed when m.room.power_levels fails
    hs.config.failPowerLevels = 500;
    assert.equal((await mouth.redact({ requestId: "r-pl-fail", persona: "void-mod", room: MEMES_ALIAS, eventId: "$troll", reason: "test" })).outcome, "ProtectedUser");
    assert.equal((await mouth.kick({ requestId: "k-pl-fail", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "test" })).outcome, "ProtectedUser");
    hs.config.failPowerLevels = false;

    // Fail-closed when m.room.create fails
    hs.config.failCreate = 404;
    assert.equal((await mouth.redact({ requestId: "r-cr-fail", persona: "void-mod", room: MEMES_ALIAS, eventId: "$troll", reason: "test" })).outcome, "ProtectedUser");
    assert.equal((await mouth.kick({ requestId: "k-cr-fail", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "test" })).outcome, "ProtectedUser");
    hs.config.failCreate = false;

    // users_default >= 50 protects everyone
    hs.rooms.get(MEMES_ID).powerLevels = { users: {}, users_default: 50 };
    assert.equal((await mouth.kick({ requestId: "k-def-50", persona: "void-mod", room: MEMES_ALIAS, userId: DEFAULT_HIGH, reason: "test" })).outcome, "ProtectedUser");
    hs.rooms.get(MEMES_ID).powerLevels = { users: { [PL50]: 50 }, users_default: 0 };

    // Room v12 primary creator (absent from content.creator, additional_creators, power_levels.users, and protectedUsers)
    const v12Room = hs.rooms.get(MEMES_ID);
    v12Room.creator = SENDER_CREATOR;
    v12Room.create = { room_version: "12" };
    v12Room.events.set("$v12creator", { type: "m.room.message", event_id: "$v12creator", room_id: MEMES_ID, sender: SENDER_CREATOR, content: { body: "x" } });
    assert.equal((await mouth.redact({ requestId: "r-v12", persona: "void-mod", room: MEMES_ALIAS, eventId: "$v12creator", reason: "test" })).outcome, "ProtectedUser");
    assert.equal((await mouth.kick({ requestId: "k-v12", persona: "void-mod", room: MEMES_ALIAS, userId: SENDER_CREATOR, reason: "test" })).outcome, "ProtectedUser");

    // Stripped/content-only response (missing ?format=event full event wrapper) fails closed even for normal user
    hs.config.forceContentOnlyCreate = true;
    assert.equal((await mouth.redact({ requestId: "r-v12-strip", persona: "void-mod", room: MEMES_ALIAS, eventId: "$troll", reason: "test" })).outcome, "ProtectedUser");
    assert.equal((await mouth.kick({ requestId: "k-v12-strip", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "test" })).outcome, "ProtectedUser");
    hs.config.forceContentOnlyCreate = false;

    assert.equal(hs.redactions.length, 0);
    assert.equal(hs.kicks.length, 0);
  } finally { await hs.close(); }
});

test("RoomNotAllowed (#operator, DM, unlisted room, non-mod steward mouth), NotInRoom, Forbidden, KickFailed", async () => {
  const hs = await startFakeHomeserver({
    events: { "$m1": { type: "m.room.message", event_id: "$m1", room_id: MEMES_ID, sender: TROLL, content: { body: "x" } } },
    members: {
      [TROLL]: { membership: "join" },
      [`@left:${HS}`]: { membership: "leave" },
    },
  });
  try {
    const modMouth = makeModMouth(hs);
    const stewardMouth = createMouth({
      persona: "eureka",
      homeserver: hs.url,
      serverName: HS,
      rooms: [MEMES_ALIAS],
      token: "tok-eureka",
      state: memoryState(),
      brake: async () => true,
      syncTimeoutMs: 1,
    });

    // Non-mod steward mouth structurally refuses before any Matrix call
    assert.equal((await stewardMouth.redact({ requestId: "s1", persona: "eureka", room: MEMES_ALIAS, eventId: "$m1", reason: "r" })).outcome, "RoomNotAllowed");
    assert.equal((await stewardMouth.kick({ requestId: "s2", persona: "eureka", room: MEMES_ALIAS, userId: TROLL, reason: "r" })).outcome, "RoomNotAllowed");
    assert.equal(hs.calls.length, 0);

    // #operator, DM, unlisted rooms refused with RoomNotAllowed
    for (const room of [OPERATOR_ALIAS, OPERATOR_ID, DM_ID, GENERAL_ALIAS, GENERAL_ID, "!unknown:gamecult.test"]) {
      assert.equal((await modMouth.redact({ requestId: `rr-${room}`, persona: "void-mod", room, eventId: "$m1", reason: "r" })).outcome, "RoomNotAllowed");
      assert.equal((await modMouth.kick({ requestId: `kr-${room}`, persona: "void-mod", room, userId: TROLL, reason: "r" })).outcome, "RoomNotAllowed");
    }

    // NotInRoom cases
    assert.equal((await modMouth.kick({ requestId: "n1", persona: "void-mod", room: MEMES_ALIAS, userId: "invalid-user", reason: "r" })).outcome, "NotInRoom");
    assert.equal((await modMouth.kick({ requestId: "n2", persona: "void-mod", room: MEMES_ALIAS, userId: `@absent:${HS}`, reason: "r" })).outcome, "NotInRoom");
    assert.equal((await modMouth.kick({ requestId: "n3", persona: "void-mod", room: MEMES_ALIAS, userId: `@left:${HS}`, reason: "r" })).outcome, "NotInRoom");

    hs.config.kickStatusOverride = 403;
    assert.equal((await modMouth.kick({ requestId: "kf1", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "r" })).outcome, "Forbidden");
    hs.config.kickStatusOverride = 500;
    assert.equal((await modMouth.kick({ requestId: "kf2", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "r" })).outcome, "KickFailed");
  } finally { await hs.close(); }
});

test("DailyLimit across redact and kick resets on UTC day rollover, and Brake stops pre-gate and in-gate", async () => {
  let nowMs = Date.UTC(2026, 11, 16, 23, 59, 0);
  let free = true;
  const hs = await startFakeHomeserver({
    events: {
      "$m1": { type: "m.room.message", event_id: "$m1", room_id: MEMES_ID, sender: TROLL, content: { body: "x" } },
      "$m2": { type: "m.room.message", event_id: "$m2", room_id: MEMES_ID, sender: TROLL, content: { body: "y" } },
    },
  });
  try {
    const gate = createRoomGate();
    const mouth = makeModMouth(hs, {
      now: () => nowMs,
      brake: async () => free,
      gate,
      dailyModCap: 2,
    });

    assert.equal((await mouth.redact({ requestId: "d1", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m1", reason: "r1" })).outcome, "Redacted");
    assert.equal((await mouth.kick({ requestId: "d2", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "r2" })).outcome, "Kicked");
    // Cap reached
    assert.equal((await mouth.redact({ requestId: "d3", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m2", reason: "r3" })).outcome, "DailyLimit");
    assert.equal((await mouth.kick({ requestId: "d4", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "r4" })).outcome, "DailyLimit");

    // Next UTC day resets cap
    nowMs = Date.UTC(2026, 11, 17, 0, 0, 1);
    assert.equal((await mouth.redact({ requestId: "d5", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m2", reason: "r5" })).outcome, "Redacted");

    // Brake pre-gate
    free = false;
    assert.equal((await mouth.kick({ requestId: "b1", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "r" })).outcome, "Brake");

    // Brake flipped while waiting behind gate holder
    free = true;
    await mouth.start();
    let releaseGate;
    const holder = gate.run(MEMES_ID, () => new Promise(ok => { releaseGate = ok; }));
    const queued = mouth.redact({ requestId: "b2", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m1", reason: "r" });
    await new Promise(r => setTimeout(r, 20));
    free = false;
    releaseGate();
    await holder;
    assert.equal((await queued).outcome, "Brake");
  } finally { await hs.close(); }
});

test("coexistence: void (braked) + void-mod (released) with set_presence=offline, write-only #operator, no DMs/invites, independent cursors", async () => {
  const seenSyncs = [];
  const hs = await startFakeHomeserver({
    syncHandler: ({ since, setPresence }) => {
      seenSyncs.push({ since, setPresence });
      if (since === null) return { next_batch: "b0", rooms: { join: {}, invite: {} } };
      return {
        next_batch: "b1",
        rooms: {
          invite: {
            "!inv1:gamecult.test": {
              invite_state: { events: [{ type: "m.room.member", state_key: VOID, sender: TROLL, content: { membership: "invite", is_direct: true } }] },
            },
          },
          join: {
            [MEMES_ID]: { timeline: { events: [{ type: "m.room.message", event_id: "$pub1", sender: TROLL, origin_server_ts: 1000, content: { msgtype: "m.text", body: "meme" } }] } },
            [OPERATOR_ID]: { timeline: { events: [{ type: "m.room.message", event_id: "$op1", sender: META, origin_server_ts: 1001, content: { msgtype: "m.text", body: "operator secret" } }] } },
            [DM_ID]: { timeline: { events: [{ type: "m.room.message", event_id: "$dm1", sender: TROLL, origin_server_ts: 1002, content: { msgtype: "m.text", body: "dm ping" } }] } },
          },
        },
      };
    },
  });
  try {
    const voidState = memoryState();
    const modState = memoryState();
    const voidMouth = createMouth({
      persona: "void",
      homeserver: hs.url,
      serverName: HS,
      rooms: [MEMES_ALIAS, OPERATOR_ALIAS],
      token: "tok-void",
      state: voidState,
      brake: async () => false,
      syncTimeoutMs: 1,
    });
    const modMouth = makeModMouth(hs, { state: modState });

    // Baseline sync + second sync for void-mod (released)
    await modMouth.syncOnce();
    const delivered = await modMouth.syncOnce();
    assert.equal(delivered.length, 1);
    assert.equal(delivered[0].roomAlias, MEMES_ALIAS);
    assert.equal(delivered[0].eventId, "$pub1");

    // #operator and DM are NEVER delivered or read by tail()
    const tail = await modMouth.tail();
    assert.deepEqual(tail.rooms, [MEMES_ALIAS]);
    assert.ok(!tail.lines.some(l => l.roomAlias === OPERATOR_ALIAS || l.roomAlias === DM_ID));
    assert.deepEqual(modMouth.speakableRooms(), [MEMES_ALIAS]);

    // Presence: zero PUT /presence/... calls, and every /sync sent set_presence=offline
    assert.equal(hs.presencePuts.length, 0);
    assert.ok(seenSyncs.every(s => s.setPresence === "offline"));

    // Invites never answered
    assert.equal(hs.invitesAnswered.length, 0);

    // Outbound say ban-escalation to #operator AND openDirect warning still work!
    const opSend = await modMouth.send({ requestId: "esc-1", persona: "void-mod", roomAlias: OPERATOR_ALIAS, text: "escalate @troll" });
    assert.equal(opSend.refusal, null);
    assert.equal(hs.messages.at(-1).roomId, OPERATOR_ID);

    const dmOpen = await modMouth.openDirect({ requestId: "warn-1", persona: "void-mod", userId: `@warned:${HS}`, text: "please stop spamming" });
    assert.equal(dmOpen.outcome, "Opened");

    // Independent cursors: acking modMouth advances modState without touching voidState
    await modMouth.ack(delivered[0].seq);
    assert.equal(modState.box.value.nextBatch, "b1");
    assert.equal(voidState.box.value, null);

    // void (braked) refuses redact/kick with Brake
    assert.equal((await voidMouth.redact({ requestId: "vr1", persona: "void", room: MEMES_ALIAS, eventId: "$pub1", reason: "r" })).outcome, "Brake");
  } finally { await hs.close(); }
});

test("modMouthConfigsFromEnv parses and validates MOD_MOUTHS configuration", () => {
  const cfg = modMouthConfigsFromEnv({
    MOD_MOUTHS: "void-mod",
    MOD_TOKEN_VOID_MOD: "void",
    MOD_ROOMS_VOID_MOD: "#memes:gamecult.test, #public:gamecult.test",
    MOD_AUDIT_ROOM: "#operator:gamecult.test",
    MOD_PROTECTED_USERS: "@human:gamecult.test",
    MOD_DAILY_CAP: "15",
  }, { personas: ["void", "eureka"], serverName: HS });

  assert.deepEqual(cfg.modConfigs, [{
    persona: "void-mod",
    tokenPersona: "void",
    modRooms: ["#memes:gamecult.test", "#public:gamecult.test"],
    auditRoom: "#operator:gamecult.test",
  }]);
  assert.deepEqual(cfg.protectedUsers, [`@void:${HS}`, `@eureka:${HS}`, "@human:gamecult.test"]);
  assert.equal(cfg.dailyModCap, 15);

  assert.throws(() => modMouthConfigsFromEnv({ MOD_MOUTHS: "void", MOD_TOKEN_VOID: "void", MOD_ROOMS_VOID: "#memes:gamecult.test" }, { personas: ["void"], serverName: HS }), /disjoint/);
  assert.throws(() => modMouthConfigsFromEnv({ MOD_MOUTHS: "void-mod", MOD_TOKEN_VOID_MOD: "missing", MOD_ROOMS_VOID_MOD: "#memes:gamecult.test" }, { personas: ["void"], serverName: HS }), /must be in PERSONAS/);
  assert.throws(() => modMouthConfigsFromEnv({ MOD_MOUTHS: "void-mod", MOD_TOKEN_VOID_MOD: "void", MOD_ROOMS_VOID_MOD: "#memes:gamecult.test", MOD_AUDIT_ROOM: "#memes:gamecult.test" }, { personas: ["void"], serverName: HS }), /overlap/);
  assert.throws(() => modMouthConfigsFromEnv({ MOD_MOUTHS: "void-mod", MOD_TOKEN_VOID_MOD: "void", MOD_ROOMS_VOID_MOD: "#memes:gamecult.test", MOD_DAILY_CAP: "-1" }, { personas: ["void"], serverName: HS }), /MOD_DAILY_CAP/);
});

test("end-to-end loopback RUDP startChatEndpoint dispatches redactRequest and kickRequest", async () => {
  const hs = await startFakeHomeserver({
    events: { "$m1": { type: "m.room.message", event_id: "$m1", room_id: MEMES_ID, sender: TROLL, content: { body: "spam" } } },
  });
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
        if (!peer) { peer = { address: rinfo.address, port: rinfo.port }; this.peers.set(key, peer); }
        const packet = JSON.parse(buf.toString("utf8"));
        this.emit("frame", { peer, channelId: packet.channelId, payload: Buffer.from(packet.payload, "base64") });
      });
    }
    send(peer, channelId, payload) {
      this.socket.send(Buffer.from(JSON.stringify({ channelId, payload: Buffer.from(payload).toString("base64") })), peer.port, peer.address);
    }
    close() { try { this.socket.close(); } catch { /* already closed */ } }
  }
  const runtime = {
    msgpack,
    cultnet: {
      CultNetRudpSocketTransportServer: UdpServerStub,
      encodeCultNetMessageForWire: (message, schema) => ({ schema, message }),
      parseCultNetMessage: (wire, schema) => { assert.equal(wire.schema, schema); return wire.message; },
    },
  };

  const modMouth = makeModMouth(hs);
  const stewardMouth = createMouth({
    persona: "eureka",
    homeserver: hs.url,
    serverName: HS,
    rooms: [MEMES_ALIAS],
    token: "tok-eureka",
    state: memoryState(),
    brake: async () => true,
    syncTimeoutMs: 1,
  });

  let server;
  let client;
  const logs = [];
  try {
    server = await startChatEndpoint({
      mouths: new Map([["eureka", stewardMouth], ["void-mod", modMouth]]),
      runtime,
      port: 0,
      connectionKey: "k",
      runtimeId: "mouth-mod-test",
      log: l => logs.push(l),
    });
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
      const t = setTimeout(() => fail(new Error(`timed out; logs=${JSON.stringify(logs)}`)), 3000);
      waiters.push(() => { clearTimeout(t); ok(replies.at(-1)); });
    });
    const sendFrame = (kind, recordKey, tuple, agent) => {
      const wire = msgpack.encode(runtime.cultnet.encodeCultNetMessageForWire(
        docs.envelope({ kind, recordKey, payload: msgpack.encode(tuple), sourceRuntimeId: "huginn", sourceAgentId: agent, sourceRole: "persona" }),
        "cultnet.schema.v0",
      ));
      client.send(Buffer.from(JSON.stringify({ channelId: "schema", payload: wire.toString("base64") })), server.address.port, "127.0.0.1");
    };

    // 1. Redact happy path
    let p = nextReply();
    sendFrame(docs.kinds.redactRequest, "rudp-r1", docs.redactRequestTuple({ requestId: "rudp-r1", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m1", reason: "phishing" }), "void-mod");
    let doc = await p;
    assert.equal(doc.schemaId, docs.kinds.redactReceipt);
    const r1 = docs.parseRedactReceipt(msgpack.decode(doc.payload));
    assert.equal(r1.outcome, "Redacted");
    assert.equal(r1.roomId, MEMES_ID);
    assert.equal(r1.eventId, "$m1");
    assert.ok(r1.auditEventId);

    // 2. Kick happy path
    p = nextReply();
    sendFrame(docs.kinds.kickRequest, "rudp-k1", docs.kickRequestTuple({ requestId: "rudp-k1", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "spam" }), "void-mod");
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.kickReceipt);
    const k1 = docs.parseKickReceipt(msgpack.decode(doc.payload));
    assert.equal(k1.outcome, "Kicked");
    assert.equal(k1.roomId, MEMES_ID);
    assert.ok(k1.auditEventId);

    // 3. Steward mouth refuses redact/kick with RoomNotAllowed
    p = nextReply();
    sendFrame(docs.kinds.redactRequest, "rudp-r2", docs.redactRequestTuple({ requestId: "rudp-r2", persona: "eureka", room: MEMES_ALIAS, eventId: "$m1", reason: "test" }), "eureka");
    doc = await p;
    assert.equal(docs.parseRedactReceipt(msgpack.decode(doc.payload)).outcome, "RoomNotAllowed");

    p = nextReply();
    sendFrame(docs.kinds.kickRequest, "rudp-k2", docs.kickRequestTuple({ requestId: "rudp-k2", persona: "eureka", room: MEMES_ALIAS, userId: TROLL, reason: "test" }), "eureka");
    doc = await p;
    assert.equal(docs.parseKickReceipt(msgpack.decode(doc.payload)).outcome, "RoomNotAllowed");

    // 4. UnknownPersona
    p = nextReply();
    sendFrame(docs.kinds.redactRequest, "rudp-r3", docs.redactRequestTuple({ requestId: "rudp-r3", persona: "ghost", room: MEMES_ALIAS, eventId: "$m1", reason: "test" }), "ghost");
    doc = await p;
    assert.equal(docs.parseRedactReceipt(msgpack.decode(doc.payload)).outcome, "UnknownPersona");

    p = nextReply();
    sendFrame(docs.kinds.kickRequest, "rudp-k3", docs.kickRequestTuple({ requestId: "rudp-k3", persona: "ghost", room: MEMES_ALIAS, userId: TROLL, reason: "test" }), "ghost");
    doc = await p;
    assert.equal(docs.parseKickReceipt(msgpack.decode(doc.payload)).outcome, "UnknownPersona");

    // 5. EmptyReason & bad userId -> NotInRoom travel back as typed RUDP receipts
    p = nextReply();
    sendFrame(docs.kinds.redactRequest, "rudp-empty-r", docs.redactRequestTuple({ requestId: "rudp-empty-r", persona: "void-mod", room: MEMES_ALIAS, eventId: "$m1", reason: "   " }), "void-mod");
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.redactReceipt);
    assert.equal(docs.parseRedactReceipt(msgpack.decode(doc.payload)).outcome, "EmptyReason");

    p = nextReply();
    sendFrame(docs.kinds.kickRequest, "rudp-empty-k", docs.kickRequestTuple({ requestId: "rudp-empty-k", persona: "void-mod", room: MEMES_ALIAS, userId: TROLL, reason: "" }), "void-mod");
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.kickReceipt);
    assert.equal(docs.parseKickReceipt(msgpack.decode(doc.payload)).outcome, "EmptyReason");

    p = nextReply();
    sendFrame(docs.kinds.kickRequest, "rudp-baduser-k", docs.kickRequestTuple({ requestId: "rudp-baduser-k", persona: "void-mod", room: MEMES_ALIAS, userId: "not-a-user", reason: "spam" }), "void-mod");
    doc = await p;
    assert.equal(doc.schemaId, docs.kinds.kickReceipt);
    assert.equal(docs.parseKickReceipt(msgpack.decode(doc.payload)).outcome, "NotInRoom");
  } finally {
    server?.close();
    try { client?.close(); } catch { /* already closed */ }
    await hs.close();
  }
});
