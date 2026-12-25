import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { startPolling } from '../../src/features/chat/chatPolling.ts';

function fakePage() {
  const page = new EventTarget() as EventTarget & {
    visibilityState: DocumentVisibilityState;
  };
  page.visibilityState = 'visible';
  return Object.assign(page, {
    show(state: DocumentVisibilityState) {
      page.visibilityState = state;
      page.dispatchEvent(new Event('visibilitychange'));
    },
  });
}

const turn = async () => {
  for (let i = 0; i < 5; i++) await Promise.resolve();
};

function start(t: TestContext, answer: () => Promise<boolean>) {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const page = fakePage();
  const calls: AbortSignal[] = [];
  const polling = startPolling(
    (signal) => {
      calls.push(signal);
      return answer();
    },
    10_000,
    page as unknown as Document,
  );
  const pass = async (ms: number) => {
    t.mock.timers.tick(ms);
    await turn();
  };
  return { page, calls, polling, pass };
}

test('it asks at once and then after each interval', async (t) => {
  const { calls, pass } = start(t, async () => true);
  await turn();
  assert.equal(calls.length, 1);
  await pass(9_999);
  assert.equal(calls.length, 1);
  await pass(1);
  assert.equal(calls.length, 2);
});

test('a hidden tab asks nothing and catches up when it is shown', async (t) => {
  const { page, calls, pass } = start(t, async () => true);
  await turn();
  page.show('hidden');
  await pass(600_000);
  assert.equal(calls.length, 1);
  page.show('visible');
  await turn();
  assert.equal(calls.length, 2);
  await pass(10_000);
  assert.equal(calls.length, 3);
});

test('a tab hidden during a read does not ask again', async (t) => {
  let finish: (more: boolean) => void = () => {};
  const { page, calls, pass } = start(
    t,
    () => new Promise((resolve) => (finish = resolve)),
  );
  page.show('hidden');
  finish(true);
  await turn();
  await pass(600_000);
  assert.equal(calls.length, 1);
});

test('failures slow it down to one minute and a success resets it', async (t) => {
  let broken = true;
  const { calls, pass } = start(t, async () => {
    if (broken) throw new Error('offline');
    return true;
  });
  await turn();
  for (const wait of [20_000, 40_000, 60_000, 60_000]) {
    const { length } = calls;
    await pass(wait - 1);
    assert.equal(calls.length, length);
    broken = calls.length < 4;
    await pass(1);
    assert.equal(calls.length, length + 1);
  }
  await pass(10_000);
  assert.equal(calls.length, 6);
});

test('a request during a read runs once after it', async (t) => {
  let finish: (more: boolean) => void = () => {};
  const { calls, polling } = start(
    t,
    () => new Promise((resolve) => (finish = resolve)),
  );
  polling.now();
  polling.now();
  assert.equal(calls.length, 1);
  finish(true);
  await turn();
  assert.equal(calls.length, 2);
});

test('it ends when the page leaves or the answer says so', async (t) => {
  const { page, calls, polling, pass } = start(t, async () => true);
  await turn();
  polling.stop();
  assert.equal(calls[0]!.aborted, true);
  page.show('visible');
  await pass(600_000);
  assert.equal(calls.length, 1);

  const answers: number[] = [];
  startPolling(
    async () => {
      answers.push(1);
      return false;
    },
    10_000,
    page as unknown as Document,
  );
  await turn();
  await pass(600_000);
  page.show('visible');
  assert.equal(answers.length, 1);
});
