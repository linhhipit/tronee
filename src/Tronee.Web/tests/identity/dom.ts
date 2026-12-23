import { readFileSync } from 'node:fs';
import { registerHooks } from 'node:module';
import type { TestContext } from 'node:test';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';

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

export class FakeElement extends FakeNode {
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
  // Only descendant selectors of tag names, such as 'main h1'.
  querySelector(selector: string): FakeElement | null {
    let found: FakeElement[] = [this.documentElement];
    for (const tag of selector.split(' '))
      found = found.flatMap((element) => element.querySelectorAll(tag));
    return found[0] ?? null;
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

// Lets a test import the .tsx modules of the Web app.
export function loadTsx() {
  registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier.endsWith('.css')) {
        return {
          shortCircuit: true,
          url: new URL('./__tronee_empty_css__.mjs', import.meta.url).href,
        };
      }
      if (
        context.parentURL?.includes('/src/') &&
        specifier.startsWith('.') &&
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
}
