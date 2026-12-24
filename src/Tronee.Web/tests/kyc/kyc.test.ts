import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import { createAccountRequest } from '../../src/features/identity/accountRequest.ts';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  type AccountSession,
} from '../../src/features/identity/session.ts';
import {
  completeKycSession,
  getKycStatus,
  startKycSession,
} from '../../src/features/kyc/kycApi.ts';
import { openApp } from '../identity/app.ts';
import { loadTsx } from '../identity/dom.ts';

function access(sid: string, token: string, sub = 'user-kyc-1') {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, token].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

const sampleNotice = 'Mô phỏng, không phải xác minh danh tính thật';

const sampleSession = {
  sessionId: '11111111-2222-3333-4444-555555555555',
  provider: 'Simulated',
  providerSessionId: 'sim-session-11111111222233334444555555555555',
  status: 'InProgress',
  startedAt: '2026-12-23T13:37:00Z',
  expiresAt: '2026-12-23T14:07:00Z',
  completedAt: null,
};

const sampleIdentity = {
  provider: 'Simulated',
  providerReference: 'sim-result-11111111222233334444555555555555',
  legalName: 'Người dùng mô phỏng A1B2C3D4',
  documentType: 'CCCD',
  issuingCountry: 'VN',
  documentExpiresOn: '2028-12-23',
  verifiedAt: '2026-12-23T13:38:00Z',
  revokedAt: null,
  isExpired: false,
};

const profileA = {
  id: 'user-kyc-1',
  email: 'kyc-user@example.invalid',
  displayName: 'Nguyễn Văn Thử',
  role: 'Tenant',
  verifiedAt: '2026-12-20T08:00:00Z',
};

const tenantWorkspaces = {
  allowedWorkspaces: ['tenant'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

const credentials = {
  email: 'kyc-user@example.invalid',
  password: ['synthetic', 'kyc', 'password'].join('-'),
};

// Lightweight DOM harness matching tests/identity/accountPages.test.ts.
class FakeNode {
  readonly nodeType: number;
  readonly nodeName: string;
  ownerDocument: FakeDocument;
  parentNode: FakeNode | null = null;
  childNodes: FakeNode[] = [];
  private listeners = new Map<
    string,
    Set<EventListenerOrEventListenerObject>
  >();

  constructor(nodeType: number, nodeName: string, doc: FakeDocument | null) {
    this.nodeType = nodeType;
    this.nodeName = nodeName;
    this.ownerDocument = doc ?? (this as unknown as FakeDocument);
  }
  get parentElement() {
    return this.parentNode && this.parentNode.nodeType === 1
      ? (this.parentNode as FakeElement)
      : null;
  }
  get firstChild(): FakeNode | null {
    return this.childNodes[0] ?? null;
  }
  get lastChild(): FakeNode | null {
    return this.childNodes[this.childNodes.length - 1] ?? null;
  }
  get nextSibling(): FakeNode | null {
    if (!this.parentNode) return null;
    const idx = this.parentNode.childNodes.indexOf(this);
    return idx >= 0 ? (this.parentNode.childNodes[idx + 1] ?? null) : null;
  }
  get previousSibling(): FakeNode | null {
    if (!this.parentNode) return null;
    const idx = this.parentNode.childNodes.indexOf(this);
    return idx > 0 ? (this.parentNode.childNodes[idx - 1] ?? null) : null;
  }
  appendChild<T extends FakeNode>(child: T): T {
    if (child.parentNode) child.parentNode.removeChild(child);
    child.parentNode = this;
    this.childNodes.push(child);
    return child;
  }
  insertBefore<T extends FakeNode>(child: T, before: FakeNode | null): T {
    if (!before) return this.appendChild(child);
    if (child.parentNode) child.parentNode.removeChild(child);
    const idx = this.childNodes.indexOf(before);
    child.parentNode = this;
    if (idx < 0) this.childNodes.push(child);
    else this.childNodes.splice(idx, 0, child);
    return child;
  }
  removeChild<T extends FakeNode>(child: T): T {
    const idx = this.childNodes.indexOf(child);
    if (idx >= 0) {
      this.childNodes.splice(idx, 1);
      child.parentNode = null;
    }
    return child;
  }
  addEventListener(type: string, fn: EventListenerOrEventListenerObject) {
    let set = this.listeners.get(type);
    if (!set) {
      set = new Set();
      this.listeners.set(type, set);
    }
    set.add(fn);
  }
  removeEventListener(type: string, fn: EventListenerOrEventListenerObject) {
    this.listeners.get(type)?.delete(fn);
  }
  dispatchEvent(event: Event): boolean {
    Object.defineProperty(event, 'target', { configurable: true, value: this });
    this.invokeListeners(event);
    let cur = this.parentNode;
    while (cur && event.bubbles && !event.cancelBubble) {
      cur.invokeListeners(event);
      cur = cur.parentNode;
    }
    return !event.defaultPrevented;
  }
  private invokeListeners(event: Event) {
    Object.defineProperty(event, 'currentTarget', {
      configurable: true,
      value: this,
    });
    const set = this.listeners.get(event.type);
    if (!set) return;
    for (const fn of [...set]) {
      if (typeof fn === 'function') fn.call(this, event);
      else fn.handleEvent(event);
    }
  }
  get textContent(): string {
    return this.childNodes.map((c) => c.textContent).join('');
  }
  set textContent(value: string) {
    for (const c of this.childNodes) c.parentNode = null;
    this.childNodes = [];
    if (value) this.appendChild(this.ownerDocument.createTextNode(value));
  }
}

class FakeText extends FakeNode {
  private _data: string;
  constructor(data: string, doc: FakeDocument) {
    super(3, '#text', doc);
    this._data = String(data);
  }
  get nodeValue() {
    return this._data;
  }
  set nodeValue(v: string) {
    this._data = String(v);
  }
  get data() {
    return this._data;
  }
  set data(v: string) {
    this._data = String(v);
  }
  override get textContent() {
    return this._data;
  }
  override set textContent(v: string) {
    this._data = String(v);
  }
}

class FakeComment extends FakeNode {
  data: string;
  constructor(data: string, doc: FakeDocument) {
    super(8, '#comment', doc);
    this.data = String(data);
  }
  override get textContent() {
    return '';
  }
}

class FakeElement extends FakeNode {
  readonly tagName: string;
  readonly namespaceURI = 'http://www.w3.org/1999/xhtml';
  readonly attributes = new Map<string, string>();
  readonly style: Record<string, string> = {};
  disabled = false;
  checked = false;
  value = '';
  type = '';
  name = '';

  constructor(tag: string, doc: FakeDocument) {
    super(1, tag.toUpperCase(), doc);
    this.tagName = tag.toUpperCase();
  }
  setAttribute(name: string, value: string) {
    this.attributes.set(name, String(value));
    if (name === 'disabled') this.disabled = true;
    if (name === 'type') this.type = String(value);
    if (name === 'name') this.name = String(value);
    if (name === 'value') this.value = String(value);
    if (name === 'checked') this.checked = true;
  }
  getAttribute(name: string) {
    return this.attributes.has(name)
      ? (this.attributes.get(name) ?? null)
      : null;
  }
  removeAttribute(name: string) {
    this.attributes.delete(name);
    if (name === 'disabled') this.disabled = false;
    if (name === 'checked') this.checked = false;
  }
  hasAttribute(name: string) {
    return this.attributes.has(name);
  }
  get className() {
    return this.getAttribute('class') ?? '';
  }
  set className(v: string) {
    this.setAttribute('class', v);
  }
  focus() {
    this.ownerDocument.activeElement = this;
  }
  blur() {
    if (this.ownerDocument.activeElement === this) {
      this.ownerDocument.activeElement = null;
    }
  }
  click() {
    if (this.disabled) return;
    if (this.tagName === 'INPUT' && this.type === 'radio') {
      this.checked = true;
      this.dispatchEvent(
        new Event('click', { bubbles: true, cancelable: true }),
      );
      this.dispatchEvent(new Event('change', { bubbles: true }));
      return;
    }
    const ev = new Event('click', { bubbles: true, cancelable: true });
    this.dispatchEvent(ev);
    if (
      !ev.defaultPrevented &&
      this.tagName === 'BUTTON' &&
      (this.getAttribute('type') ?? 'submit') === 'submit'
    ) {
      let cur = this.parentElement;
      while (cur && cur.tagName !== 'FORM') cur = cur.parentElement;
      if (cur) {
        cur.dispatchEvent(
          new Event('submit', { bubbles: true, cancelable: true }),
        );
      }
    }
  }
  querySelectorAll(tag: string): FakeElement[] {
    const out: FakeElement[] = [];
    const want = tag.toUpperCase();
    const walk = (node: FakeNode) => {
      for (const c of node.childNodes) {
        if (c instanceof FakeElement) {
          if (c.tagName === want) out.push(c);
          walk(c);
        }
      }
    };
    walk(this);
    return out;
  }
}

class FakeIFrameElement extends FakeElement {}

class FakeDocument extends FakeNode {
  readonly documentElement: FakeElement;
  readonly head: FakeElement;
  readonly body: FakeElement;
  activeElement: FakeElement | null;
  visibilityState: DocumentVisibilityState = 'visible';
  readonly defaultView = globalThis;

  constructor() {
    super(9, '#document', null);
    this.documentElement = new FakeElement('html', this);
    this.head = new FakeElement('head', this);
    this.body = new FakeElement('body', this);
    this.documentElement.appendChild(this.head);
    this.documentElement.appendChild(this.body);
    this.appendChild(this.documentElement);
    this.activeElement = this.body;
  }
  createElement(tag: string) {
    return new FakeElement(tag, this);
  }
  createElementNS(_ns: string, tag: string) {
    return new FakeElement(tag, this);
  }
  createTextNode(text: string) {
    return new FakeText(text, this);
  }
  createComment(text: string) {
    return new FakeComment(text, this);
  }
}

function installDom(t: TestContext) {
  const doc = new FakeDocument();
  const winListeners = new Map<string, Set<EventListener>>();
  const install = (name: string, value: unknown) => {
    const saved = Object.getOwnPropertyDescriptor(globalThis, name);
    Object.defineProperty(globalThis, name, { configurable: true, value });
    t.after(() => {
      if (saved) Object.defineProperty(globalThis, name, saved);
      else Reflect.deleteProperty(globalThis, name);
    });
  };
  install('IS_REACT_ACT_ENVIRONMENT', true);
  install('document', doc);
  install('window', globalThis);
  install('HTMLElement', FakeElement);
  install('HTMLIFrameElement', FakeIFrameElement);
  install('Node', FakeNode);
  install('Element', FakeElement);
  install('Text', FakeText);
  install('addEventListener', (type: string, fn: EventListener) => {
    let set = winListeners.get(type);
    if (!set) {
      set = new Set();
      winListeners.set(type, set);
    }
    set.add(fn);
  });
  install('removeEventListener', (type: string, fn: EventListener) => {
    winListeners.get(type)?.delete(fn);
  });
  const container = doc.createElement('div');
  doc.body.appendChild(container);
  return { doc, container };
}

function findButton(container: FakeElement, label: string) {
  return (
    container
      .querySelectorAll('button')
      .find((b) => b.textContent.trim() === label) ?? null
  );
}

async function flushUi() {
  // React renders when act ends, so a reload started by a render needs
  // another round.
  for (let round = 0; round < 4; round++) {
    await act(async () => {
      await new Promise((resolve) => setImmediate(resolve));
      await new Promise((resolve) => setImmediate(resolve));
    });
  }
}

let uiLoader:
  | Promise<{
      KycPage: () => ReactNode;
      AccountSessionScope: (props: {
        session: AccountSession;
        children?: ReactNode;
      }) => ReactNode;
    }>
  | undefined;

function loadUi() {
  if (!uiLoader) {
    loadTsx();
    uiLoader = Promise.all([
      import('../../src/features/kyc/KycPage.tsx'),
      import('../../src/features/identity/AccountSession.tsx'),
    ]).then(([kycUi, sessionUi]) => ({
      KycPage: kycUi.KycPage as unknown as () => ReactNode,
      AccountSessionScope: sessionUi.AccountSessionScope as unknown as (props: {
        session: AccountSession;
        children?: ReactNode;
      }) => ReactNode,
    }));
  }
  return uiLoader;
}

async function signedInSession(
  handler: (path: string, init?: RequestInit) => Promise<Response> | Response,
) {
  const api = createIdentityApi(async (input, init) => {
    const path = typeof input === 'string' ? input : input.toString();
    if (path === '/api/auth/login') {
      return Response.json(access('sid-kyc', 'tok-1', profileA.id));
    }
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(tenantWorkspaces);
    return handler(path, init);
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const snap = session.snapshot();
  assert.equal(snap.kind, 'active');
  return {
    session,
    request: createAccountRequest(session, snap.account.session),
  };
}

test('kycApi: getKycStatus returns unavailable on 404 when simulation is disabled', async () => {
  const { session, request } = await signedInSession(
    () => new Response(null, { status: 404 }),
  );
  try {
    const result = await getKycStatus(request);
    assert.deepEqual(result, { kind: 'unavailable' });
  } finally {
    session.dispose();
  }
});

test('kycApi: rejects malformed status and session responses with 502 response_invalid', async () => {
  const { session, request } = await signedInSession((path) => {
    if (path === '/api/kyc/status') {
      return Response.json({
        simulated: false,
        notice: sampleNotice,
        hasCurrentKyc: true,
        status: 'Verified',
        identity: null,
        activeSession: null,
      });
    }
    if (path === '/api/kyc/sessions') {
      return Response.json({ simulated: true, notice: sampleNotice });
    }
    return Response.json({ simulated: true, notice: sampleNotice });
  });
  try {
    await assert.rejects(
      () => getKycStatus(request),
      (err: unknown) =>
        err instanceof IdentityError &&
        err.status === 502 &&
        err.code === 'response_invalid',
    );
    await assert.rejects(
      () => startKycSession(request),
      (err: unknown) =>
        err instanceof IdentityError &&
        err.status === 502 &&
        err.code === 'response_invalid',
    );
    await assert.rejects(
      () => completeKycSession(request, sampleSession.sessionId, 'Approved'),
      (err: unknown) =>
        err instanceof IdentityError &&
        err.status === 502 &&
        err.code === 'response_invalid',
    );
  } finally {
    session.dispose();
  }
});

test('KycPage: shows simulated notice, starts session, prevents duplicate complete submit, and displays Verified result', async (t) => {
  const { container } = installDom(t);
  const { KycPage, AccountSessionScope } = await loadUi();

  let startCalls = 0;
  let completeCalls = 0;
  let capturedBody: unknown = null;
  const completeGate = deferred<Response>();

  const { session } = await signedInSession(async (path, init) => {
    if (path === '/api/kyc/status') {
      return Response.json({
        simulated: true,
        notice: sampleNotice,
        hasCurrentKyc: false,
        status: 'Unverified',
        identity: null,
        activeSession: null,
      });
    }
    if (path === '/api/kyc/sessions' && init?.method === 'POST') {
      startCalls++;
      return Response.json(
        {
          simulated: true,
          notice: sampleNotice,
          reused: false,
          session: sampleSession,
        },
        { status: 201 },
      );
    }
    if (
      path === `/api/kyc/sessions/${sampleSession.sessionId}/complete` &&
      init?.method === 'POST'
    ) {
      completeCalls++;
      capturedBody = JSON.parse(String(init.body));
      return await completeGate.promise;
    }
    return new Response(null, { status: 404 });
  });

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(
            MemoryRouter,
            { initialEntries: ['/kyc'] },
            createElement(
              Routes,
              null,
              createElement(Route, {
                path: '/kyc',
                element: createElement(KycPage),
              }),
            ),
          ),
        ),
      );
    });
    await flushUi();

    assert.ok(container.textContent.includes('Mô phỏng'));
    assert.ok(container.textContent.includes(sampleNotice));
    const startBtn = findButton(container, 'Bắt đầu xác minh mô phỏng');
    assert.ok(startBtn, 'Start KYC button must render');

    await act(async () => {
      startBtn.click();
    });
    await flushUi();
    assert.equal(startCalls, 1);

    const submitBtn = findButton(container, 'Hoàn tất kịch bản');
    assert.ok(submitBtn, 'Complete scenario button must render');

    // Double click while request is in flight: only one POST must be sent.
    await act(async () => {
      submitBtn.click();
      submitBtn.click();
    });
    await flushUi();
    assert.equal(completeCalls, 1);
    assert.deepEqual(capturedBody, { scenario: 'Approved' });

    await act(async () => {
      completeGate.resolve(
        Response.json({
          simulated: true,
          notice: sampleNotice,
          scenario: 'Approved',
          hasCurrentKyc: true,
          status: 'Verified',
          session: {
            ...sampleSession,
            status: 'Succeeded',
            completedAt: '2026-12-23T13:38:00Z',
          },
          identity: sampleIdentity,
        }),
      );
    });
    await flushUi();

    assert.ok(container.textContent.includes('Đã xác minh'));
    assert.ok(container.textContent.includes(sampleIdentity.legalName));
    assert.ok(container.textContent.includes('Mô phỏng'));
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('KycPage: renders unavailable notice when API returns 404 (Kyc:Mode disabled)', async (t) => {
  const { container } = installDom(t);
  const { KycPage, AccountSessionScope } = await loadUi();
  const { session } = await signedInSession(
    () => new Response(null, { status: 404 }),
  );

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(
            MemoryRouter,
            { initialEntries: ['/kyc'] },
            createElement(KycPage),
          ),
        ),
      );
    });
    await flushUi();
    assert.ok(container.textContent.includes('chưa khả dụng'));
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('KycPage: redirects to /dang-nhap when session expires', async (t) => {
  const { container } = installDom(t);
  const { KycPage, AccountSessionScope } = await loadUi();

  const api = createIdentityApi(async (input) => {
    const path = typeof input === 'string' ? input : input.toString();
    if (path === '/api/auth/login') {
      return Response.json(access('sid-exp', 'tok-1', profileA.id));
    }
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(tenantWorkspaces);
    return Response.json({ code: 'session_invalid' }, { status: 401 });
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);

  let loginLocation = '';
  function LoginSpy() {
    const loc = useLocation();
    loginLocation = loc.pathname + loc.search;
    return createElement('p', null, 'LOGIN-DEST');
  }

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(
            MemoryRouter,
            { initialEntries: ['/kyc?source=property'] },
            createElement(
              Routes,
              null,
              createElement(Route, {
                path: '/kyc',
                element: createElement(KycPage),
              }),
              createElement(Route, {
                path: '/dang-nhap',
                element: createElement(LoginSpy),
              }),
            ),
          ),
        ),
      );
    });
    await flushUi();

    assert.ok(container.textContent.includes('LOGIN-DEST'));
    assert.equal(loginLocation, '/dang-nhap');
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('KycPage: aborts in-flight status read when unmounting', async (t) => {
  const { container } = installDom(t);
  const { KycPage, AccountSessionScope } = await loadUi();
  let aborted = false;
  const gate = deferred<Response>();

  const { session } = await signedInSession((path, init) => {
    if (path === '/api/kyc/status') {
      init?.signal?.addEventListener('abort', () => {
        aborted = true;
      });
      return gate.promise;
    }
    return new Response(null, { status: 404 });
  });

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(
            MemoryRouter,
            { initialEntries: ['/kyc'] },
            createElement(KycPage),
          ),
        ),
      );
    });
    await flushUi();
    await act(async () => {
      root.unmount();
    });
    assert.equal(aborted, true);
  } finally {
    gate.resolve(new Response(null, { status: 404 }));
    session.dispose();
  }
});

test('KycPage: an ended session leads back to starting a new one', async (t) => {
  const { container } = installDom(t);
  const { KycPage, AccountSessionScope } = await loadUi();
  let ended = false;
  const { session } = await signedInSession((path) => {
    if (path === '/api/kyc/status') {
      return Response.json({
        simulated: true,
        notice: sampleNotice,
        hasCurrentKyc: false,
        status: ended ? 'Unverified' : 'Pending',
        identity: null,
        activeSession: ended ? null : sampleSession,
      });
    }
    ended = true;
    return Response.json({ code: 'kyc_session_expired' }, { status: 409 });
  });
  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(MemoryRouter, null, createElement(KycPage)),
        ),
      );
    });
    await flushUi();
    await act(async () => findButton(container, 'Hoàn tất kịch bản')?.click());
    await flushUi();
    assert.ok(ended);
    assert.ok(container.textContent.includes('đã hết hạn'));
    assert.ok(findButton(container, 'Bắt đầu xác minh mô phỏng'));
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

for (const cause of ['expired', 'rejected'] as const) {
  test(`KycPage: the chosen result survives the renewal of an ${cause} token`, async (t) => {
    const app = await openApp(t, {
      installDom,
      path: '/kyc',
      workspaces: tenantWorkspaces,
      answer: (path) =>
        path.endsWith('/complete')
          ? Response.json({ code: 'kyc_session_conflict' }, { status: 409 })
          : Response.json({
              simulated: true,
              notice: sampleNotice,
              hasCurrentKyc: false,
              status: 'Pending',
              identity: null,
              activeSession: sampleSession,
            }),
    });
    const { container, server } = app;
    const radios = () =>
      container
        .querySelectorAll('input')
        .filter((input) => input.type === 'radio');
    await app.see(() => radios().length === 3, 'the results');
    const rejected = radios()[1];
    await act(async () => rejected?.click());
    const send = async () => {
      const button = container
        .querySelectorAll('button')
        .find((item) => item.getAttribute('type') === 'submit');
      assert.ok(button);
      await act(async () => button.click());
      await app.settle();
    };
    const { length } = server.sent;
    const finish = await app.startCheck(cause);
    if (cause === 'rejected') await send();
    await finish();
    assert.deepEqual(server.sent.slice(length), []);
    if (cause === 'rejected')
      assert.match(container.textContent, /Yêu cầu chưa được gửi/);
    assert.ok(radios()[1] === rejected, 'the form was not mounted again');
    assert.ok(rejected?.checked);
    await send();
    assert.equal(server.sent.length, length + 1);
  });
}

test('KycPage: opened before sign-in, it opens again after it', async (t) => {
  const app = await openApp(t, {
    installDom,
    path: '/kyc',
    signedIn: false,
    workspaces: tenantWorkspaces,
    answer: () => new Response(null, { status: 503 }),
  });
  assert.equal(app.url.pathname, '/dang-nhap');
  app.server.user = 'user-1';
  await app.focusWindow();
  await app.see(() => app.url.pathname === '/kyc', 'the KYC page');
});

const unverified = {
  simulated: true,
  notice: sampleNotice,
  hasCurrentKyc: false,
  status: 'Unverified',
  identity: null,
  activeSession: null,
};

async function openKyc(
  t: TestContext,
  answer: (path: string, init?: RequestInit) => Response | Promise<Response>,
) {
  let dom: ReturnType<typeof installDom> | undefined;
  const app = await openApp(t, {
    installDom: (context) => (dom = installDom(context)),
    path: '/kyc',
    workspaces: tenantWorkspaces,
    answer,
  });
  const press = async (label: string) => {
    const button = findButton(app.container, label);
    assert.ok(button, label);
    await act(async () => button.click());
    await app.settle();
  };
  const focused = () => dom?.doc.activeElement?.textContent;
  return { ...app, press, focused };
}
const started = () =>
  Response.json(
    {
      simulated: true,
      notice: sampleNotice,
      reused: false,
      session: sampleSession,
    },
    { status: 201 },
  );

test('KycPage: the status cannot be reloaded while a session is being created', async (t) => {
  const gate = deferred<Response>();
  const { server, container, press, settle } = await openKyc(t, (path) =>
    path === '/api/kyc/sessions' ? gate.promise : Response.json(unverified),
  );
  await press('Bắt đầu xác minh mô phỏng');
  const { length } = server.sent;
  const reload = findButton(container, 'Tải lại trạng thái');
  assert.equal(reload?.disabled, true);
  await press('Tải lại trạng thái');
  assert.equal(server.sent.length, length);
  await act(async () => gate.resolve(started()));
  await settle();
  assert.ok(findButton(container, 'Hoàn tất kịch bản'));
});

for (const [scenario, radio, answer, shown] of [
  [
    'Rejected',
    1,
    { status: 'Unverified', identity: null, session: 'Failed' },
    [/Chưa xác minh/, /Đã hoàn tất phiên mô phỏng: Bị từ chối/],
  ],
  [
    'ExpiredDocument',
    2,
    {
      status: 'Expired',
      identity: {
        ...sampleIdentity,
        documentExpiresOn: '2026-12-22',
        isExpired: true,
      },
      session: 'Expired',
    },
    [
      /Giấy tờ đã hết hạn/,
      /22\/12\/2026 \(Đã hết hạn\)/,
      /Đã hoàn tất phiên mô phỏng: Giấy tờ đã hết hạn/,
    ],
  ],
] as const)
  test(`KycPage: ${scenario} shows its result, gives no way to submit and moves the focus`, async (t) => {
    const bodies: unknown[] = [];
    const { container, press, focused } = await openKyc(t, (path, init) => {
      if (path === '/api/kyc/sessions') return started();
      if (!path.endsWith('/complete')) return Response.json(unverified);
      bodies.push(JSON.parse(String(init?.body)));
      return Response.json({
        simulated: true,
        notice: sampleNotice,
        scenario,
        hasCurrentKyc: false,
        status: answer.status,
        identity: answer.identity,
        session: {
          ...sampleSession,
          status: answer.session,
          completedAt: '2026-12-23T13:38:00Z',
        },
      });
    });
    await press('Bắt đầu xác minh mô phỏng');
    assert.equal(focused(), 'Chọn kịch bản mô phỏng');
    const option = container
      .querySelectorAll('input')
      .filter((input) => input.type === 'radio')[radio];
    await act(async () => option?.click());
    await press('Hoàn tất kịch bản');
    assert.deepEqual(bodies, [{ scenario }]);
    for (const text of shown) assert.match(container.textContent, text);
    assert.equal(focused(), 'Trạng thái hiện tại');
    assert.ok(findButton(container, 'Bắt đầu xác minh mô phỏng'));
    assert.ok(
      !container
        .querySelectorAll('a')
        .some((link) => link.getAttribute('href') === '/tai-san/nop-ho-so'),
    );
  });

test('KycPage: opening the page leaves the focus alone', async (t) => {
  const { focused } = await openKyc(t, () =>
    Response.json({
      ...unverified,
      status: 'Pending',
      activeSession: sampleSession,
    }),
  );
  assert.notEqual(focused(), 'Chọn kịch bản mô phỏng');
});

test('KycPage: another account found by the check sees only its own state', async (t) => {
  let owner = 'user-1';
  const { container, server, startCheck } = await openKyc(t, () =>
    Response.json(
      owner === 'user-1'
        ? {
            ...unverified,
            hasCurrentKyc: true,
            status: 'Verified',
            identity: sampleIdentity,
          }
        : unverified,
    ),
  );
  assert.match(container.textContent, /A1B2C3D4/);
  const finish = await startCheck('rejected');
  owner = 'user-2';
  server.user = owner;
  await finish();
  assert.doesNotMatch(container.textContent, /A1B2C3D4/);
  assert.match(container.textContent, /Chưa xác minh/);
  assert.ok(findButton(container, 'Bắt đầu xác minh mô phỏng'));
});
