import assert from 'node:assert/strict';
import type { TestContext } from 'node:test';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import { createIdentityApi } from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  type AccountSession,
} from '../../src/features/identity/session.ts';
import {
  createAccountRequest,
  type AccountRequest,
} from '../../src/features/identity/accountRequest.ts';
import { loadTsx } from '../identity/dom.ts';

export function access(sid: string, token: string, sub = 'user-prop-1') {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, token].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

export function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

export const propertyId = 'cccccccc-1111-2222-3333-444444444444';
export const roomId = 'dddddddd-1111-2222-3333-444444444444';
export const uploadId = 'eeeeeeee-1111-2222-3333-444444444444';

export const landlordProfile = {
  id: 'user-prop-1',
  email: 'landlord@example.invalid',
  displayName: 'Lê Chủ Trọ',
  role: 'Landlord',
  verifiedAt: '2026-12-20T08:00:00Z',
};

export const landlordWorkspaces = {
  allowedWorkspaces: ['tenant', 'landlord'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

export const credentials = {
  email: 'landlord@example.invalid',
  password: ['synthetic', 'landlord', 'password'].join('-'),
};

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

export class FakeElement extends FakeNode {
  readonly tagName: string;
  readonly namespaceURI = 'http://www.w3.org/1999/xhtml';
  readonly attributes = new Map<string, string>();
  readonly style: Record<string, string> = {};
  disabled = false;
  checked = false;
  defaultSelected = false;
  multiple = false;
  defaultValue = '';
  value = '';
  type = '';
  name = '';
  files: File[] | null = null;

  private isSelected = false;
  get selected() {
    return this.isSelected;
  }
  // A single select keeps one option, so React only sets the new one.
  set selected(value: boolean) {
    if (value)
      for (const other of this.parentElement?.querySelectorAll('option') ?? [])
        other.isSelected = false;
    this.isSelected = value;
  }

  get options() {
    return this.querySelectorAll('option');
  }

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
  click() {
    if (this.disabled) return;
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
  querySelector(selector: string): FakeElement | null {
    const name = /^\[name="(.+)"\]$/.exec(selector)?.[1];
    return (
      ['input', 'select', 'textarea']
        .flatMap((tag) => this.querySelectorAll(tag))
        .find((item) => item.name === name) ?? null
    );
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
  // React looks up the other radio buttons of a group from the tree root.
  querySelectorAll(selector: string) {
    const name = /^input\[name="(.+)"\]\[type="radio"\]$/.exec(selector)?.[1];
    return this.body
      .querySelectorAll('input')
      .filter((item) => item.type === 'radio' && item.name === name);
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

export function installDom(t: TestContext) {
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

export function findButton(container: FakeElement, label: string) {
  return (
    container
      .querySelectorAll('button')
      .find((b) => b.textContent.trim() === label) ?? null
  );
}

// React decides at import time, without a DOM, that it cannot hear input
// events. The handler is therefore called with the field as its target.
export function enter(field: FakeElement, value: string) {
  field.value = value;
  const key = Object.keys(field).find((name) =>
    name.startsWith('__reactProps$'),
  );
  const props = (
    field as unknown as Record<
      string,
      { onChange?: (event: { target: FakeElement }) => void }
    >
  )[key ?? ''];
  if (field.disabled || !props?.onChange)
    throw new Error('field is not editable');
  props.onChange({ target: field });
}

export async function flushUi() {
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
      PropertySubmissionPage: (props: {
        mode?: 'create' | 'resubmit';
        catalogFetcher?: typeof fetch;
      }) => ReactNode;
      OwnedPropertiesPage: () => ReactNode;
      PropertyDetailPage: (props: {
        catalogFetcher?: typeof fetch;
      }) => ReactNode;
      AccountSessionScope: (props: {
        session: AccountSession;
        children?: ReactNode;
      }) => ReactNode;
    }>
  | undefined;

export function loadUi() {
  if (!uiLoader) {
    loadTsx();
    uiLoader = Promise.all([
      import('../../src/features/properties/PropertySubmissionPage.tsx'),
      import('../../src/features/properties/OwnedPropertiesPage.tsx'),
      import('../../src/features/properties/PropertyDetailPage.tsx'),
      import('../../src/features/identity/AccountSession.tsx'),
    ]).then(([subUi, listUi, detailUi, sessionUi]) => ({
      PropertySubmissionPage:
        subUi.PropertySubmissionPage as unknown as (props: {
          mode?: 'create' | 'resubmit';
          catalogFetcher?: typeof fetch;
        }) => ReactNode,
      OwnedPropertiesPage:
        listUi.OwnedPropertiesPage as unknown as () => ReactNode,
      PropertyDetailPage: detailUi.PropertyDetailPage as unknown as (props: {
        catalogFetcher?: typeof fetch;
      }) => ReactNode,
      AccountSessionScope: sessionUi.AccountSessionScope as unknown as (props: {
        session: AccountSession;
        children?: ReactNode;
      }) => ReactNode,
    }));
  }
  return uiLoader;
}

export async function signedInSession(
  handler: (path: string, init?: RequestInit) => Promise<Response> | Response,
  workspaces: () => object = () => landlordWorkspaces,
) {
  const api = createIdentityApi(async (input, init) => {
    const path = typeof input === 'string' ? input : input.toString();
    if (path === '/api/auth/login') {
      return Response.json(access('sid-prop', 'tok-1', landlordProfile.id));
    }
    if (path === '/api/auth/me') return Response.json(landlordProfile);
    if (path === '/api/auth/workspaces') return Response.json(workspaces());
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

function Elsewhere() {
  const { pathname } = useLocation();
  return createElement('p', null, `AT ${pathname}`);
}

export async function mount(
  t: TestContext,
  path: string,
  route: string,
  page: ReactNode | ((request: AccountRequest) => ReactNode),
  handler: (path: string, init?: RequestInit) => Promise<Response> | Response,
  workspaces?: () => object,
) {
  // Hooks run in order: the page must unmount before the DOM is removed.
  let cleanup = async () => {};
  t.after(() => cleanup());
  const { container } = installDom(t);
  const { AccountSessionScope } = await loadUi();
  const { session, request } = await signedInSession(handler, workspaces);
  const element = typeof page === 'function' ? page(request) : page;
  const root = createRoot(container as unknown as HTMLElement);
  await act(async () => {
    root.render(
      createElement(
        AccountSessionScope,
        { session },
        createElement(
          MemoryRouter,
          { initialEntries: [path] },
          createElement(
            Routes,
            null,
            createElement(Route, { path: route, element }),
            createElement(Route, {
              path: '*',
              element: createElement(Elsewhere),
            }),
          ),
        ),
      ),
    );
  });
  await flushUi();
  let mounted = true;
  const unmount = async () => {
    if (mounted) await act(async () => root.unmount());
    mounted = false;
  };
  cleanup = async () => {
    await unmount();
    session.dispose();
  };
  return { container, unmount };
}

export async function press(container: FakeElement, label: string) {
  const button = findButton(container, label);
  assert.ok(button, `button ${label}`);
  await act(async () => button.click());
  await flushUi();
}

export async function change(
  container: FakeElement,
  id: string,
  value: string,
) {
  const field = ['input', 'select', 'textarea']
    .flatMap((tag) => container.querySelectorAll(tag))
    .find((item) => item.getAttribute('id') === id);
  assert.ok(field, id);
  await act(async () => {
    enter(field, value);
  });
  await flushUi();
}

export const imageFile = () =>
  new File([new Uint8Array(64)], 'anh.png', { type: 'image/png' });

export async function chooseFile(
  container: FakeElement,
  id: string,
  file = new File([new Uint8Array(64)], 'giay-to.pdf', {
    type: 'application/pdf',
  }),
) {
  const field = container
    .querySelectorAll('input')
    .find((item) => item.getAttribute('id') === id);
  assert.ok(field, id);
  Object.assign(field, {
    files: [file],
  });
  await act(async () => {
    field.dispatchEvent(new Event('change', { bubbles: true }));
  });
  await flushUi();
}

export function valueOf(container: FakeElement, id: string) {
  const field = ['input', 'select', 'textarea']
    .flatMap((tag) => container.querySelectorAll(tag))
    .find((item) => item.getAttribute('id') === id);
  return field?.tagName === 'SELECT'
    ? field.options.find((option) => option.selected)?.value
    : field?.value;
}
