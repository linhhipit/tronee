import { IdentityError } from "../features/auth/api/identityApi.ts";
import type { AccountSession } from "../features/auth/session/accountSession.ts";
import { parseContractId } from "./contractDestination.ts";
import type { CustomerMode } from "./navigation.ts";
import type {
  NoticeBusinessContext,
  NoticeFilter,
  NoticeInbox,
} from "./noticeNavigation.ts";

type Scope = NoticeInbox["scope"];
type Hint = { readonly type: "contract"; readonly id: string };

export type DestinationFailure =
  401 | 403 | 404 | "offline" | "unavailable" | "deleted" | "expired";

export type ContractDestination =
  | { status: 200; relationship: CustomerMode; title: string }
  | { status: DestinationFailure };

export interface ContractDestinationPort {
  read(input: {
    accountId: string;
    sessionId: number;
    contractId: string;
    signal: AbortSignal;
  }): Promise<ContractDestination>;
}

// A real implementation must read and authorize the individual record in the
// active Identity session. Build-time/demo data cannot grant record access.
export const unavailableContractDestination: ContractDestinationPort = {
  async read() {
    return { status: "unavailable" };
  },
};

export type InboxPage = {
  inbox: NoticeInbox;
  unread: Record<NoticeFilter, number>;
  nextCursor: string | null;
};

const contextLabels: Readonly<Record<string, NoticeBusinessContext>> = {
  billing: "billing",
  contract: "contract",
  handover: "handover",
  "landlord-registration": "landlord-registration",
  other: "other",
  payment: "payment",
  rental: "rental",
  support: "support",
};

function object(value: unknown): Record<string, unknown> {
  if (!value || typeof value !== "object") throw new IdentityError(0);
  return value as Record<string, unknown>;
}

function workspace(value: unknown): CustomerMode {
  if (value === "tenant" || value === "landlord") return value;
  throw new IdentityError(0);
}

function count(value: unknown) {
  if (typeof value === "number" && Number.isSafeInteger(value) && value >= 0) {
    return value;
  }
  throw new IdentityError(0);
}

export function destinationFailure(error: unknown): DestinationFailure {
  if (!(error instanceof IdentityError)) return "unavailable";
  if (error.status === 401 || error.status === 403) return error.status;
  if (error.status === 410 && error.code === "notification_target_expired") {
    return "expired";
  }
  if (error.status === 404) {
    if (error.code === "notification_target_deleted") return "deleted";
    if (error.code === "notification_target_unavailable") return "unavailable";
    return 404;
  }
  return error.status === 0 ? "offline" : "unavailable";
}

export function createInboxReader(session: Pick<AccountSession, "authorized">) {
  return {
    async page(
      id: number,
      scope: Scope,
      filter: NoticeFilter,
      signal: AbortSignal,
      cursor?: string,
    ): Promise<InboxPage> {
      const params = new URLSearchParams({ workspace: filter, limit: "20" });
      if (cursor) params.set("cursor", cursor);
      const value = object(
        await session.authorized(
          id,
          "/api/notifications?" + params.toString(),
          { signal },
        ),
      );
      if (!Array.isArray(value.items)) throw new IdentityError(0);
      const unread = object(value.unread);
      return {
        inbox: {
          scope,
          items: value.items.map((item) => {
            const {
              id,
              workspace: mode,
              kind,
              context,
              title,
              body,
              readAt,
            } = object(item);
            const itemId = parseContractId(id);
            if (
              !itemId ||
              typeof title !== "string" ||
              typeof body !== "string" ||
              (readAt !== null && typeof readAt !== "string")
            )
              throw new IdentityError(0);
            return {
              id: itemId,
              workspace: mode === null ? null : workspace(mode),
              context:
                kind === "landlord-approved"
                  ? "landlord-approved"
                  : typeof context === "string" &&
                      Object.hasOwn(contextLabels, context)
                    ? contextLabels[context]
                    : "other",
              summary: { title, body },
              readAt,
            };
          }),
        },
        unread: {
          all: count(unread.all),
          tenant: count(unread.tenant),
          landlord: count(unread.landlord),
        },
        nextCursor:
          typeof value.nextCursor === "string" ? value.nextCursor : null,
      };
    },

    async resolve(id: number, noticeId: string, signal: AbortSignal) {
      if (!parseContractId(noticeId)) throw new IdentityError(404);
      const result = object(
        await session.authorized(
          id,
          "/api/notifications/" + noticeId + "/resolve",
          { signal },
        ),
      );
      const hint = object(result.hint);
      const contractId = parseContractId(hint.id);
      if (
        result.status !== "available" ||
        hint.type !== "contract" ||
        !contractId
      )
        return null;
      return {
        workspace: workspace(result.workspace),
        hint: { type: "contract", id: contractId } as const,
      };
    },

    async confirm(
      id: number,
      noticeId: string,
      hint: Hint,
      signal: AbortSignal,
    ) {
      if (!parseContractId(noticeId) || !parseContractId(hint.id)) {
        throw new IdentityError(404);
      }
      await session.authorized(
        id,
        "/api/notifications/" + noticeId + "/confirm-opened",
        {
          method: "POST",
          body: { hint },
          signal,
        },
      );
    },
  };
}
