import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { registerHooks } from 'node:module';
import { test, type TestContext } from 'node:test';
import { fileURLToPath } from 'node:url';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter, Route, Routes } from 'react-router';
import ts from 'typescript';
import { createIdentityApi } from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  type AccountSession,
  type SessionSidStore,
} from '../../src/features/identity/session.ts';

function access(sid: string, token: string, sub = 'user-1') {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, token].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

function createMemorySidStore(initial: string | null = null): SessionSidStore {
  let value = initial;
  return {
    read: () => ({ ok: true, fingerprint: value }),
    write: (fp) => {
      value = fp;
      return true;
    },
    clear: () => {
      value = null;
      return true;
    },
  };
}

// Lightweight DOM harness so React 19 createRoot + act runs real mounted trees
// using only the repo's existing react / react-dom dependencies.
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
  value = '';

  constructor(tag: string, doc: FakeDocument) {
    super(1, tag.toUpperCase(), doc);
    this.tagName = tag.toUpperCase();
  }
  setAttribute(name: string, value: string) {
    this.attributes.set(name, String(value));
    if (name === 'disabled') this.disabled = true;
  }
  getAttribute(name: string) {
    return this.attributes.has(name)
      ? (this.attributes.get(name) ?? null)
      : null;
  }
  removeAttribute(name: string) {
    this.attributes.delete(name);
    if (name === 'disabled') this.disabled = false;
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
    this.dispatchEvent(new Event('click', { bubbles: true, cancelable: true }));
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

let uiLoader:
  | Promise<{
      AccountPage: (props: {
        switching?: boolean;
        onSignedOut?: () => void;
      }) => ReactNode;
      LoginPage: () => ReactNode;
      AccountSessionProvider: (props: {
        enabled?: boolean;
        api?: ReturnType<typeof createIdentityApi>;
        lock?: <T>(op: () => Promise<T>) => Promise<T>;
        sidStore?: SessionSidStore;
        children?: ReactNode;
      }) => ReactNode;
      AccountSessionScope: (props: {
        session: AccountSession;
        children?: ReactNode;
      }) => ReactNode;
    }>
  | undefined;

function loadUi() {
  if (!uiLoader) {
    registerHooks({
      resolve(specifier, context, nextResolve) {
        if (specifier.endsWith('.css')) {
          return {
            shortCircuit: true,
            url: new URL('./__tronee_empty_css__.mjs', import.meta.url).href,
          };
        }
        if (
          context.parentURL?.includes('/src/features/identity/') &&
          specifier.startsWith('./') &&
          !specifier.endsWith('.ts') &&
          !specifier.endsWith('.tsx')
        ) {
          for (const ext of ['.tsx', '.ts']) {
            try {
              return nextResolve(specifier + ext, context);
            } catch {
              /* Try next extension. */
            }
          }
        }
        return nextResolve(specifier, context);
      },
      load(url, context, nextLoad) {
        if (url.endsWith('/__tronee_empty_css__.mjs')) {
          return { shortCircuit: true, format: 'module', source: 'export {};' };
        }
        if (url.endsWith('.tsx')) {
          const filename = fileURLToPath(url);
          const source = readFileSync(filename, 'utf8');
          const out = ts.transpileModule(source, {
            fileName: filename,
            compilerOptions: {
              module: ts.ModuleKind.ESNext,
              target: ts.ScriptTarget.ES2022,
              jsx: ts.JsxEmit.ReactJSX,
            },
          });
          return {
            shortCircuit: true,
            format: 'module',
            source: out.outputText,
          };
        }
        return nextLoad(url, context);
      },
    });
    uiLoader = Promise.all([
      import('../../src/features/identity/AccountPages.tsx'),
      import('../../src/features/identity/AccountSession.tsx'),
    ]).then(([pages, sessionUi]) => ({
      AccountPage: pages.AccountPage as unknown as (props: {
        switching?: boolean;
        onSignedOut?: () => void;
      }) => ReactNode,
      LoginPage: pages.LoginPage as unknown as () => ReactNode,
      AccountSessionProvider:
        sessionUi.AccountSessionProvider as unknown as (props: {
          enabled?: boolean;
          api?: ReturnType<typeof createIdentityApi>;
          lock?: <T>(op: () => Promise<T>) => Promise<T>;
          sidStore?: SessionSidStore;
          children?: ReactNode;
        }) => ReactNode,
      AccountSessionScope: sessionUi.AccountSessionScope as unknown as (props: {
        session: AccountSession;
        children?: ReactNode;
      }) => ReactNode,
    }));
  }
  return uiLoader;
}

async function flushUi() {
  await act(async () => {
    for (let i = 0; i < 12; i++) await Promise.resolve();
  });
}

const credentials = {
  email: 'synth@example.invalid',
  password: ['synthetic', 'account'].join('-'),
};
const profileA = {
  id: 'synth-user-a',
  email: 'synth-a@example.invalid',
  displayName: 'Nguyễn Minh Thử',
};
const profileB = {
  id: 'synth-user-b',
  email: 'synth-b@example.invalid',
  displayName: 'Trần Bảo An',
};
const workspaces = {
  allowedWorkspaces: ['tenant'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

test('Finding 5 (mounted React): AccountSessionProvider enabled true -> false -> true keeps consumer subscribed so 401 hides profile', async (t) => {
  const { container } = installDom(t);
  const { AccountPage, AccountSessionProvider } = await loadUi();
  let revoked = false;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      if (revoked) return new Response(null, { status: 401 });
      return Response.json(access('sid-a', 't1', profileA.id));
    }
    if (revoked) return new Response(null, { status: 401 });
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    return new Response(null, { status: 401 });
  });
  const sidStore = createMemorySidStore();

  function Tree({ enabled }: { enabled: boolean }) {
    return createElement(
      AccountSessionProvider,
      { enabled, api, lock: (op) => op(), sidStore },
      createElement(
        MemoryRouter,
        { initialEntries: ['/tai-khoan'] },
        createElement(
          Routes,
          null,
          createElement(Route, {
            path: '/tai-khoan',
            element: createElement(AccountPage, {}),
          }),
          createElement(Route, {
            path: '/dang-nhap',
            element: createElement('p', null, 'LOGIN-ROUTE'),
          }),
        ),
      ),
    );
  }

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(createElement(Tree, { enabled: true }));
    });
    await flushUi();
    assert.ok(container.textContent.includes(profileA.displayName));
    assert.ok(container.textContent.includes(profileA.email));

    // Disable provider (enabled=false) without unmounting the consumer tree.
    await act(async () => {
      root.render(createElement(Tree, { enabled: false }));
    });
    await flushUi();

    // Server revokes the session while provider is disabled.
    revoked = true;

    // Re-enable provider (enabled=true) on the SAME mounted React tree.
    await act(async () => {
      root.render(createElement(Tree, { enabled: true }));
    });
    await flushUi();

    // Consumer MUST receive the 401 update and immediately hide profile A!
    assert.equal(container.textContent.includes(profileA.displayName), false);
    assert.equal(container.textContent.includes(profileA.email), false);
    assert.ok(
      container.textContent.includes('Phiên của bạn đã kết thúc') ||
        container.textContent.includes('LOGIN-ROUTE'),
    );
  } finally {
    await act(async () => {
      root.unmount();
    });
  }
});

test('Finding 6 (mounted React): logout disables/hides retry while HTTP is pending and calls onSignedOut and navigation strictly once per attempt', async (t) => {
  const { container } = installDom(t);
  const { AccountPage, AccountSessionScope } = await loadUi();

  let resolveLogout!: (response: Response) => void;
  let logoutCalls = 0;
  let failFirst = true;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', profileA.id));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/logout') {
      logoutCalls++;
      if (failFirst) {
        failFirst = false;
        return new Response(null, { status: 503 });
      }
      return await new Promise<Response>((resolve) => {
        resolveLogout = resolve;
      });
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore: createMemorySidStore(),
  });
  await session.login(credentials);

  let signedOutCalls = 0;
  let homeMounts = 0;
  function HomeMarker() {
    homeMounts++;
    return createElement('p', null, 'HOME-SIGNED-OUT');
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
            { initialEntries: ['/tai-khoan'] },
            createElement(
              Routes,
              null,
              createElement(Route, {
                path: '/tai-khoan',
                element: createElement(AccountPage, {
                  onSignedOut: () => {
                    signedOutCalls++;
                  },
                }),
              }),
              createElement(Route, {
                path: '/',
                element: createElement(HomeMarker),
              }),
            ),
          ),
        ),
      );
    });
    await flushUi();

    // First click "Đăng xuất" -> fails 503 -> logout-error with profile hidden.
    const logoutBtn = findButton(container, 'Đăng xuất');
    assert.ok(logoutBtn);
    await act(async () => {
      logoutBtn.click();
    });
    await flushUi();
    assert.equal(session.snapshot().kind, 'logout-error');
    assert.equal(container.textContent.includes(profileA.displayName), false);
    assert.equal(signedOutCalls, 0);

    // Click "Thử lại thu hồi" -> enters signing-out while HTTP 204 is in flight.
    const retryBtn = findButton(container, 'Thử lại thu hồi');
    assert.ok(retryBtn);
    await act(async () => {
      retryBtn.click();
    });
    await flushUi();
    assert.equal(session.snapshot().kind, 'signing-out');

    // While HTTP is pending, retry button must NOT be clickable (hidden/disabled).
    const retryWhilePending = findButton(container, 'Thử lại thu hồi');
    assert.equal(
      retryWhilePending === null || retryWhilePending.disabled,
      true,
      'retry button must be hidden or disabled during signing-out',
    );

    // Even if session.logout() is invoked concurrently before 204 arrives,
    // both share the same logout id and UI completes strictly ONCE!
    await act(async () => {
      const concurrentCall = session.logout();
      resolveLogout(new Response(null, { status: 204 }));
      await concurrentCall;
      for (let i = 0; i < 12; i++) await Promise.resolve();
    });

    assert.equal(logoutCalls, 2);
    assert.equal(signedOutCalls, 1);
    assert.equal(homeMounts, 1);
    assert.ok(container.textContent.includes('HOME-SIGNED-OUT'));
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('Findings 2, 3 & 7 (mounted React): unexpected 2xx never completes, superseded retry moves to expired without revoking B, 401+503 shows error recovery, and empty cookie jar opens as guest', async (t) => {
  const { container } = installDom(t);
  const {
    AccountPage,
    LoginPage,
    AccountSessionProvider,
    AccountSessionScope,
  } = await loadUi();

  // 1. Finding 7: empty cookie jar opens in guest state (LoginPage shows no expired banner).
  const emptyApi = createIdentityApi(async () =>
    Response.json({ code: 'session_invalid' }, { status: 401 }),
  );
  const root1 = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root1.render(
        createElement(
          AccountSessionProvider,
          {
            enabled: true,
            api: emptyApi,
            lock: (op) => op(),
            sidStore: createMemorySidStore(),
          },
          createElement(
            MemoryRouter,
            { initialEntries: ['/dang-nhap'] },
            createElement(LoginPage),
          ),
        ),
      );
    });
    await flushUi();
    assert.equal(
      container.textContent.includes('Tiếp tục với phiên hiện tại'),
      false,
    );
    assert.equal(
      container.textContent.includes('Phiên của bạn đã kết thúc'),
      false,
    );
  } finally {
    await act(async () => {
      root1.unmount();
    });
  }

  // 2. Unexpected 200/202, superseded retry -> expired -> UI resume B, and 401 + refresh 503 -> error.
  const sharedStore = createMemorySidStore();
  let logoutStatus: 200 | 202 = 200;
  let serverUser: 'a' | 'b' = 'a';
  let force401And503 = false;
  let logoutHttpCount = 0;

  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') {
      return Response.json(
        access(
          serverUser === 'a' ? 'sid-a' : 'sid-b',
          't1',
          serverUser === 'a' ? profileA.id : profileB.id,
        ),
      );
    }
    if (path === '/api/auth/refresh') {
      if (force401And503) return new Response(null, { status: 503 });
      return Response.json(
        access(
          serverUser === 'a' ? 'sid-a' : 'sid-b',
          't2',
          serverUser === 'a' ? profileA.id : profileB.id,
        ),
      );
    }
    if (path === '/api/auth/me') {
      if (force401And503) return new Response(null, { status: 401 });
      return Response.json(serverUser === 'a' ? profileA : profileB);
    }
    if (path === '/api/auth/workspaces') {
      if (force401And503) throw new TypeError('network down');
      return Response.json(workspaces);
    }
    if (path === '/api/auth/logout') {
      logoutHttpCount++;
      return new Response(null, { status: logoutStatus });
    }
    return new Response(null, { status: 401 });
  });

  const sessionA = createAccountSession(api, (op) => op(), undefined, {
    sidStore: sharedStore,
  });
  const sessionB = createAccountSession(api, (op) => op(), undefined, {
    sidStore: sharedStore,
  });
  await sessionA.login(credentials);

  let signedOutCalls = 0;
  const root2 = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root2.render(
        createElement(
          AccountSessionScope,
          { session: sessionA },
          createElement(
            MemoryRouter,
            { initialEntries: ['/tai-khoan'] },
            createElement(AccountPage, {
              onSignedOut: () => {
                signedOutCalls++;
              },
            }),
          ),
        ),
      );
    });
    await flushUi();
    assert.ok(container.textContent.includes(profileA.displayName));

    // Unexpected 200 -> logout-error, profile hidden, onSignedOut = 0.
    await act(async () => {
      findButton(container, 'Đăng xuất')!.click();
    });
    await flushUi();
    assert.equal(sessionA.snapshot().kind, 'logout-error');
    assert.equal(container.textContent.includes(profileA.displayName), false);
    assert.equal(signedOutCalls, 0);
    assert.ok(findButton(container, 'Tiếp tục phiên'));

    // Unexpected 202 on retry -> still logout-error, onSignedOut = 0.
    logoutStatus = 202;
    await act(async () => {
      findButton(container, 'Thử lại thu hồi')!.click();
    });
    await flushUi();
    assert.equal(sessionA.snapshot().kind, 'logout-error');
    assert.equal(signedOutCalls, 0);
    const countBeforeSuperseded = logoutHttpCount;

    // Sibling tab logs in as B -> sidStore switches to sid-b.
    serverUser = 'b';
    await sessionB.login(credentials);

    // Retry logout on A -> superseded: ZERO HTTP logout sent, transitions to expired,
    // shows "Tiếp tục với phiên hiện tại" and "Đăng nhập lại", onSignedOut = 0!
    await act(async () => {
      findButton(container, 'Thử lại thu hồi')!.click();
    });
    await flushUi();
    assert.equal(logoutHttpCount, countBeforeSuperseded);
    assert.equal(signedOutCalls, 0);
    assert.equal(sessionA.snapshot().kind, 'expired');
    assert.equal(container.textContent.includes(profileA.displayName), false);
    const continueBtn = findButton(container, 'Tiếp tục với phiên hiện tại');
    assert.ok(continueBtn);

    // Clicking "Tiếp tục với phiên hiện tại" loads account B cleanly.
    await act(async () => {
      continueBtn.click();
    });
    await flushUi();
    assert.equal(sessionA.snapshot().kind, 'active');
    assert.ok(container.textContent.includes(profileB.displayName));

    // 401 + refresh 503 hides B immediately and shows error recovery ("Thử lại phiên").
    force401And503 = true;
    await act(async () => {
      await sessionA.recheck();
    });
    await flushUi();
    assert.equal(sessionA.snapshot().kind, 'error');
    assert.equal(container.textContent.includes(profileB.displayName), false);
    assert.ok(findButton(container, 'Thử lại phiên'));
  } finally {
    await act(async () => {
      root2.unmount();
    });
    sessionA.dispose();
    sessionB.dispose();
  }
});
