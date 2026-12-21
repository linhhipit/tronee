import type { DeepLinkCheck, DeepLinkRead } from "./deepLink.ts";
import type { NoticeInbox } from "./noticeNavigation.ts";
import {
  destinationFailure,
  type ContractDestinationPort,
  type InboxPage,
  type createInboxReader,
} from "./runtimeDestinations.ts";

export async function readRuntimeLink(
  check: DeepLinkCheck,
  scope: NoticeInbox["scope"] | null,
  sessionId: number,
  inboxReader: Pick<ReturnType<typeof createInboxReader>, "page">,
  contracts: ContractDestinationPort,
  signal: AbortSignal,
): Promise<{ result: DeepLinkRead; title?: string; page?: InboxPage }> {
  try {
    if (check.screen === "notifications") {
      if (!scope || scope.accountId !== check.accountId) {
        return { result: { ...check, status: 403 } };
      }
      const page = await inboxReader.page(sessionId, scope, "all", signal);
      return {
        result: { ...check, status: 200, scope: page.inbox.scope },
        page,
      };
    }
    const contract = await contracts.read({
      accountId: check.accountId,
      sessionId,
      contractId: check.contractId,
      signal,
    });
    if (contract.status === 200) {
      return {
        result: { ...check, status: 200, relationship: contract.relationship },
        title: contract.title,
      };
    }
    return {
      result: {
        ...check,
        status: contract.status === "deleted" ? 404 : contract.status,
      },
    };
  } catch (error) {
    const status = destinationFailure(error);
    return {
      result: { ...check, status: status === "deleted" ? 404 : status },
    };
  }
}
