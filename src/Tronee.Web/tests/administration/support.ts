import assert from 'node:assert/strict';
import type { TestContext } from 'node:test';
import { act } from 'react';
import {
  FakeElement,
  findButton,
  installDom as installBaseDom,
} from '../identity/dom.ts';

// What the forms here need on top of the shared fake DOM: fields by name, and
// the lookup of a radio group that React does from the tree root.
export function installDom(t: TestContext) {
  const { container, doc } = installBaseDom(t);
  Object.assign(doc, { querySelectorAll: () => [] });
  Object.assign(FakeElement.prototype, {
    querySelector(this: FakeElement, selector: string) {
      const name = /^\[name="(.+)"\]$/.exec(selector)?.[1];
      return name ? (fields(this, name)[0] ?? null) : null;
    },
  });
  return { container, doc };
}

// React sets the name of an input as a property, of a textarea as an attribute.
export function nameOf(field: FakeElement | null) {
  return (
    (field as { name?: string } | null)?.name ?? field?.getAttribute('name')
  );
}

export function fields(container: FakeElement, name: string) {
  return ['input', 'textarea']
    .flatMap((tag) => container.querySelectorAll(tag))
    .filter((item) => nameOf(item) === name);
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

export async function press(container: FakeElement, label: string, times = 1) {
  const button = findButton(container, label);
  assert.ok(button, `button ${label}`);
  let form = button.parentElement;
  while (form && form.tagName !== 'FORM') form = form.parentElement;
  await act(async () => {
    for (let i = 0; i < times; i++) {
      if (button.disabled) continue;
      if (form && button.getAttribute('type') !== 'button')
        form.dispatchEvent(
          new Event('submit', { bubbles: true, cancelable: true }),
        );
      else button.click();
    }
  });
  await flushUi();
}

export async function pick(container: FakeElement, name: string, index = 0) {
  const input = fields(container, name)[index] as
    (FakeElement & { checked?: boolean; type?: string }) | undefined;
  assert.ok(input, name);
  await act(async () => {
    input.checked = input.type === 'radio' || !input.checked;
    input.click();
  });
}

// React decides at import time, without a DOM, that it cannot hear input
// events. The handler is therefore called with the field as its target.
export async function write(
  container: FakeElement,
  name: string,
  value: string,
) {
  const [field] = fields(container, name);
  assert.ok(field, name);
  const key = Object.keys(field).find((item) =>
    item.startsWith('__reactProps$'),
  );
  const props = (
    field as unknown as Record<
      string,
      { onChange(event: { target: FakeElement }): void }
    >
  )[key ?? ''];
  assert.ok(props);
  field.value = value;
  await act(async () => props.onChange({ target: field }));
}
