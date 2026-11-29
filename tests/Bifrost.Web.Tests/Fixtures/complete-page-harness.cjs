// Runs the complete page's real inline script against a simulated browser, once per scenario, and prints
// what it did as JSON: the ordered events, and the address and form values at the moment of the submit.
// Usage: node complete-page-harness.cjs <page.html>
const fs = require("fs");
const vm = require("vm");

const html = fs.readFileSync(process.argv[2], "utf8");
const scripts = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)];
if (scripts.length !== 1) {
  throw new Error(`expected exactly one inline script, found ${scripts.length}`);
}
const script = scripts[0][1];

function run(name, search, hash) {
  const events = [];
  let submit = null;
  const location = {
    pathname: "/auth/heimdall/complete",
    search,
    hash,
    get href() {
      return this.pathname + this.search + this.hash;
    },
    replace(url) {
      events.push(`replace:${url}`);
    },
  };
  const history = {
    replaceState(_state, _title, url) {
      events.push(`replaceState:${url}`);
      const next = new URL(url, "https://bifrost.test" + location.href);
      location.pathname = next.pathname;
      location.search = next.search;
      location.hash = next.hash;
    },
  };
  const form = {
    elements: { attempt: { value: "" }, code: { value: "" }, pendingLinkId: { value: "" } },
    submit() {
      events.push("submit");
      submit = {
        attempt: form.elements.attempt.value,
        code: form.elements.code.value,
        pendingLinkId: form.elements.pendingLinkId.value,
        href: location.href,
        hash: location.hash,
      };
    },
  };
  const document = { getElementById: (id) => (id === "complete" ? form : null) };
  vm.runInNewContext(script, { URLSearchParams, location, history, document });
  return { name, events, submit };
}

const complete = "&heimdall_completion_code=CODE123";
console.log(
  JSON.stringify([
    run("success", "?attempt=NONCE", "#heimdall_status=success" + complete),
    run("success-with-decoy-query-code", "?attempt=NONCE&heimdall_completion_code=QCODE", "#heimdall_status=success" + complete),
    run("error-status-with-code", "?attempt=NONCE", "#heimdall_status=error&heimdall_error=denied" + complete),
    run("no-code", "?attempt=NONCE", "#heimdall_status=success"),
    run("no-attempt", "", "#heimdall_status=success" + complete),
    run("link-return", "?attempt=NONCE", "#heimdall_status=success&heimdall_pending_link_id=PEND1"),
    run("link-return-with-decoy-query-id", "?attempt=NONCE&heimdall_pending_link_id=QPEND", "#heimdall_status=success&heimdall_pending_link_id=PEND1"),
    run("link-error-with-pending-id", "?attempt=NONCE", "#heimdall_status=error&heimdall_error=denied&heimdall_pending_link_id=PEND1"),
    run("link-pending-id-in-query-only", "?attempt=NONCE&heimdall_pending_link_id=QPEND", ""),
    run("link-refused-elsewhere", "?attempt=NONCE", "#heimdall_status=error&heimdall_error=link_initiator_mismatch"),
    run("sign-in-not-linked", "?attempt=NONCE", "#heimdall_status=error&heimdall_error=identity_not_linked"),
    run("link-refused-elsewhere-no-attempt", "", "#heimdall_status=error&heimdall_error=link_initiator_mismatch"),
    run("other-refusal-text", "?attempt=NONCE", "#heimdall_status=error&heimdall_error=%3Cb%3Ex&heimdall_error_description=EVIL"),
    run("refusal-in-query-only", "?attempt=NONCE&heimdall_error=link_initiator_mismatch", ""),
    run("code-in-query-only", "?attempt=NONCE&heimdall_completion_code=QCODE", ""),
  ]),
);
