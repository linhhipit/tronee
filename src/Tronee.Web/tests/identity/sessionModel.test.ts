import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { test, type TestContext } from 'node:test';
import {
  IdentityError,
  type IdentityApi,
} from '../../src/features/identity/identityApi.ts';
import { createAccountSession } from '../../src/features/identity/session.ts';
import { browserRevocationLock } from '../../src/features/identity/sessionLock.ts';
import {
  pendingLogoutKey,
  sessionEpochKey,
  sessionLoginKey,
  sessionStorage,
} from '../../src/features/identity/sessionStorage.ts';
import { createFakeLockManager } from './fakeWebLocks.ts';

const modelSeeds = [0x9954977c, 0x5eedc0de, 0x71a22f09] as const;
const schedules = 2_500;
const steps = 48;
const schedule1519Actions = [5, 9, 15, 11, 1, 9, 4, 5, 11, 9, 13, 8, 6];
const credentials = {
  email: 'fixture@example.invalid',
  password: '<unused>',
};
const epochOf = (sid: string) =>
  createHash('sha256')
    .update('tronee:web:session-epoch:v1:' + sid)
    .digest('hex');

function random(seed: number) {
  let state = seed;
  return (limit: number) => {
    state ^= state << 13;
    state ^= state >>> 17;
    state ^= state << 5;
    return (state >>> 0) % limit;
  };
}

async function settle() {
  for (let turn = 0; turn < 24; turn++) await Promise.resolve();
}

async function runModel(
  t: TestContext,
  options: {
    seed: number;
    scheduleCount: number;
    fixedActions?: readonly number[];
    requireCoverage: boolean;
  },
) {
  const pick = random(options.seed);
  const events = new Map<string, Set<EventListener>>();
  const install = (name: string, value: unknown) => {
    const saved = Object.getOwnPropertyDescriptor(globalThis, name);
    Object.defineProperty(globalThis, name, { configurable: true, value });
    t.after(() => {
      if (saved) Object.defineProperty(globalThis, name, saved);
      else Reflect.deleteProperty(globalThis, name);
    });
  };
  const add = (name: string, listener: EventListener) => {
    if (!events.has(name)) events.set(name, new Set());
    events.get(name)?.add(listener);
  };
  const remove = (name: string, listener: EventListener) =>
    events.get(name)?.delete(listener);
  install('addEventListener', add);
  install('removeEventListener', remove);
  install('document', { addEventListener: add, removeEventListener: remove });
  t.mock.method(
    crypto.subtle,
    'digest',
    async (_: string, value: Uint8Array) =>
      Uint8Array.from(createHash('sha256').update(value).digest()).buffer,
  );

  let now = 0;
  let sequence = 0;
  const timers = new Map<number, { due: number; fire: () => void }>();
  t.mock.method(globalThis, 'setTimeout', (fire: () => void, delay: number) => {
    assert.ok(delay > 0 && delay <= 5_000, 'retry delay exceeds its ceiling');
    timers.set(++sequence, { due: now + delay, fire });
    return sequence;
  });
  t.mock.method(globalThis, 'clearTimeout', (id: number) => timers.delete(id));
  function advance(ms: number) {
    const end = now + ms;
    for (;;) {
      const next = [...timers]
        .filter(([, timer]) => timer.due <= end)
        .sort(([, a], [, b]) => a.due - b.due)[0];
      if (!next) break;
      const [id, timer] = next;
      timers.delete(id);
      now = timer.due;
      timer.fire();
    }
    now = end;
  }

  const fakeLocks = createFakeLockManager();
  const isLockHeld = (ep: string) =>
    fakeLocks.isExclusiveHeld('tronee.revocation.' + ep);

  const coverage = {
    logins: 0,
    logoutCalls: 0,
    logoutFailures: 0,
    logoutSuccesses: 0,
    logoutUnauthorized: 0,
    droppedEvents: 0,
    deliveredEvents: 0,
    publicationChecks: 0,
    resumedPersistence: 0,
    reloads: 0,
    readOutages: 0,
    writeOutages: 0,
    disposalChecks: 0,
    revocationLockChecks: 0,
    login4xxChecks: 0,
    openTabRevocationLockChecks: 0,
    fenceHideChecks: 0,
    fenceRestore4xxChecks: 0,
    remountNoPublishChecks: 0,
    postConfirmNoZombieMarkerChecks: 0,
    postConfirmObserverExitChecks: 0,
    remountLogoutReconcileChecks: 0,
    singleHttpLogoutChecks: 0,
    logoutWaitingResultChecks: 0,
  };

  for (let schedule = 0; schedule < options.scheduleCount; schedule++) {
    fakeLocks.reset();
    now = 0;
    const history: string[] = [];
    const errors: string[] = [];
    const durable = new Map<string, string>();
    let canRead = true;
    let canWrite = true;
    let recoveredAt = 0;
    let cookie: string | null = null;
    let loginId = 0;
    const outstanding = new Set<string>();
    const confirmedEpochs = new Set<string>();
    const clearedAfterConfirm = new Set<string>();
    let expectedLogout: string | undefined;
    const shared = {
      getItem(key: string) {
        if (!canRead) throw new Error('fixture storage read blocked');
        return durable.get(key) ?? null;
      },
      setItem(key: string, value: string) {
        if (!canWrite) throw new Error('fixture storage write blocked');
        durable.set(key, value);
      },
      removeItem(key: string) {
        if (!canWrite) throw new Error('fixture storage remove blocked');
        durable.delete(key);
      },
    };
    const storedEpoch = () => durable.get(sessionEpochKey);
    const currentMarker = () =>
      durable.get(pendingLogoutKey(storedEpoch() ?? ''));

    type Action = {
      name: 'login' | 'restore' | 'logout';
      owner?: 'A' | 'B';
      target?: string;
    };
    type LockJob = { action: Action; start: () => void };
    let held: LockJob | undefined;
    const lockQueue: LockJob[] = [];
    let serverReply: ((status: number) => void) | undefined;
    const messages: Array<{
      target: () => Tab;
      deliver: () => Promise<void> | void;
    }> = [];
    type Tab = ReturnType<typeof makeTab>;
    let b: Tab;
    function makeTab(label: 'A' | 'B') {
      let action: Action = { name: 'restore', owner: label };
      const issued = (sid: string) => ({
        accessToken:
          'fixture.' +
          Buffer.from(JSON.stringify({ sid })).toString('base64url') +
          '.access',
        expiresAt: new Date(Date.now() + 60_000).toISOString(),
      });
      const api: IdentityApi = {
        async login() {
          return new Promise((resolve, reject) => {
            serverReply = (status) => {
              if (status >= 400) {
                reject(new IdentityError(status, 'credentials_invalid'));
                return;
              }
              cookie = label + '-' + ++loginId;
              coverage.logins++;
              resolve(issued(cookie));
            };
          });
        },
        async logout() {
          const target = cookie;
          if (held?.action.name === 'logout') {
            coverage.logoutCalls++;
            if (target && held.action.target !== epochOf(target))
              errors.push('I2 logout targeted a different epoch');
            if (held.action.target && confirmedEpochs.has(held.action.target))
              errors.push(
                'I12 duplicate HTTP logout after epoch was already confirmed 204/401',
              );
          }
          return new Promise((resolve, reject) => {
            serverReply = (status) => {
              if (status === 204 || status === 401) {
                if (target && target === cookie) cookie = null;
                if (held?.action.target) {
                  outstanding.delete(held.action.target);
                  confirmedEpochs.add(held.action.target);
                  coverage.singleHttpLogoutChecks++;
                  if (!durable.has(pendingLogoutKey(held.action.target))) {
                    clearedAfterConfirm.add(held.action.target);
                  }
                }
                if (status === 401) coverage.logoutUnauthorized++;
                else coverage.logoutSuccesses++;
              } else coverage.logoutFailures++;
              if (status >= 400)
                reject(new IdentityError(status, 'fixture_logout'));
              else resolve(new Response(null, { status }));
            };
          });
        },
        async refresh() {
          if (!cookie) throw new IdentityError(401, 'session_invalid');
          return issued(cookie);
        },
        async protectedRequest(path, bearer) {
          const segment = bearer.split('.')[1];
          assert.ok(segment, 'fixture bearer must contain a session ID');
          const sid = JSON.parse(Buffer.from(segment, 'base64url').toString())
            .sid as string;
          return path.endsWith('/me')
            ? Response.json({
                id: sid,
                email: credentials.email,
                displayName: 'Tài khoản thử',
              })
            : Response.json({
                allowedWorkspaces: ['tenant'],
                adminPermissions: [],
                requiresAdminMfa: false,
              });
        },
        async register() {
          throw new Error('Unused fixture endpoint');
        },
        async resend() {
          throw new Error('Unused fixture endpoint');
        },
        async verify() {
          throw new Error('Unused fixture endpoint');
        },
      };
      const session = createAccountSession(
        api,
        <T>(run: () => Promise<T>) =>
          new Promise<T>((resolve, reject) => {
            const job: LockJob = {
              action,
              start() {
                void run()
                  .then(resolve, reject)
                  .finally(() => {
                    held = undefined;
                  });
              },
            };
            lockQueue.push(job);
          }),
        () => {
          const peer = label === 'A' ? () => b : () => a;
          messages.push({
            target: peer,
            deliver: () => peer().session.otherTabChanged(),
          });
        },
        sessionStorage(() => shared),
        browserRevocationLock(fakeLocks.locks),
      );
      const tab = {
        label,
        session,
        fresh: false,
        suspendedKey: undefined as number | undefined,
        suspendedEpoch: undefined as string | undefined,
        run(next: Action) {
          action = { ...next, owner: label };
          const result =
            next.name === 'login'
              ? session.login(credentials)
              : next.name === 'logout'
                ? session.logout()
                : session.restore();
          void result.catch(() => {});
        },
      };
      session.subscribe(() => {
        const view = session.snapshot();
        if (view.kind !== 'active') return;
        coverage.publicationChecks++;
        const shown = epochOf(view.account.profile.id);
        if (
          !canRead ||
          !canWrite ||
          durable.has(sessionLoginKey) ||
          storedEpoch() !== shown
        )
          errors.push(
            `I2 published without matching durable epoch and usable storage tab=${label} epoch=${shown} stored=${storedEpoch()} read=${canRead} write=${canWrite} blocked=${durable.has(sessionLoginKey)} hist=${history.join('/')}`,
          );
        if (currentMarker())
          errors.push('I1 published over a current pending marker');
        if (isLockHeld(shown))
          errors.push(
            "I1' published while a live tab held the revocation lock",
          );
        coverage.revocationLockChecks++;
        if (
          tab.fresh &&
          outstanding.has(shown) &&
          (!canRead || !canWrite || now - recoveredAt > 5_000)
        )
          errors.push(
            'I1 new tab published outside the unpersisted recovery window',
          );
        tab.fresh = false;
      });
      session.attachLifecycle();
      return tab;
    }
    function grant() {
      if (!held && lockQueue.length) {
        held = lockQueue.splice(pick(lockQueue.length), 1)[0];
        held?.start();
      }
    }
    function reply(status: number) {
      const finish = serverReply;
      serverReply = undefined;
      finish?.(status);
    }
    function listeners(expected: number) {
      for (const group of events.values())
        assert.equal(group.size, expected, 'I4 lifecycle listeners');
      coverage.disposalChecks++;
    }
    async function notifyTab(target: Tab) {
      const before = target.session.snapshot();
      const hadFence = durable.has(sessionLoginKey);
      const activeEpoch =
        before.kind === 'active'
          ? epochOf(before.account.profile.id)
          : undefined;
      const hadUnpersistedLock = Boolean(
        activeEpoch &&
        isLockHeld(activeEpoch) &&
        !currentMarker() &&
        canRead &&
        canWrite,
      );
      const hadFenceWhileActive = Boolean(
        before.kind === 'active' && hadFence && canRead && canWrite,
      );
      const observerEpoch = storedEpoch();
      const observerAwaitingConfirmed = Boolean(
        target.label === 'B' &&
        (before.kind === 'waiting-other-tab' ||
          before.kind === 'logout-error') &&
        observerEpoch &&
        confirmedEpochs.has(observerEpoch) &&
        !isLockHeld(observerEpoch) &&
        !currentMarker() &&
        !hadFence &&
        canRead,
      );
      if (hadFenceWhileActive && before.kind === 'active') {
        target.suspendedKey = before.account.key;
        target.suspendedEpoch = activeEpoch;
      }
      await target.session.otherTabChanged();
      await settle();
      const after = target.session.snapshot();
      if (hadUnpersistedLock) {
        coverage.openTabRevocationLockChecks++;
        if (after.kind === 'active')
          errors.push(
            'I7 open active tab kept profile after notification while live revocation lock held',
          );
      }
      if (hadFenceWhileActive) {
        coverage.fenceHideChecks++;
        if (after.kind === 'active' || after.kind === 'guest')
          errors.push(
            `I8 open active tab did not hide profile into syncing state during fence got=${after.kind}`,
          );
      }
      if (observerAwaitingConfirmed) {
        coverage.postConfirmObserverExitChecks++;
        if (
          after.kind === 'waiting-other-tab' ||
          after.kind === 'logout-error' ||
          after.kind === 'signing-out'
        )
          errors.push(
            `I10 observer tab stayed stuck in ${after.kind} after owner confirmed 204/401`,
          );
      }
    }
    const a = makeTab('A');
    b = makeTab('B');
    a.run({ name: 'login' });
    grant();
    reply(200);
    await settle();

    const stepCount = options.fixedActions?.length ?? steps;
    for (let step = 0; step < stepCount; step++) {
      const epochBefore = storedEpoch();
      const markerBefore = currentMarker();
      const viewBefore = a.session.snapshot().kind;
      const selected = options.fixedActions?.[step] ?? pick(21);
      history.push(selected.toString());
      const bWasWaitingBeforeStep =
        b.session.snapshot().kind === 'waiting-other-tab';
      switch (selected) {
        case 0:
          a.run({ name: 'login' });
          break;
        case 1:
          b.run({ name: 'login' });
          break;
        case 2:
        case 3: {
          const view = a.session.snapshot();
          if (view.kind === 'active') {
            expectedLogout = epochOf(view.account.profile.id);
            outstanding.add(expectedLogout);
          }
          if (
            expectedLogout &&
            ['active', 'signing-out', 'logout-error'].includes(view.kind)
          )
            a.run({ name: 'logout', target: expectedLogout });
          break;
        }
        case 4:
        case 5:
          advance([199, 200, 700, 5_000][pick(4)] ?? 200);
          break;
        case 6: {
          canWrite = !canWrite;
          if (canWrite && canRead) recoveredAt = now;
          if (!canWrite) coverage.writeOutages++;
          break;
        }
        case 7: {
          canRead = !canRead;
          if (canWrite && canRead) recoveredAt = now;
          if (!canRead) coverage.readOutages++;
          break;
        }
        case 8:
        case 9:
          grant();
          break;
        case 10:
        case 11:
          reply(held?.action.name === 'login' ? 200 : 204);
          break;
        case 12: {
          const failedLogin = held?.action.name === 'login';
          const beforeA = a.session.snapshot();
          const beforeB = b.session.snapshot();
          const epochAt4xx = storedEpoch();
          reply(failedLogin ? 401 : pick(2) ? 503 : 401);
          if (failedLogin) {
            await settle();
            coverage.login4xxChecks++;
            for (const [tab, before, after] of [
              [a, beforeA, a.session.snapshot()],
              [b, beforeB, b.session.snapshot()],
            ] as const) {
              if (
                before.kind === 'active' &&
                (after.kind !== 'active' ||
                  after.account.key !== before.account.key)
              )
                errors.push('I5 sibling login 4xx changed an active account');
              if (
                before.kind === 'syncing' &&
                tab.suspendedKey !== undefined &&
                tab.suspendedEpoch === epochAt4xx &&
                canRead &&
                canWrite &&
                !durable.has(sessionLoginKey) &&
                !currentMarker() &&
                !(epochAt4xx && isLockHeld(epochAt4xx))
              ) {
                await tab.session.otherTabChanged();
                await settle();
                const recovered = tab.session.snapshot();
                coverage.fenceRestore4xxChecks++;
                if (
                  recovered.kind !== 'active' ||
                  recovered.account.key !== tab.suspendedKey
                ) {
                  errors.push(
                    `I8 failed to restore original active account after sibling 4xx tab=${tab.label} got=${recovered.kind}`,
                  );
                }
                tab.suspendedKey = undefined;
                tab.suspendedEpoch = undefined;
              }
            }
          }
          break;
        }
        case 13:
          b.session.dispose();
          listeners(1);
          b = makeTab('B');
          b.fresh = true;
          b.run({ name: 'restore' });
          coverage.reloads++;
          break;
        case 14:
          if (messages.length) {
            const msg = messages.splice(pick(messages.length), 1)[0];
            if (msg) {
              await notifyTab(msg.target());
              coverage.deliveredEvents++;
            }
          }
          break;
        case 15:
          if (messages.length) {
            messages.splice(pick(messages.length), 1);
            coverage.droppedEvents++;
          }
          break;
        case 16: {
          const eventName = pick(2) ? 'focus' : 'online';
          const beforeB = b.session.snapshot();
          const activeEpochB =
            beforeB.kind === 'active'
              ? epochOf(beforeB.account.profile.id)
              : undefined;
          const hadUnpersistedLockB = Boolean(
            activeEpochB &&
            isLockHeld(activeEpochB) &&
            !currentMarker() &&
            canRead &&
            canWrite,
          );
          for (const listener of events.get(eventName) ?? [])
            listener(new Event(eventName));
          await settle();
          if (hadUnpersistedLockB) {
            coverage.openTabRevocationLockChecks++;
            if (b.session.snapshot().kind === 'active')
              errors.push(
                'I7 open active tab kept profile after focus/online while live revocation lock held',
              );
          }
          break;
        }
        case 17:
          b.run({ name: 'restore' });
          break;
        case 18: {
          if (held?.action.name === 'login' && held.action.owner === 'B') {
            b.session.dispose();
            listeners(1);
            b.session.attachLifecycle();
            listeners(2);
            const afterRemount = b.session.snapshot();
            let stalePublishes = 0;
            const unsub = b.session.subscribe(() => {
              stalePublishes++;
            });
            reply(pick(2) ? 200 : 401);
            await settle();
            unsub();
            coverage.remountNoPublishChecks++;
            if (
              stalePublishes !== 0 ||
              b.session.snapshot().kind !== afterRemount.kind
            ) {
              errors.push(
                `I9 stale login callback published or mutated state after remount publishes=${stalePublishes}`,
              );
            }
          } else if (
            held?.action.name === 'logout' &&
            held.action.owner === 'A'
          ) {
            const targetEpoch = held.action.target;
            a.session.dispose();
            listeners(1);
            a.session.attachLifecycle();
            listeners(2);
            const status = [204, 401, 503][pick(3)] ?? 204;
            reply(status);
            await settle();
            coverage.remountLogoutReconcileChecks++;
            const afterKind = a.session.snapshot().kind;
            if (afterKind === 'active' || afterKind === 'signing-out') {
              errors.push(
                `I11 owner logout after remount left unexpected state=${afterKind} status=${status}`,
              );
            }
            if (
              (status === 204 || status === 401) &&
              targetEpoch &&
              isLockHeld(targetEpoch)
            ) {
              errors.push(
                `I11 owner logout after remount did not release lock on status=${status}`,
              );
            }
          }
          break;
        }
        case 19:
          await notifyTab(pick(2) ? a : b);
          break;
        case 20: {
          const ep = storedEpoch();
          const bKind = b.session.snapshot().kind;
          if (
            ep &&
            isLockHeld(ep) &&
            (bKind === 'active' || bKind === 'waiting-other-tab')
          ) {
            let settledOutcome: string | undefined;
            void b.session.logout().then(
              (outcome) => {
                settledOutcome = outcome;
              },
              () => {
                settledOutcome = 'error';
              },
            );
            await settle();
            if (settledOutcome !== undefined) {
              coverage.logoutWaitingResultChecks++;
              if (settledOutcome !== 'waiting-other-tab') {
                errors.push(
                  `I13 logout while another tab held lock returned=${settledOutcome}`,
                );
              }
              if (b.session.snapshot().kind === 'active') {
                errors.push(
                  'I13 logout while another tab held lock kept profile active',
                );
              }
            }
          }
          break;
        }
      }
      await settle();
      if (
        bWasWaitingBeforeStep &&
        storedEpoch() &&
        confirmedEpochs.has(storedEpoch()!) &&
        !isLockHeld(storedEpoch()!) &&
        !currentMarker() &&
        canRead &&
        canWrite &&
        !durable.has(sessionLoginKey)
      ) {
        coverage.postConfirmObserverExitChecks++;
        const afterB = b.session.snapshot().kind;
        if (
          afterB === 'waiting-other-tab' ||
          afterB === 'logout-error' ||
          afterB === 'signing-out'
        ) {
          errors.push(
            `I10 observer stayed stuck in ${afterB} after exclusive lock released asynchronously`,
          );
        }
      }
      if (
        epochBefore === storedEpoch() &&
        !markerBefore &&
        currentMarker() &&
        (viewBefore === 'signing-out' || viewBefore === 'logout-error') &&
        [4, 5, 14, 16].includes(selected)
      ) {
        coverage.resumedPersistence++;
        if (a.session.snapshot().kind !== viewBefore)
          errors.push('I3 persistence changed the pending revocation state');
      }
      const currentStored = storedEpoch();
      if (currentStored && confirmedEpochs.has(currentStored)) {
        if (!currentMarker()) {
          clearedAfterConfirm.add(currentStored);
          coverage.postConfirmNoZombieMarkerChecks++;
        } else if (clearedAfterConfirm.has(currentStored)) {
          errors.push(
            `I10 pending marker reappeared after owner confirmed 204/401 epoch=${currentStored}`,
          );
        }
      }
      assert.deepEqual(
        errors,
        [],
        `seed=0x${options.seed.toString(16)} schedule=${schedule} step=${step} actions=${history.join(',')}`,
      );
    }
    a.session.dispose();
    b.session.dispose();
    listeners(0);
    assert.equal(
      fakeLocks.pendingCount(),
      0,
      'I4 dispose cancels observer shared lock waiters immediately',
    );
    assert.equal(timers.size, 0, 'I4 dispose cancels retries immediately');
    for (let step = 0; step < steps && (lockQueue.length || held); step++) {
      reply(503);
      grant();
      await settle();
    }
    advance(10_000);
    assert.equal(timers.size, 0, 'I4 disposed tabs retain no retries');
    assert.deepEqual(errors, []);
  }
  if (options.requireCoverage) {
    for (const [scenario, count] of Object.entries(coverage))
      assert.ok(count > 0, `Missing model coverage: ${scenario}`);
  }
  t.diagnostic(
    `seed=0x${options.seed.toString(16)} schedules=${options.scheduleCount} steps=${options.scheduleCount * (options.fixedActions?.length ?? steps)} ${JSON.stringify(coverage)}`,
  );
}

test('schedule 1519 regression: storage write failure before profile publish fails closed', async (t) => {
  await runModel(t, {
    seed: 0x9954977c,
    scheduleCount: 1,
    fixedActions: schedule1519Actions,
    requireCoverage: false,
  });
});

test('two-tab session model checks I1 to I13 across three seeded interleavings', async (t) => {
  for (const seed of modelSeeds) {
    await t.test(`seed 0x${seed.toString(16)}`, (st) =>
      runModel(st, {
        seed,
        scheduleCount: schedules,
        requireCoverage: true,
      }),
    );
  }
});
