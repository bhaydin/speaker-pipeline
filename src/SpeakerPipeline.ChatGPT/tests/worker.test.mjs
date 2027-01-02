import test from "node:test";
import assert from "node:assert/strict";
import worker from "../worker.js";

const site = "https://private.example.org";
const api = "https://pipeline.example.org";
function setup() {
  const entries = new Map();
  const bucket = {
    get: async key => entries.get(key),
    head: async key => entries.get(key),
    put: async (key, raw, opts) => {
      if (opts?.onlyIf && entries.get(key)?.etag !== opts.onlyIf.etagMatches) return null;
      const e = { etag: crypto.randomUUID(), customMetadata: opts?.customMetadata, raw, json: async () => JSON.parse(raw) };
      entries.set(key, e);
      return e;
    },
    delete: async keys => { for (const k of [keys].flat()) entries.delete(k); },
  };
  const env = { SITE_ORIGIN: site, PIPELINE_ORIGIN: api, BUCKET: bucket, ENTRA_TENANT_ID: "12345678-1234-1234-1234-123456789012",
    ENTRA_CLIENT_ID: "synthetic-client", ENTRA_CLIENT_SECRET: "fixture-only", PLANNING_AUDIENCE: "synthetic-resource",
    GRANT_ENCRYPTION_KEY: Buffer.from(crypto.getRandomValues(new Uint8Array(32))).toString("base64url") };
  const send = (path, method = "GET", body, user = "fixture-chat-user", source = site) => worker.fetch(new Request(site + path,
    { method, headers: { ...(user && { "oai-authenticated-user-id": user }), ...(source !== null && { Origin: source }) },
      body: body instanceof URLSearchParams ? body : JSON.stringify(body) }), env);
  const form = async (path, user) => {
    const home = await send("/", "GET", undefined, user);
    const match = (await home.text()).match(new RegExp('<form method="post" action="' + path + '"><input type="hidden" name="token" value="([^"]+)">'));
    assert.ok(match, "Missing account form for " + path);
    return new URLSearchParams({ token: match[1] });
  };
  const submit = async path => send(path, "POST", await form(path));
  const signIn = async () => {
    const state = new URL((await submit("/connect")).headers.get("location")).searchParams.get("state");
    return send("/oauth/complete?code=fixture-code&state=" + state);
  };
  const rpc = async (method, params, user) => send("/mcp", "POST", { jsonrpc: "2.0", id: 8, method, params }, user);
  return { send, form, submit, signIn, rpc, entries, env };
}

test("account links recover to the private landing page and browser forms reach the chooser", async () => {
  const { send, form, entries } = setup();
  for (const path of ["/connect", "/disconnect"]) {
    const response = await send(path);
    assert.equal(response.status, 303);
    assert.equal(response.headers.get("location"), site + "/");
  }
  assert.equal(entries.size, 0);
  const home = await send("/");
  assert.equal(home.headers.get("referrer-policy"), "same-origin");
  assert.equal(home.headers.get("cache-control"), "no-store");
  assert.match(await home.text(), /work or school account/);
  for (const source of [site, null, "null"]) {
    const response = await send("/connect", "POST", await form("/connect"), undefined, source);
    assert.equal(response.status, 303);
    const location = new URL(response.headers.get("location"));
    assert.equal(location.origin, "https://login.microsoftonline.com");
    assert.equal(location.searchParams.get("prompt"), "select_account");
    assert.equal(response.headers.get("referrer-policy"), "no-referrer");
  }
});

test("the optional owner address is private display text only", async () => {
  const { send, submit, env } = setup();
  env.PLANNING_OWNER_LOGIN = "speaker+<test>&owner@example.org";
  const home = await send("/");
  assert.match(await home.text(), /speaker\+&lt;test&gt;&amp;owner@example\.org/);
  const anonymous = await send("/", "GET", undefined, "");
  assert.equal(anonymous.status, 401);
  assert.doesNotMatch(await anonymous.text(), /speaker\+/);
  const login = new URL((await submit("/connect")).headers.get("location"));
  assert.equal(login.searchParams.has("login_hint"), false);
  assert.equal(login.searchParams.get("prompt"), "select_account");
});

test("disconnected integration links to its configured dashboard without contacting Microsoft or the pipeline", async t => {
  const { env, send } = setup();
  env.PIPELINE_ORIGIN = "https://another-pipeline.example.org";
  const fetch = t.mock.method(globalThis, "fetch", () => { throw new Error("unexpected call"); });
  const result = await send("/");
  const page = await result.text();
  assert.equal(fetch.mock.callCount(), 0);
  assert.equal(result.status, 200);
  assert.match(page, /<title>Speaker Pipeline — ChatGPT Integration<\/title>/);
  assert.match(page, /role="status">Disconnected</);
  assert.ok(page.includes('href="' + env.PIPELINE_ORIGIN + '/dashboard/"'));
  assert.match(page, />Open Speaker Pipeline Dashboard<\/a>/);
  assert.match(page, /its own Microsoft sign-in/);
  assert.match(page, /Connect Microsoft account/);
  assert.doesNotMatch(page, /action="\/disconnect"|Connected as|Expected owner/);
});

test("linked Site verifies the current account and handles denial and temporary outages without replacing its grant", async t => {
  const { env, signIn, send, entries } = setup();
  env.PLANNING_OWNER_LOGIN = "expected@example.org";
  let session = () => Response.json({ connected: true });
  t.mock.method(globalThis, "fetch", async (uri, init) => {
    const url = new URL(uri);
    if (url.hostname === "login.microsoftonline.com")
      return Response.json({ access_token: "fixture-access", refresh_token: "fixture-refresh", expires_in: 3600 });
    assert.equal(url.href, api + "/v1/planning/session");
    assert.equal(init.redirect, "manual");
    assert.equal(init.headers.Authorization, "Bearer fixture-access");
    return session();
  });
  assert.equal((await signIn()).status, 303);
  const etag = [...entries.values()][0].etag;
  const home = async () => {
    const result = await send("/");
    assert.equal(result.headers.get("cache-control"), "no-store");
    const page = await result.text();
    assert.ok(page.includes('href="' + api + '/dashboard/"'));
    assert.match(page, /Expected owner<\/dt><dd><bdi>expected@example.org/);
    assert.doesNotMatch(page, /private-id|fixture-access|fixture-refresh|fixture-only|private-service-error/);
    assert.equal([...entries.values()][0].etag, etag);
    return page;
  };
  session = () => Response.json({ connected: true, ownerId: "private-id", accountLabel: "speaker+<test>&one@example.org" });
  const connected = await home();
  assert.match(connected, /role="status">Connected</);
  assert.match(connected, /Connected as<\/dt><dd><bdi>speaker\+&lt;test&gt;&amp;one@example.org/);
  assert.match(connected, /Choose another Microsoft account/);
  assert.match(connected, /Disconnect ChatGPT/);

  session = () => Response.json({ connected: true, ownerId: "private-id" });
  assert.doesNotMatch(await home(), /Connected as/);
  for (const status of [401, 403]) {
    session = () => Response.json({ error: "private-service-error" }, { status });
    const denied = await home();
    assert.match(denied, /role="status">Reconnect needed</);
    assert.match(denied, /Reconnect Microsoft account/);
    assert.doesNotMatch(denied, /Connected as/);
  }
  session = () => Response.json({ error: "private-service-error" }, { status: 503 });
  const unavailable = await home();
  assert.match(unavailable, /Verification unavailable/);
  assert.match(unavailable, /Retry verification/);
  assert.doesNotMatch(unavailable, /Connected as|Reconnect needed/);
});

test("refresh rejection distinguishes an expired grant from a Site credential or service problem", async t => {
  const { signIn, send, entries } = setup();
  let error, status;
  t.mock.method(globalThis, "fetch", async (uri, init) => {
    if (new URL(uri).origin === api) return Response.json({ connected: true });
    if (init.body.get("grant_type") === "authorization_code")
      return Response.json({ access_token: "fixture-access", refresh_token: "fixture-refresh", expires_in: 3600 });
    assert.equal(init.body.get("grant_type"), "refresh_token");
    return Response.json({ error, error_description: "sensitive-provider-detail" }, { status });
  });
  assert.equal((await signIn()).status, 303);
  const etag = [...entries.values()][0].etag;
  const later = Date.now() + 3600000;
  t.mock.method(Date, "now", () => later);
  for (const [providerError, httpStatus, expected] of [
    ["invalid_grant", 400, "Reconnect needed"], ["interaction_required", 400, "Reconnect needed"],
    ["consent_required", 400, "Reconnect needed"], ["invalid_client", 401, "Verification unavailable"],
    ["invalid_client", 400, "Verification unavailable"], ["temporarily_unavailable", 503, "Verification unavailable"],
  ]) {
    error = providerError;
    status = httpStatus;
    const page = await (await send("/")).text();
    assert.ok(page.includes('role="status">' + expected + '<'));
    assert.ok(page.includes('href="' + api + '/dashboard/"'));
    assert.doesNotMatch(page, /sensitive-provider-detail|fixture-refresh|fixture-only/);
    assert.equal([...entries.values()][0].etag, etag);
  }
});

test("invalid, mismatched and expired account forms point back to the Site without changing a grant", async t => {
  const { send, form, entries } = setup();
  const body = await form("/connect");
  const denied = async response => {
    assert.equal(response.status, 403);
    const page = await response.text();
    assert.match(page, /href="\/"/);
    assert.ok(page.includes('href="' + api + '/dashboard/"'));
    assert.equal(entries.size, 0);
  };
  await denied(await send("/connect", "POST", body, undefined, "https://other.example.org"));
  await denied(await send("/connect", "POST", body, "another-user", null));
  await denied(await send("/disconnect", "POST", body, undefined, "null"));
  await denied(await send("/connect", "POST", { token: body.get("token") }));
  await denied(await send("/connect", "POST", new URLSearchParams()));
  await denied(await send("/connect", "POST", new URLSearchParams({ token: "a".repeat(100) })));
  const duplicate = new URLSearchParams(body);
  duplicate.append("token", body.get("token"));
  await denied(await send("/connect", "POST", duplicate));
  const later = Date.now() + 16 * 60_000;
  t.mock.method(Date, "now", () => later);
  await denied(await send("/connect", "POST", body));
});

test("discovery distinguishes read/write tools and rejects calls without a Site user", async () => {
  const { rpc } = setup();
  const discovered = await (await rpc("server/discover")).json();
  assert.deepEqual(discovered.result.supportedVersions, ["2026-07-28"]);
  const { result } = await (await rpc("tools/list")).json();
  assert.equal(result.tools.length, 17);
  assert.equal(result.tools.find(t => t.name === "get_speaking_cadence").annotations.readOnlyHint, true);
  assert.equal(result.tools.find(t => t.name === "get_talk_evidence").annotations.readOnlyHint, true);
  assert.deepEqual(result.tools.filter(t => !t.annotations.readOnlyHint).map(t => t.name), ["update_proposal", "assess_talk_readiness", "update_backlog", "add_lead_from_url", "record_submission", "register_talk", "resolve_edition_review"]);
  assert.equal((await rpc("tools/call", { name: "list_talks", arguments: {} }, "")).status, 401);
});

test("owner linking uses account selection and PKCE, seals grants, and retries an update with identical preconditions", async t => {
  const { send, submit, rpc, entries } = setup();
  const requests = [];
  t.mock.method(globalThis, "fetch", async (uri, init) => {
    const url = new URL(uri);
    assert.equal(init.redirect, "manual");
    if (url.hostname === "login.microsoftonline.com") {
      assert.equal(init.body.get("grant_type"), "authorization_code");
      assert.ok(init.body.get("code_verifier").length >= 43);
      return Response.json({ access_token: "fixture-access", refresh_token: "fixture-refresh", expires_in: 3600 });
    }
    assert.equal(url.origin, api);
    assert.equal(init.headers.Authorization, "Bearer fixture-access");
    if (url.pathname.endsWith("/session")) return Response.json({ connected: true });
    requests.push({ path: url.pathname, init });
    return Response.json({ slug: "sample-2028", ownerPriority: 1 });
  });
  const login = new URL((await submit("/connect")).headers.get("location"));
  assert.equal(login.searchParams.get("prompt"), "select_account");
  assert.equal(login.searchParams.get("code_challenge_method"), "S256");
  const callback = "/oauth/complete?code=fixture&state=" + login.searchParams.get("state");
  assert.equal((await send(callback, "GET", undefined, "different-user")).status, 400);
  assert.equal((await send(callback)).status, 303);
  assert.equal((await send(callback)).status, 400);
  assert.ok([...entries.values()].every(e => !e.raw.includes("fixture-refresh") && !e.raw.includes("fixture-access")));
  const args = { action: "SetOwnerPlan", slug: "sample-2028", etag: '"one"', ownerPriority: 1 };
  for (let i = 0; i < 2; i++) assert.equal((await (await rpc("tools/call", { name: "update_backlog", arguments: args })).json()).result.isError, false);
  assert.equal(requests.length, 2);
  assert.deepEqual(requests[0], requests[1]);
  assert.equal(requests[0].init.headers["If-Match"], '"one"');
  assert.equal(requests[0].init.headers["Idempotency-Key"], JSON.parse(requests[0].init.body).idempotencyKey);
  const intake = { url: "https://organizer.example.org/cfp", note: "check next edition", requestId: crypto.randomUUID() };
  const add = async args => (await (await rpc("tools/call", { name: "add_lead_from_url", arguments: args })).json()).result;
  assert.equal((await add({ ...intake, requestId: "bad" })).isError, true);
  await add(intake);
  await add(intake);
  await add({ ...intake, requestId: crypto.randomUUID(), selection: { slug: "sample-2029", eTag: '"two"' } });
  assert.equal(requests[2].path, "/v1/planning/ingest");
  assert.deepEqual(JSON.parse(requests[2].init.body), { url: intake.url, note: intake.note });
  assert.deepEqual(requests[2], requests[3]);
  assert.notEqual(requests[2].init.headers["Idempotency-Key"], requests[4].init.headers["Idempotency-Key"]);
  assert.deepEqual(JSON.parse(requests[4].init.body).selection, { slug: "sample-2029", eTag: '"two"' });
  assert.equal((await submit("/disconnect")).status, 303);
  assert.equal((await (await rpc("tools/call", { name: "list_talks" })).json()).result.isError, true);
  assert.equal(requests.length, 5);
});

test("an edition pass retries with its stated reason while Drop and demotions retain their reason codes", async t => {
  const { signIn, rpc } = setup();
  const writes = [];
  t.mock.method(globalThis, "fetch", async (uri, init) => {
    const url = new URL(uri);
    if (url.hostname === "login.microsoftonline.com") return Response.json({ access_token: "fixture-access", refresh_token: "fixture-refresh", expires_in: 3600 });
    if (url.pathname.endsWith("/session")) return Response.json({ connected: true });
    assert.equal(url.pathname, "/v1/planning/opportunities/sample-2028/actions");
    assert.equal(init.method, "POST");
    writes.push({ body: JSON.parse(init.body), headers: init.headers });
    return Response.json({ saved: true });
  });
  assert.equal((await signIn()).status, 303);
  const update = async fields => (await (await rpc("tools/call", { name: "update_backlog",
    arguments: { slug: "sample-2028", etag: '"one"', ...fields } })).json()).result;
  const decline = { action: "DeclineEdition", reasonCode: "WrongAudience" };
  for (const args of [decline, { ...decline, note: "  " }]) {
    const result = await update(args);
    assert.equal(result.isError, true);
    assert.match(result.content[0].text, /reason.*note/);
  }
  assert.equal(writes.length, 0);
  const note = "This edition focuses on research.";
  assert.equal((await update({ ...decline, note })).isError, false);
  assert.equal((await update({ action: "DeclineEdition", note })).isError, false);
  assert.equal(writes.length, 2);
  assert.deepEqual(writes[0], writes[1]);
  const { body, headers } = writes[0];
  assert.equal(headers["If-Match"], '"one"');
  assert.ok(headers["Idempotency-Key"]);
  assert.deepEqual(body, { action: "DeclineEdition", note, idempotencyKey: headers["Idempotency-Key"] });

  for (const fields of [{ action: "Drop", reasonCode: "WrongAudience" }, { action: "SetStatus", status: "Monitor", reasonCode: "BadTiming" }]) {
    assert.equal((await update(fields)).isError, false);
    const write = writes.at(-1);
    assert.deepEqual(write.body, { ...fields, idempotencyKey: write.headers["Idempotency-Key"] });
    assert.notEqual(write.headers["Idempotency-Key"], headers["Idempotency-Key"]);
  }
});

test("callback failures identify their stage and never return or log upstream data", async t => {
  const stages = ["reading the saved sign-in request", "claiming the sign-in request", "exchanging the Microsoft sign-in code",
    "checking the dashboard owner account", "saving the verified connection"];
  for (const stage of stages) {
    await t.test(stage, async sub => {
      const { env, signIn, entries } = setup();
      const diagnostic = sub.mock.method(console, "error", () => {});
      const failure = () => { throw new Error("upstream-private-detail fixture-code fixture-access"); };
      if (stage === stages[0]) sub.mock.method(env.BUCKET, "get", failure);
      const originalPut = env.BUCKET.put;
      sub.mock.method(env.BUCKET, "put", async (key, raw, options) => {
        if (options?.onlyIf && stage === (options.customMetadata ? stages[4] : stages[1])) failure();
        return originalPut(key, raw, options);
      });
      const calls = [];
      sub.mock.method(globalThis, "fetch", async (uri, init) => {
        assert.equal(init.redirect, "manual");
        const url = new URL(uri);
        calls.push(url.hostname);
        if (url.hostname === "login.microsoftonline.com") {
          if (stage === stages[2]) return Response.redirect("https://example.org/upstream-private-detail", 307);
          return Response.json({ access_token: "fixture-access", refresh_token: "fixture-refresh", expires_in: 3600 });
        }
        assert.equal(url.origin, api);
        if (stage === stages[3]) return Response.redirect("https://example.org/upstream-private-detail", 302);
        return Response.json({ connected: true });
      });
      const result = await signIn();
      const page = await result.text();
      assert.equal(result.status, 503);
      assert.ok(page.includes(stage));
      assert.match(page, /href="\/"/);
      assert.doesNotMatch(page, /fixture-|upstream-private-detail/);
      assert.deepEqual(diagnostic.mock.calls.map(call => call.arguments), [["Speaker Pipeline could not finish " + stage + "."]]);
      assert.ok([...entries.values()].every(entry => entry.customMetadata?.phase !== "linked"));
      assert.ok(!calls.includes("example.org"));
    });
  }
});

test("only a positive session result links the dashboard account", async t => {
  const { signIn, entries } = setup();
  t.mock.method(globalThis, "fetch", async uri => new URL(uri).hostname === "login.microsoftonline.com"
    ? Response.json({ access_token: "fixture-access", refresh_token: "fixture-refresh", expires_in: 3600 })
    : Response.json({ connected: false }));
  assert.equal((await signIn()).status, 502);
  assert.ok([...entries.values()].every(entry => entry.customMetadata?.phase !== "linked"));
});

test("a throttled conditional grant write retries with its original data and ETag", async t => {
  const { signIn, env } = setup();
  const exchanges = t.mock.method(globalThis, "fetch", async uri => new URL(uri).hostname === "login.microsoftonline.com"
    ? Response.json({ access_token: "fixture-access", refresh_token: "fixture-refresh", expires_in: 3600 })
    : Response.json({ connected: true }));
  const originalPut = env.BUCKET.put;
  const attempts = [];
  t.mock.method(env.BUCKET, "put", async (key, raw, options) => {
    if (options?.customMetadata?.phase === "linked") {
      attempts.push({ key, raw, options });
      if (attempts.length === 1) throw new Error("R2 write rate limited (10058)");
    }
    return originalPut(key, raw, options);
  });
  assert.equal((await signIn()).status, 303);
  assert.equal(exchanges.mock.callCount(), 2);
  assert.equal(attempts.length, 2);
  assert.deepEqual(attempts[0], attempts[1]);
});

test("a redirect during backlog access or token refresh leaves the destination untouched", async t => {
  const { signIn, rpc } = setup();
  const calls = [];
  t.mock.method(globalThis, "fetch", async (uri, init) => {
    assert.equal(init.redirect, "manual");
    const url = new URL(uri);
    calls.push(url.hostname);
    if (url.hostname === "login.microsoftonline.com" && init.body.get("grant_type") === "authorization_code") {
      return Response.json({ access_token: "fixture-access", refresh_token: "fixture-refresh", expires_in: 3600 });
    }
    if (url.origin === api && url.pathname.endsWith("/session")) return Response.json({ connected: true });
    return Response.redirect("https://example.org/private-target", 307);
  });
  assert.equal((await signIn()).status, 303);
  const read = async () => (await (await rpc("tools/call", { name: "list_talks" })).json()).result;
  const backlog = await read();
  assert.equal(backlog.isError, true);
  const later = Date.now() + 3600000;
  t.mock.method(Date, "now", () => later);
  const refresh = await read();
  assert.equal(refresh.isError, true);
  assert.doesNotMatch(JSON.stringify([backlog, refresh]), /private-target|fixture-access|fixture-refresh/);
  assert.deepEqual(calls, ["login.microsoftonline.com", new URL(api).hostname, new URL(api).hostname, "login.microsoftonline.com"]);
});

test("a different Microsoft account cannot link even when its token exchange succeeds", async t => {
  const { send, submit, rpc } = setup();
  t.mock.method(globalThis, "fetch", async uri => new URL(uri).hostname === "login.microsoftonline.com"
    ? Response.json({ access_token: "wrong-user", refresh_token: "renew", expires_in: 3600 }) : new Response(null, { status: 403 }));
  const state = new URL((await submit("/connect")).headers.get("location")).searchParams.get("state");
  assert.equal((await send("/oauth/complete?code=fixture&state=" + state)).status, 403);
  assert.match((await (await rpc("tools/call", { name: "list_talks" })).json()).result.content[0].text, /Connect your Microsoft/);
});

test("reads, confirmed submissions and stale edits use the intended owner API routes", async t => {
  const { send, submit, rpc } = setup();
  const requests = [];
  t.mock.method(globalThis, "fetch", async (uri, init) => {
    const url = new URL(uri);
    if (url.hostname === "login.microsoftonline.com") return Response.json({ access_token: "test-access", refresh_token: "test-refresh", expires_in: 3600 });
    if (url.pathname.endsWith("/session")) return Response.json({ connected: true });
    requests.push({ url, init });
    return url.pathname.endsWith("/actions") ? new Response(null, { status: 412 }) : Response.json({ saved: true });
  });
  const state = new URL((await submit("/connect")).headers.get("location")).searchParams.get("state");
  assert.equal((await send("/oauth/complete?code=test&state=" + state)).status, 303);
  const invoke = async (name, args) => (await (await rpc("tools/call", { name, arguments: args })).json()).result;
  await invoke("search_opportunities", { view: "open", days: 14 });
  await invoke("get_opportunity", { slug: "sample-2028" });
  await invoke("list_talks", {});
  await invoke("record_submission", { slug: "sample-2028", etag: '"one"', talkSlug: "demo", status: "Submitted",
    talkTitleUsed: "Example", abstractUsed: "Example abstract", submittedOnUtc: "2027-10-01" });
  const conflict = await invoke("update_backlog", { slug: "sample-2028", etag: '"one"', action: "DeferEdition", targetYear: 2029 });
  assert.equal(conflict.isError, true);
  assert.match(conflict.content[0].text, /changed/);
  assert.deepEqual(requests.map(r => r.url.pathname), ["/v1/planning/opportunities", "/v1/planning/opportunities/sample-2028", "/v1/planning/talks",
    "/v1/planning/opportunities/sample-2028/submissions", "/v1/planning/opportunities/sample-2028/actions"]);
  assert.equal(requests[0].url.searchParams.get("days"), "14");
  assert.equal(requests[0].url.searchParams.get("view"), "open");
  assert.equal(requests[3].init.headers["If-Match"], '"one"');
  assert.equal(JSON.parse(requests[3].init.body).talkSlug, "demo");
  assert.equal((await invoke("get_talk_evidence", { limit: 21 })).isError, true);
  await invoke("get_talk_evidence", { text: "Earlier title & context", offset: 0, limit: 5 });
  await invoke("get_talk_evidence", { talkId: "sample/with?punctuation" });
  assert.equal(requests.length, 7);
  for (const { url, init } of requests.slice(5)) {
    assert.equal(url.pathname, "/v1/planning/talks/evidence");
    assert.equal(init.method ?? "GET", "GET");
    assert.equal(init.headers["Idempotency-Key"], undefined);
    assert.equal(init.headers.Authorization, "Bearer test-access");
  }
  assert.deepEqual(Object.fromEntries(requests[5].url.searchParams), { text: "Earlier title & context", offset: "0", limit: "5" });
  assert.equal(requests[6].url.searchParams.get("talkId"), "sample/with?punctuation");
});

test("talk registration, reconciliation and edition review use observed tokens and stable retries", async t => {
  const { send, submit, rpc } = setup();
  const requests = [];
  t.mock.method(globalThis, "fetch", async (uri, init) => {
    const url = new URL(uri);
    if (url.hostname === "login.microsoftonline.com") return Response.json({ access_token: "test-access", refresh_token: "test-refresh", expires_in: 3600 });
    if (url.pathname.endsWith("/session")) return Response.json({ connected: true });
    requests.push({ url, init });
    return Response.json({ saved: true });
  });
  const state = new URL((await submit("/connect")).headers.get("location")).searchParams.get("state");
  assert.equal((await send("/oauth/complete?code=test&state=" + state)).status, 303);
  const invoke = async (name, args) => (await (await rpc("tools/call", { name, arguments: args })).json()).result;
  await invoke("register_talk", { operation: "Create", talkSlug: "river", canonicalTitle: "River" });
  await invoke("register_talk", { operation: "Map", talkSlug: "river", catalogTalkId: "catalog-river", expectedGenerationId: "g", etag: "before" });
  const lineage = { catalogTalkId: "catalog-river", catalogGenerationId: "g", catalogVersionId: "v", submittedPrecision: "Date", formSelections: "Workshop" };
  await invoke("record_submission", { slug: "edition", etag: "record", talkSlug: "river", status: "Submitted", submissionId: "one", lineage });
  await invoke("reconcile_submissions", { slug: "edition", submissionIds: ["one", "two"] });
  assert.equal((await invoke("reconcile_submissions", { slug: "edition", submissionIds: [] })).isError, true);
  await invoke("list_edition_reviews", { offset: 3, limit: 2 });
  const attach = { action: "Attach", reviewId: "review", etag: "review-version", targetSlug: "existing", targetETag: "target-version" };
  assert.equal((await invoke("resolve_edition_review", { ...attach, targetETag: "*" })).isError, true);
  assert.equal((await invoke("resolve_edition_review", { ...attach, action: "Create" })).isError, true);
  assert.equal((await invoke("resolve_edition_review", { ...attach, action: "Dismiss" })).isError, true);
  await invoke("resolve_edition_review", attach);
  await invoke("resolve_edition_review", attach);
  assert.equal(requests.length, 7);
  assert.equal(requests[0].url.pathname, "/v1/planning/talks/register");
  assert.equal(requests[0].init.headers["If-None-Match"], "*");
  assert.equal(requests[1].init.headers["If-Match"], "before");
  assert.deepEqual(JSON.parse(requests[2].init.body).lineage, lineage);
  assert.equal(requests[3].url.pathname, "/v1/planning/opportunities/edition/submissions/reconcile");
  assert.deepEqual(requests[3].url.searchParams.getAll("submissionId"), ["one", "two"]);
  assert.equal(requests[4].url.pathname, "/v1/planning/edition-reviews");
  assert.equal(requests[4].url.searchParams.get("offset"), "3");
  assert.equal(requests[5].url.pathname, "/v1/planning/edition-reviews/resolve");
  assert.equal(requests[5].init.headers["If-Match"], "review-version");
  assert.equal(JSON.parse(requests[5].init.body).targetETag, "target-version");
  assert.equal(JSON.parse(requests[5].init.body).idempotencyKey, requests[6].init.headers["Idempotency-Key"]);
  const scope = { talkId: "river", versionId: "v1", format: "Workshop", durationMinutes: 30, assetRevision: "demo-a" };
  const assessment = { scope, expectedGenerationId: "g", facts: { state: "Concept", assessedOn: "2026-01-01", ownerAttestation: "Concept only" } };
  await invoke("get_talk_readiness", scope);
  await invoke("assess_talk_readiness", assessment);
  await invoke("assess_talk_readiness", { ...assessment, etag: "before" });
  assert.equal(requests[7].url.pathname, "/v1/planning/talks/readiness");
  assert.equal(requests[7].url.searchParams.get("assetRevision"), "demo-a");
  assert.equal(requests[8].init.headers["If-None-Match"], "*");
  assert.equal(requests[9].init.headers["If-Match"], "before");
  assert.deepEqual(JSON.parse(requests[9].init.body).scope, scope);
  await invoke("get_speaking_cadence", { offset: 25, limit: 10 });
  assert.equal(requests[10].url.pathname, "/v1/planning/cadence");
  assert.equal(requests[10].url.searchParams.get("offset"), "25");
  assert.equal(requests[10].url.searchParams.get("limit"), "10");
});

test("private package edits and public brief reads use separate, owner-scoped routes", async t => {
  const { send, submit, rpc } = setup();
  const requests = [];
  t.mock.method(globalThis, "fetch", async (uri, init) => {
    const url = new URL(uri);
    if (url.hostname === "login.microsoftonline.com") return Response.json({ access_token: "test-access", refresh_token: "test-refresh", expires_in: 3600 });
    if (url.pathname.endsWith("/session")) return Response.json({ connected: true });
    requests.push({ url, init });
    return Response.json({ saved: true });
  });
  const state = new URL((await submit("/connect")).headers.get("location")).searchParams.get("state");
  assert.equal((await send("/oauth/complete?code=test&state=" + state)).status, 303);
  const invoke = async (name, args) => (await (await rpc("tools/call", { name, arguments: args })).json()).result;
  const identity = { slug: "edition", packageId: "package" };
  const draft = { candidates: [{ provisionalConcept: "A new idea" }], copy: { title: "Title", abstract: "Abstract" },
    changeSummary: "First pass", reviewerContext: { coverage: "Visible titles" }, ownerStrategy: "private" };
  await invoke("update_proposal", { ...identity, action: "Draft", draft });
  await invoke("get_proposals", { ...identity, revision: 1 });
  await invoke("update_proposal", { ...identity, action: "Feedback", revision: 1, etag: "etag", feedback: { issue: "Change focus" } });
  assert.equal((await invoke("export_proposal_brief", { ...identity, revision: 1, scope: "Private" })).isError, true);
  await invoke("export_proposal_brief", { ...identity, revision: 1, scope: "Reviewer" });
  assert.equal(requests.length, 4);
  assert.equal(requests[0].init.headers["If-None-Match"], "*");
  assert.deepEqual(JSON.parse(requests[0].init.body).draft, draft);
  assert.equal(requests[1].url.pathname, "/v1/planning/opportunities/edition/proposals");
  assert.equal(requests[2].init.headers["If-Match"], "etag");
  assert.equal(requests[3].url.pathname, "/v1/planning/opportunities/edition/proposals/brief");
  assert.equal(requests[3].url.searchParams.get("scope"), "Reviewer");
  assert.equal(requests[3].init.body, undefined);
    await invoke("get_proposals", { slug: identity.slug, afterPackageId: identity.packageId, limit: 2 });
    assert.equal(requests[4].url.searchParams.get("afterPackageId"), identity.packageId);
    assert.equal(requests[4].url.searchParams.get("limit"), "2");
    const lineage = { proposalRevision: "approved:package:1", provisionalCandidate: 1,
      formSelections: "30 minutes", privateFormSelections: "Private contact" };
    const submission = { slug: identity.slug, talkSlug: "registered", status: "Submitted", etag: "version",
      talkTitleUsed: "Title", abstractUsed: "Abstract", submittedOnUtc: "2026-10-01", lineage };
    await invoke("record_submission", submission);
    assert.deepEqual(JSON.parse(requests[5].init.body).lineage, lineage);
    assert.equal((await invoke("record_submission", { ...submission, lineage: { ...lineage, provisionalCandidate: 0 } })).isError, true);
    assert.equal(requests.length, 6);
});

test("disconnect during account verification prevents an old callback from linking again", async t => {
  const { send, form, submit, rpc } = setup();
  const checking = Promise.withResolvers(), finish = Promise.withResolvers();
  let reconnecting = false;
  t.mock.method(globalThis, "fetch", async uri => {
    if (new URL(uri).hostname === "login.microsoftonline.com") return Response.json({ access_token: "synthetic-access", refresh_token: "synthetic-refresh", expires_in: 3600 });
    if (reconnecting) {
      checking.resolve();
      await finish.promise;
    }
    return Response.json({ connected: true });
  });
  const signIn = async () => {
    const state = new URL((await submit("/connect")).headers.get("location")).searchParams.get("state");
    return send("/oauth/complete?code=fixture&state=" + state);
  };
  assert.equal((await signIn()).status, 303);
  const disconnect = await form("/disconnect");
  const connect = await form("/connect");
  const state = new URL((await send("/connect", "POST", connect)).headers.get("location")).searchParams.get("state");
  reconnecting = true;
  const callback = send("/oauth/complete?code=fixture&state=" + state);
  await checking.promise;
  assert.equal((await send("/disconnect", "POST", disconnect, undefined, null)).status, 303);
  finish.resolve();
  assert.equal((await callback).status, 409);
  assert.equal((await (await rpc("tools/call", { name: "list_talks" })).json()).result.isError, true);
});
