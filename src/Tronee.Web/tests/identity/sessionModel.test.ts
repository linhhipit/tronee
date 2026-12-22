import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import {
  IdentityError,
  type IdentityApi,
} from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  type LogoutResult,
} from '../../src/features/identity/session.ts';

const modelSeeds = [0x9954977c, 0x5eedc0de, 0x71a22f09] as const;
const schedules = 2_500;
const steps = 48;
const credentials = {
  email: 'fixture@example.invalid',
  password: ['synthetic', 'session'].join('-'),
};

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

async function runModel(t: TestContext, seed: number) {
  const pick = random(seed);
  const events = new Map<string, Set<EventListener>>();
  const intervals = new Map<number, () => void>();
  let visibilityState: DocumentVisibilityState = 'visible';
  let timerSeq = 0;

  const install = (name: string, value: unknown) => {
    const saved = Object.getOwnPropertyDescriptor(globalThis, name);
    Object.defineProperty(globalThis, name, { configurable: true, value });
    t.after(() => {
      if (saved) Object.defineProperty(globalThis, name, saved);
      else Reflect.deleteProperty(globalThis, name);
    });
  };
  const add = (name: string, listener: EventListener) => {
    let set = events.get(name);
    if (!set) {
      set = new Set();
      events.set(name, set);
    }
    set.add(listener);
  };
  const remove = (name: string, listener: EventListener) => {
    events.get(name)?.delete(listener);
  };
  install('addEventListener', add);
  install('removeEventListener', remove);
  install('document', {
    get visibilityState() {
      return visibilityState;
    },
    addEventListener: add,
    removeEventListener: remove,
  });
  t.mock.method(globalThis, 'setInterval', (fn: () => void, ms: number) => {
    assert.ok(ms > 0 && ms <= 60_000, 'recheck interval must be <= 60s');
    const id = ++timerSeq;
    intervals.set(id, fn);
    return id;
  });
  t.mock.method(globalThis, 'clearInterval', (id: number) => {
    intervals.delete(id);
  });

  const coverage = {
    logins: 0,
    revocations: 0,
    logout204: 0,
    logout401: 0,
    logoutBad2xx: 0,
    logout5xx: 0,
    s1Checks: 0,
    s2RecheckHides: 0,
    s3LogoutChecks: 0,
    s4NoMixChecks: 0,
    s5DisposeChecks: 0,
    s6MaxOneRefreshChecks: 0,
    accountSwitches: 0,
    deliveredHints: 0,
    droppedHints: 0,
    focusChecks: 0,
    timerChecks: 0,
    apiChecks: 0,
  };

  for (let schedule = 0; schedule < schedules; schedule++) {
    visibilityState = 'visible';
    const errors: string[] = [];
    const history: string[] = [];

    // Server truth: active session cookie (sid/sub) and set of revoked sessions.
    const server: {
      activeCookie: { sid: string; sub: string; tokenRev: number } | null;
    } = { activeCookie: null };
    const revokedSids = new Set<string>();
    let seq = 0;
    let transient503 = false;

    type LockJob = { start: () => void };
    let lockHeld = false;
    const lockQueue: LockJob[] = [];
    const hints: Array<{ target: 'A' | 'B'; deliver: () => Promise<void> }> =
      [];

    function issueAccess(session: {
      sid: string;
      sub: string;
      tokenRev: number;
    }) {
      const claims = Buffer.from(
        JSON.stringify({ sid: session.sid, sub: session.sub }),
      ).toString('base64url');
      return {
        accessToken: ['fixture', claims, `r${session.tokenRev}`].join('.'),
        expiresAt: new Date(Date.now() + 60_000).toISOString(),
      };
    }

    function parseBearer(bearer: string) {
      const seg = bearer.split('.')[1];
      if (!seg) return null;
      return JSON.parse(Buffer.from(seg, 'base64url').toString()) as {
        sid: string;
        sub: string;
      };
    }

    type Tab = ReturnType<typeof makeTab>;
    const tabs: { a?: Tab; b?: Tab } = {};

    function makeTab(label: 'A' | 'B') {
      let refreshesInOperation = 0;
      let sawTerminal401 = false;
      let inExplicitLoginOrRestore = false;
      let disposedNow = false;
      let disposedPublishes = 0;
      let nextLogoutStatus: 204 | 401 | 200 | 202 | 503 = 204;

      const api: IdentityApi = {
        async login() {
          if (transient503) {
            throw new IdentityError(503, 'service_unavailable');
          }
          seq++;
          const sid = `${label}-sid-${seq}`;
          const sub = `user-${(seq % 3) + 1}`;
          server.activeCookie = { sid, sub, tokenRev: 1 };
          coverage.logins++;
          return issueAccess(server.activeCookie);
        },
        async refresh() {
          refreshesInOperation++;
          if (transient503) {
            throw new IdentityError(503, 'service_unavailable');
          }
          if (
            !server.activeCookie ||
            revokedSids.has(server.activeCookie.sid)
          ) {
            sawTerminal401 = true;
            throw new IdentityError(401, 'session_invalid');
          }
          server.activeCookie = {
            ...server.activeCookie,
            tokenRev: server.activeCookie.tokenRev + 1,
          };
          return issueAccess(server.activeCookie);
        },
        async logout() {
          const status = nextLogoutStatus;
          if (status === 204 || status === 401) {
            if (server.activeCookie) {
              revokedSids.add(server.activeCookie.sid);
              server.activeCookie = null;
              coverage.revocations++;
            }
            if (status === 204) {
              coverage.logout204++;
              return new Response(null, { status: 204 });
            }
            coverage.logout401++;
            throw new IdentityError(401, 'session_invalid');
          }
          if (status === 200 || status === 202) {
            coverage.logoutBad2xx++;
            throw new IdentityError(502, 'response_invalid');
          }
          coverage.logout5xx++;
          throw new IdentityError(503, 'service_unavailable');
        },
        async protectedRequest(path, bearer) {
          if (transient503) return new Response(null, { status: 503 });
          const claims = parseBearer(bearer);
          if (
            !claims ||
            !server.activeCookie ||
            revokedSids.has(claims.sid) ||
            server.activeCookie.sid !== claims.sid
          ) {
            if (refreshesInOperation >= 1) {
              sawTerminal401 = true;
            }
            return new Response(null, { status: 401 });
          }
          if (path === '/api/auth/me') {
            return Response.json({
              id: claims.sub,
              email: `${claims.sub}@example.invalid`,
              displayName: `Tên ${claims.sub}`,
              role: 'tenant',
              verifiedAt: '2026-12-01T00:00:00Z',
            });
          }
          if (path === '/api/auth/workspaces') {
            return Response.json({
              allowedWorkspaces: [`ws-${claims.sub}`],
              adminPermissions: [],
              requiresAdminMfa: false,
            });
          }
          return Response.json({ ok: true, sub: claims.sub });
        },
        async register() {
          throw new Error('unused');
        },
        async resend() {
          throw new Error('unused');
        },
        async verify() {
          throw new Error('unused');
        },
      };

      const session = createAccountSession(
        api,
        <T>(run: () => Promise<T>) =>
          new Promise<T>((resolve, reject) => {
            lockQueue.push({
              start() {
                void run()
                  .then(resolve, reject)
                  .finally(() => {
                    lockHeld = false;
                  });
              },
            });
          }),
        () => {
          const target = label === 'A' ? 'B' : 'A';
          hints.push({
            target,
            deliver: () =>
              (target === 'A' ? tabs.a : tabs.b)!.session.otherTabChanged(),
          });
        },
      );

      session.subscribe(() => {
        if (disposedNow) {
          disposedPublishes++;
          errors.push(`S5 published after dispose tab=${label}`);
          return;
        }
        const snap = session.snapshot();
        if (snap.kind === 'active') {
          coverage.s4NoMixChecks++;
          const { profile, workspaces } = snap.account;
          if (
            profile.email !== `${profile.id}@example.invalid` ||
            profile.displayName !== `Tên ${profile.id}` ||
            workspaces.allowedWorkspaces[0] !== `ws-${profile.id}`
          ) {
            errors.push(
              `S4 mixed account profile=${profile.id} email=${profile.email} ws=${workspaces.allowedWorkspaces.join(',')}`,
            );
          }
          if (sawTerminal401) {
            if (inExplicitLoginOrRestore) {
              sawTerminal401 = false;
              coverage.s1Checks++;
            } else {
              errors.push(`S1 showed profile after 401 without login/restore`);
            }
          }
        }
      });
      session.attachLifecycle();

      return {
        label,
        session,
        resetRefreshCounter() {
          refreshesInOperation = 0;
        },
        refreshCount: () => refreshesInOperation,
        sawTerminal401: () => sawTerminal401,
        async withExplicitAuth(fn: () => Promise<unknown>) {
          inExplicitLoginOrRestore = true;
          try {
            await fn();
          } finally {
            inExplicitLoginOrRestore = false;
          }
        },
        setNextLogoutStatus(s: 204 | 401 | 200 | 202 | 503) {
          nextLogoutStatus = s;
        },
        disposeTab() {
          disposedNow = true;
          session.dispose();
          if (disposedPublishes !== 0) {
            errors.push(`S5 published during/after dispose`);
          }
          coverage.s5DisposeChecks++;
        },
      };
    }

    function pumpLocks() {
      let guard = 0;
      while (!lockHeld && lockQueue.length && guard++ < 16) {
        lockHeld = true;
        const next = lockQueue.splice(pick(lockQueue.length), 1)[0];
        next?.start();
      }
    }

    async function runAndDrain(fn: () => Promise<unknown>) {
      const done = fn().catch(() => {});
      for (let i = 0; i < 8; i++) {
        pumpLocks();
        await settle();
      }
      await done;
      pumpLocks();
      await settle();
    }

    const a = makeTab('A');
    let b = makeTab('B');
    tabs.a = a;
    tabs.b = b;

    // Initial login on A and restore on B.
    await runAndDrain(() =>
      a.withExplicitAuth(() => a.session.login(credentials)),
    );
    await runAndDrain(() => b.withExplicitAuth(() => b.session.restore()));

    for (let step = 0; step < steps; step++) {
      const action = pick(14);
      history.push(action.toString());
      switch (action) {
        case 0: {
          // Login on A or B (possibly switching account).
          const tab = pick(2) ? a : b;
          const before = tab.session.snapshot();
          const prevSub =
            before.kind === 'active' ? before.account.profile.id : null;
          tab.resetRefreshCounter();
          await runAndDrain(() =>
            tab.withExplicitAuth(() => tab.session.login(credentials)),
          );
          const after = tab.session.snapshot();
          if (
            prevSub &&
            after.kind === 'active' &&
            after.account.profile.id !== prevSub
          ) {
            coverage.accountSwitches++;
          }
          break;
        }
        case 1: {
          // Logout on A with 204, 401, 200, 202, or 503 -> verify S3.
          const statuses = [204, 401, 200, 202, 503] as const;
          const status = statuses[pick(statuses.length)] ?? 204;
          a.setNextLogoutStatus(status);
          const result: { outcome: LogoutResult | 'threw' } = {
            outcome: 'threw',
          };
          await runAndDrain(async () => {
            try {
              result.outcome = await a.session.logout();
            } catch {
              result.outcome = 'threw';
            }
          });
          coverage.s3LogoutChecks++;
          if (status === 204 || status === 401) {
            if (result.outcome !== 'completed') {
              errors.push(
                `S3 logout status=${status} expected completed got=${result.outcome}`,
              );
            }
          } else if (result.outcome === 'completed') {
            errors.push(
              `S3 logout status=${status} must never return completed`,
            );
          }
          break;
        }
        case 2: {
          // Server-side revocation (e.g. admin revoke or other device).
          if (server.activeCookie) {
            revokedSids.add(server.activeCookie.sid);
            server.activeCookie = null;
            coverage.revocations++;
          }
          break;
        }
        case 3:
        case 4: {
          // Deliver queued BroadcastChannel/storage hint -> verify S2 & S6.
          if (hints.length) {
            const hint = hints.splice(pick(hints.length), 1)[0]!;
            const receiver = hint.target === 'A' ? a : b;
            const wasActive = receiver.session.snapshot().kind === 'active';
            const wasLogoutError =
              receiver.session.snapshot().kind === 'logout-error';
            const serverRevoked = server.activeCookie === null;
            receiver.resetRefreshCounter();
            await runAndDrain(() => hint.deliver());
            coverage.deliveredHints++;
            if (receiver.refreshCount() > 1) {
              errors.push(
                `S6 hint recheck refreshed ${receiver.label}=${receiver.refreshCount()}`,
              );
            }
            coverage.s6MaxOneRefreshChecks++;
            if (
              wasLogoutError &&
              receiver.session.snapshot().kind !== 'logout-error'
            ) {
              errors.push('logout-error tab auto-restored on hint');
            }
            if (wasActive && serverRevoked && !transient503) {
              coverage.s2RecheckHides++;
              if (receiver.session.snapshot().kind === 'active') {
                errors.push(
                  `S2 active tab ${receiver.label} did not hide revoked profile on hint recheck`,
                );
              }
            }
          }
          break;
        }
        case 5: {
          // Drop queued hint.
          if (hints.length) {
            hints.splice(pick(hints.length), 1);
            coverage.droppedHints++;
          }
          break;
        }
        case 6: {
          // Focus / online -> verify S2 & S6 on all active tabs.
          visibilityState = 'visible';
          const wasActive = {
            A: a.session.snapshot().kind === 'active',
            B: b.session.snapshot().kind === 'active',
          };
          const wasLogoutError = {
            A: a.session.snapshot().kind === 'logout-error',
            B: b.session.snapshot().kind === 'logout-error',
          };
          const serverRevoked = server.activeCookie === null;
          a.resetRefreshCounter();
          b.resetRefreshCounter();
          const ev = pick(2) ? 'focus' : 'online';
          await runAndDrain(async () => {
            for (const fn of events.get(ev) ?? []) fn(new Event(ev));
          });
          coverage.focusChecks++;
          for (const tab of [a, b]) {
            if (tab.refreshCount() > 1) {
              errors.push(
                `S6 focus recheck refreshed ${tab.label}=${tab.refreshCount()}`,
              );
            }
            if (
              wasLogoutError[tab.label] &&
              tab.session.snapshot().kind !== 'logout-error'
            ) {
              errors.push('logout-error tab auto-restored on focus/online');
            }
            if (wasActive[tab.label] && serverRevoked && !transient503) {
              coverage.s2RecheckHides++;
              if (tab.session.snapshot().kind === 'active') {
                errors.push(
                  `S2 active tab ${tab.label} did not hide revoked profile on focus/online`,
                );
              }
            }
          }
          break;
        }
        case 7: {
          // Periodic 60s timer tick while visible -> verify S2 & S6 on all active tabs.
          visibilityState = 'visible';
          const wasActive = {
            A: a.session.snapshot().kind === 'active',
            B: b.session.snapshot().kind === 'active',
          };
          const wasLogoutError = {
            A: a.session.snapshot().kind === 'logout-error',
            B: b.session.snapshot().kind === 'logout-error',
          };
          const serverRevoked = server.activeCookie === null;
          a.resetRefreshCounter();
          b.resetRefreshCounter();
          await runAndDrain(async () => {
            for (const fn of intervals.values()) fn();
          });
          coverage.timerChecks++;
          for (const tab of [a, b]) {
            if (tab.refreshCount() > 1) {
              errors.push(
                `S6 timer recheck refreshed ${tab.label}=${tab.refreshCount()}`,
              );
            }
            if (
              wasLogoutError[tab.label] &&
              tab.session.snapshot().kind !== 'logout-error'
            ) {
              errors.push('logout-error tab auto-restored on periodic timer');
            }
            if (wasActive[tab.label] && serverRevoked && !transient503) {
              coverage.s2RecheckHides++;
              if (tab.session.snapshot().kind === 'active') {
                errors.push(
                  `S2 active tab ${tab.label} did not hide revoked profile on periodic timer`,
                );
              }
            }
          }
          break;
        }
        case 8: {
          // API request on B -> verify S1, S2 & S6.
          const snap = b.session.snapshot();
          if (snap.kind === 'active') {
            const serverRevoked = server.activeCookie === null;
            b.resetRefreshCounter();
            await runAndDrain(() =>
              b.session.request(snap.account.key, '/api/protected'),
            );
            coverage.apiChecks++;
            if (b.refreshCount() > 1) {
              errors.push(`S6 request refreshed ${b.refreshCount()} times`);
            }
            coverage.s6MaxOneRefreshChecks++;
            if (serverRevoked && !transient503) {
              coverage.s1Checks++;
              coverage.s2RecheckHides++;
              if (b.session.snapshot().kind === 'active') {
                errors.push(
                  'S1/S2 active tab stayed active after API 401 on revoked session',
                );
              }
            }
          }
          break;
        }
        case 9: {
          // Explicit restore on A or B.
          const tab = pick(2) ? a : b;
          tab.resetRefreshCounter();
          await runAndDrain(() =>
            tab.withExplicitAuth(() => tab.session.restore()),
          );
          if (tab.refreshCount() > 1) {
            errors.push(`S6 restore refreshed ${tab.refreshCount()} times`);
          }
          break;
        }
        case 10: {
          // Toggle transient 503 outage.
          transient503 = !transient503;
          break;
        }
        case 11: {
          // Dispose and replace tab B (simulating reload) -> verify S5.
          b.disposeTab();
          for (const set of events.values()) {
            assert.equal(set.size, 1, 'S5 dispose removes tab B listeners');
          }
          assert.equal(intervals.size, 1, 'S5 dispose removes tab B timer');
          b = makeTab('B');
          tabs.b = b;
          await runAndDrain(() =>
            b.withExplicitAuth(() => b.session.restore()),
          );
          break;
        }
        case 12: {
          // refreshWorkspaces on B -> verify S4 & S6.
          const snap = b.session.snapshot();
          if (snap.kind === 'active') {
            b.resetRefreshCounter();
            await runAndDrain(() =>
              b.session.refreshWorkspaces(snap.account.key),
            );
            if (b.refreshCount() > 1) {
              errors.push(
                `S6 refreshWorkspaces refreshed ${b.refreshCount()} times`,
              );
            }
          }
          break;
        }
        case 13: {
          // Toggle visibility hidden -> visible.
          visibilityState =
            visibilityState === 'visible' ? 'hidden' : 'visible';
          if (visibilityState === 'visible') {
            const wasLogoutErrorA =
              a.session.snapshot().kind === 'logout-error';
            a.resetRefreshCounter();
            b.resetRefreshCounter();
            await runAndDrain(async () => {
              for (const fn of events.get('visibilitychange') ?? [])
                fn(new Event('visibilitychange'));
            });
            if (
              wasLogoutErrorA &&
              a.session.snapshot().kind !== 'logout-error'
            ) {
              errors.push('logout-error tab auto-restored on visibilitychange');
            }
          }
          break;
        }
      }
      for (const tab of [a, b]) {
        if (tab.sawTerminal401() && tab.session.snapshot().kind === 'active') {
          errors.push(
            `S1 tab=${tab.label} stayed active after terminal 401 without login/restore`,
          );
        }
      }
      assert.deepEqual(
        errors,
        [],
        `seed=0x${seed.toString(16)} schedule=${schedule} step=${step} actions=${history.join(',')}`,
      );
    }

    a.disposeTab();
    b.disposeTab();
    for (const set of events.values()) {
      assert.equal(set.size, 0, 'S5 all listeners cleaned after dispose');
    }
    assert.equal(intervals.size, 0, 'S5 all periodic timers cleaned');
    assert.deepEqual(errors, []);
  }

  for (const [metric, count] of Object.entries(coverage)) {
    assert.ok(count > 0, `Missing model coverage: ${metric}`);
  }
  t.diagnostic(
    `seed=0x${seed.toString(16)} schedules=${schedules} steps=${schedules * steps} ${JSON.stringify(coverage)}`,
  );
}

test('two-tab server-truth session model checks S1 to S6 across three seeded interleavings', async (t) => {
  for (const seed of modelSeeds) {
    await t.test(`seed 0x${seed.toString(16)}`, (st) => runModel(st, seed));
  }
});
