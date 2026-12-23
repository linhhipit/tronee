import type { AccountNotice } from '../../shell/noticeCenter.ts';
import type { AccountRequest } from '../identity/accountRequest.ts';
import { accountResponse, IdentityError } from '../identity/identityApi.ts';

const pageSize = 100;
// Ends a cursor chain that never does. No real inbox comes near this.
const maxPages = 100;

type InboxPage = { items: AccountNotice[]; nextCursor: string | null };

function isNotice(value: unknown) {
  if (!value || typeof value !== 'object') return false;
  const item = value as Record<string, unknown>;
  return (
    typeof item.id === 'string' &&
    typeof item.context === 'string' &&
    typeof item.title === 'string' &&
    typeof item.body === 'string' &&
    (item.readAt === null || typeof item.readAt === 'string')
  );
}

function readPage(value: unknown): InboxPage {
  const page = value as Partial<InboxPage> | null;
  const next = page?.nextCursor ?? null;
  if (
    !Array.isArray(page?.items) ||
    !page.items.every(isNotice) ||
    !(next === null || (typeof next === 'string' && next))
  ) {
    throw new IdentityError(502, 'response_invalid');
  }
  return { items: page.items, nextCursor: next };
}

// The notice center counts and filters the whole inbox, so every page is read.
export async function readNoticeInbox(
  request: AccountRequest,
  signal: AbortSignal,
): Promise<readonly AccountNotice[]> {
  const notices = new Map<string, AccountNotice>();
  let cursor: string | null = null;
  for (let page = 0; page < maxPages; page++) {
    const query = new URLSearchParams({ limit: String(pageSize) });
    if (cursor) query.set('cursor', cursor);
    const response = await request(`/api/notifications?${query}`, { signal });
    const { items, nextCursor } = readPage(await accountResponse(response));
    for (const { id, workspace, context, title, body, readAt } of items) {
      // The API gives the target only when a notice is opened.
      notices.set(id, {
        id,
        workspace,
        context,
        title,
        body,
        readAt,
        target: null,
      });
    }
    if (!nextCursor) return [...notices.values()];
    cursor = nextCursor;
  }
  throw new IdentityError(502, 'response_invalid');
}

// The approval is in the inbox, but this tab still shows the rights from before.
export function announcesNewRights(
  notices: readonly AccountNotice[],
  allowedWorkspaces: readonly string[],
) {
  return (
    !allowedWorkspaces.includes('landlord') &&
    notices.some(({ context }) => context === 'landlord-approved')
  );
}
